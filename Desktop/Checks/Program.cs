using Prism;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

#if WINDOWS
if (Path.GetFileName(Environment.ProcessPath) == "Codex.exe" && File.Exists(Path.Combine(AppContext.BaseDirectory, ".fixture")))
{
    WindowsFixture.Show();
    return;
}
if (args.Contains("--windows-desktop")) await WindowsFixture.CheckSwitch();
#endif

if (args.Contains("app-server")) { Server(); return; }

if (args is ["--history-export" or "--history-import" or "--sync", var testHome, var archivePath])
{
    var parent = Path.GetDirectoryName(testHome)!;
    if (!File.Exists(Path.Combine(parent, ".prism-history-test")) || File.Exists(Path.Combine(testHome, "auth.json")))
        throw new Exception("Isolated test home required");
    var runtime = new Codex(testHome);
    const string historyPass = "Test Unicode перенос 🔒";
    if (args[0] == "--sync")
    {
        var report = await runtime.SyncChats(archivePath, Path.Combine(parent, "destination"),
            Environment.GetEnvironmentVariable("PRISM_TEST_PASSWORD") ?? historyPass,
            () => Environment.GetEnvironmentVariable("PRISM_TEST_BUSY") == null, default);
        Console.WriteLine($"sync {report.Added} {report.Extended} {report.Conflicts} {report.Pending}");
        return;
    }
    HistoryScope scope = Environment.GetEnvironmentVariable("PRISM_TEST_SELECTION") switch
    {
        null => new HistoryScope.All(),
        "current" => new HistoryScope.Current(),
        var ids => new HistoryScope.Selected(ids.Split(',', StringSplitOptions.RemoveEmptyEntries).ToHashSet())
    };
    Console.WriteLine(args[0] == "--history-export"
        ? await runtime.ExportHistory(archivePath, historyPass, (_, _) => { }, default, scope)
        : await runtime.ImportHistory(archivePath, historyPass, (_, _) => Task.FromResult<string?>(Path.Combine(parent, "destination")), (_, _) => { }, default));
    return;
}

static void Check(bool success, string name)
{
    if (!success) throw new Exception(name);
    Console.WriteLine($"PASS {name}");
}

Check(PrismMark.Hit(86,219) == 1 && PrismMark.Hit(87,219) == 2 &&
      PrismMark.Hit(108,219) == 2 && PrismMark.Hit(109,219) == 3, "I has its own full hover zone");
Check(PrismMark.Hit(-1,219) == -1 && PrismMark.Hit(219,219) == -1 &&
      PrismMark.Hit(278,624) == 2, "wordmark hover scales and clears outside bounds");
Check(Motion.Focus(0) == 0 && Motion.Focus(1) == 1 &&
      Enumerable.Range(0,100).All(i => Motion.Focus(i/100d) <= Motion.Focus((i+1)/100d)),
      "focus phase advances monotonically");
Check(Motion.Spring(0,.38,.72) == 0 && Math.Abs(Motion.Spring(.61,.38,.72)-1) < .002,
      "letter spring settles");

static async Task Reject(Func<Task> action, string name)
{
    try { await action(); }
    catch (PrismException) { Check(true, name); return; }
    throw new Exception(name);
}

static Session Fixture(string name, string revision = "old", string? refreshed = null)
{
    var claims = new Dictionary<string, object>
    {
        ["name"] = name,
        ["email"] = name + "@example.com",
        ["sub"] = name,
        ["https://api.openai.com/auth"] = new { chatgpt_account_id = "shared", chatgpt_plan_type = "plus" }
    };
    var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(claims)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    return Session.Parse(JsonSerializer.SerializeToUtf8Bytes(new
    {
        auth_mode = "chatgpt",
        last_refresh = refreshed,
        tokens = new
        {
            id_token = $"test.{payload}.test",
            account_id = "shared",
            access_token = $"fake-{revision}",
            refresh_token = "fake-refresh"
        }
    }));
}

if (OperatingSystem.IsWindows())
{
    var busy = new TemporaryWorkspace(deferCleanup: true);
    var git = Directory.CreateDirectory(Path.Combine(busy.Path, ".tmp", "plugins-clone-test", ".git"));
    using (var locked = File.Create(Path.Combine(git.FullName, "FETCH_HEAD")))
    {
        int ReadValue()
        {
            using var owned = busy;
            return 42;
        }
        Check(ReadValue() == 42 && Directory.Exists(busy.Path), "locked plugin file does not discard query result");
        await Task.Delay(550);
    }
    await busy.Cleanup.WaitAsync(TimeSpan.FromSeconds(6));
    Check(!Directory.Exists(busy.Path), "deferred cleanup completes when Git releases file");
}

{
    int attempts = 0;
    var value = await LimitRefresh.Read(() => ++attempts == 1
        ? Task.FromException<int>(new PrismException("timeout", temporary: true))
        : Task.FromResult(5), default);
    Check(value == 5 && attempts == 2, "one retry after temporary failure");
    attempts = 0;
    await Reject(() => LimitRefresh.Read<int>(() =>
    {
        attempts++;
        throw new PrismException("reauthentication");
    }, default), "surface explicit reauthentication");
    Check(attempts == 1, "no retry for reauthentication");
    attempts = 0;
    await Reject(() => LimitRefresh.Read<int>(() =>
    {
        attempts++;
        throw new PrismException("timeout", temporary: true);
    }, default), "persistent failure returned");
    Check(attempts == 2, "retry bounded");
    Check(LimitRefresh.Notice(false, null, "error") == null, "inactive card has no warning label");
    Check(LimitRefresh.Notice(true, null, "error") == "error", "active card displays reason");
    var previous = new Usage(new(25, null), null, null, true);
    Check(LimitRefresh.Notice(true, previous, "error")?.Contains("последние") == true, "cached active limits use neutral notice");
}

var workspace = new TemporaryWorkspace();
var pack = Directory.CreateDirectory(Path.Combine(workspace.Path, ".tmp", ".git", "objects", "pack"));
foreach (var extension in new[] { "idx", "pack", "rev" })
{
    var file = Path.Combine(pack.FullName, "test." + extension);
    File.WriteAllText(file, "fixture");
    File.SetAttributes(file, FileAttributes.ReadOnly);
}
workspace.Dispose();
Check(!Directory.Exists(workspace.Path), "temporary workspace removes read-only Git packs");
workspace.Dispose();
Check(!Directory.Exists(workspace.Path), "cleanup tolerates a missing workspace");

var root = Directory.CreateTempSubdirectory("prism-check-").FullName;
try
{
    var cacheDir = Path.Combine(root, "display-cache");
    var prefDir = Path.Combine(root, "browser-test");
    var prefs = new BrowserPreferences(prefDir);
    var browserOne = new LoginBrowser("test1", "Test One", Path.Combine(root, "Test Browser.exe"));
    var browserTwo = new LoginBrowser("test2", "Test Two", Path.Combine(root, "Other Browser.exe"));
    LoginBrowser[] available = [LoginBrowser.SystemDefault, browserOne, browserTwo];
    Check(prefs.Choice(null, available) == null && prefs.Choice("first", available) == null,
        "ask when adding or signing into an unconfigured profile");
    Check(prefs.Save("first", browserOne) && prefs.Save("second", browserTwo), "save separate browser choices");
    prefs = new BrowserPreferences(prefDir);
    Check(prefs.Choice("first", available) == browserOne && prefs.Choice("second", available) == browserTwo &&
        prefs.Choice(null, available) == null, "remember browser per account across restart");
    Check(prefs.Choice("first", [LoginBrowser.SystemDefault, browserTwo]) == null,
        "ask if saved browser is missing");
    Check(prefs.Save("first", LoginBrowser.SystemDefault) && prefs.Choice("first", available) == LoginBrowser.SystemDefault &&
        prefs.Save("first", null) && prefs.Choice("first", available) == null && prefs.Choice("second", available) == browserTwo,
        "change browser and ask again without resetting another account");
    var testUri = new Uri("https://auth.openai.com/example?key=a%20b&return=%26");
    var launch = browserOne.StartInfo(testUri);
    Check(!launch.UseShellExecute && launch.FileName == browserOne.Executable &&
        launch.ArgumentList.SequenceEqual(new[] { testUri.AbsoluteUri }), "single browser URL argument without shell");
    Check(LoginBrowser.SystemDefault.StartInfo(testUri) is { UseShellExecute: true } sys &&
        sys.FileName == testUri.AbsoluteUri, "system default browser uses Windows URL handler");
    var prefPath = Path.Combine(prefDir, "login-browsers.json");
    Check(!File.ReadAllText(prefPath).Contains("exe"), "no browser commands in preferences");
    File.WriteAllText(prefPath, """{"first":"other.exe"}""");
    Check(prefs.Choice("first", available) == null, "unknown browser setting cannot select an executable");
    File.WriteAllText(prefPath, "{");
    Check(prefs.Choice("first", available) == null, "damaged browser preferences show picker");
    Check(LoginBrowser.Installed().First() == LoginBrowser.SystemDefault, "browser discovery includes system default");
    var cache = new LimitCache(cacheDir);
    var stamp = DateTimeOffset.UtcNow;
    var sample = new Usage(new(45, stamp.AddHours(2)), new(70, stamp.AddDays(4)), "plus");
    Check(!cache.Update("one", sample, null, stamp).Stale, "fresh limits");
    cache.Save(["one"]);
    cache = new LimitCache(cacheDir);
    cache.Load();
    var cached = cache.Update("one", null, null, stamp.AddMinutes(2));
    Check(cached.Stale && cached.Hours?.Remaining == 45 && cached.Week?.CachedAt == stamp, "cached after restart");
    Check(cache.Update("two", null, null, stamp).Week == null, "separate cache by profile");
    var partial = cache.Update("one", new Usage(new(33, stamp.AddHours(2)), null, "plus"), null, stamp.AddMinutes(3));
    Check(partial.Hours?.Remaining == 33 && partial.Hours.CachedAt == null && partial.Week?.CachedAt == stamp, "partial limit update");
    var expired = cache.Update("one", null, null, stamp.AddHours(2));
    Check(expired.Hours == null && expired.Week?.Remaining == 70, "reset removes only expired window");
    cache.Save([]);
    cache = new LimitCache(cacheDir);
    cache.Load();
    Check(cache.Update("one", null, null, stamp.AddHours(3)).Week == null, "removed profile cache cleared");
    var home = Path.Combine(root, "home");
    var auth = Path.Combine(home, "auth.json");
    var storage = Path.Combine(root, "store");
    var store = new Store(home, storage, new TestProtection());
    const string phrase = "тестовый паролёк 🔒";
    if (args is ["--interop", var source, var destination])
    {
        Check(store.ImportProfiles(source, phrase) == (2, 0), "import Swift archive");
        var imported = store.Snapshot();
        Check(imported.Profiles.Any(s => s.Access == "fixture-2") && imported.Active == null, "interop refreshed test profile");
        store.ExportProfiles(imported.Profiles.Select(s => s.Profile.Id).ToArray(), destination, phrase);
        return;
    }
    await SwitchChecks.Run(Check, Reject);
    var first = Fixture("alpha");
    var fresh = Fixture("alpha", "fresh");
    var second = Fixture("beta");
    Check(LoginRequired.FromMessage("your refresh token was revoked")?.Message.Contains("отозвал") == true &&
        LoginRequired.FromMessage("your refresh token was already used")?.Message.Contains("использован") == true &&
        LoginRequired.FromMessage("refresh_token_expired")?.Message.Contains("истёк") == true,
        "distinguish revoked, reused and expired logins");
    Check(LoginRequired.FromMessage("HTTP 503 refresh token request failed") == null &&
        LoginRequired.FromMessage("401 unauthorized") == null, "temporary failure does not force browser login");
    var returnHome = Path.Combine(root, "return-home");
    var returnVault = Path.Combine(root, "return-store");
    var returnProtection = new TestProtection();
    var returning = new Store(returnHome, returnVault, returnProtection);
    returning.Import(second);
    var returnPath = Path.Combine(returnHome, "auth.json");
    var earlier = Fixture("alpha", "earlier", "2026-12-25T10:00:00Z");
    var browser = Fixture("alpha", "browser", "2026-12-25T10:03:00Z");
    File.WriteAllBytes(returnPath, earlier.Data);
    returning.Import(browser);
    returning = new Store(returnHome, returnVault, returnProtection);
    Check(returning.RefreshSnapshot().Profiles.Single(s => s.Profile.Id == first.Profile.Id).Access == browser.Access,
        "detecting older active session preserves fresh browser login");
    await returning.Switch(second.Profile.Id, _ => Task.CompletedTask);
    await returning.Switch(first.Profile.Id, _ => Task.CompletedTask);
    Check(File.ReadAllBytes(returnPath).SequenceEqual(browser.Data),
        "return after browser login while active restores newer saved login");
    var rotated = Fixture("alpha", "rotated", "2026-12-25T10:04:00Z");
    File.WriteAllBytes(returnPath, rotated.Data);
    await returning.Switch(second.Profile.Id, _ => Task.CompletedTask);
    await returning.Switch(first.Profile.Id, _ => Task.CompletedTask);
    Check(File.ReadAllBytes(returnPath).SequenceEqual(rotated.Data),
        "return preserves newer Codex renewal");
    var manual = Fixture("alpha", "manual", "2026-12-25T10:06:00Z");
    File.WriteAllBytes(returnPath, manual.Data);
    returning.RefreshSnapshot();
    var unchanged = File.ReadAllBytes(Path.Combine(returnVault, "profiles.bin"));
    returning.RefreshSnapshot();
    Check(File.ReadAllBytes(Path.Combine(returnVault, "profiles.bin")).SequenceEqual(unchanged),
        "unchanged active login does not rewrite vault");
    File.Delete(returnPath);
    Check(returning.RefreshSnapshot().Active == null, "manual logout leaves no active account");
    File.WriteAllBytes(returnPath, Fixture("unknown").Data);
    Check(returning.RefreshSnapshot().Profiles.Count == 2, "do not auto-save unknown accounts");
    File.WriteAllBytes(returnPath, second.Data);
    returning = new Store(returnHome, returnVault, returnProtection);
    returning.RefreshSnapshot();
    await returning.Switch(first.Profile.Id, _ => Task.CompletedTask);
    Check(File.ReadAllBytes(returnPath).SequenceEqual(manual.Data),
        "manual Desktop login survives external account change and Prism restart");
    var isolatedHome = Path.Combine(root, "background-home");
    var isolatedStore = new Store(isolatedHome, Path.Combine(root, "background-store"), new TestProtection());
    var isolatedClient = new Codex(isolatedHome, () => [new(Environment.ProcessPath!, true)]);
    var outdated = Fixture("beta", "expired");
    isolatedStore.Import(outdated);
    var activePath = Path.Combine(isolatedHome, "auth.json");
    File.WriteAllBytes(activePath, first.Data);
    var renewed = await isolatedClient.SavedLimits(isolatedStore, outdated, default);
    Check(renewed.Hours?.Remaining == 64 && isolatedStore.Snapshot().Profiles.Single().Access == "fake-renewed",
        "renew inactive limits in isolated home");
    Check(File.ReadAllBytes(activePath).SequenceEqual(first.Data), "background renewal preserves active login");
    await Reject(() => isolatedStore.WithSavedProfile(outdated, _ => Task.FromResult(renewed)),
        "stale snapshot cannot overwrite newer login");
    var pending = new[] { Fixture("one"), Fixture("two"), Fixture("three") };
    foreach (var profile in pending) isolatedStore.Import(profile);
    var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var writes = pending.Select(profile => isolatedStore.WithSavedProfile(profile, async folder =>
    {
        File.WriteAllBytes(Path.Combine(folder, "auth.json"), Fixture(profile.Profile.Name, "updated").Data);
        await gate.Task;
        return renewed;
    })).ToArray();
    gate.SetResult();
    await Task.WhenAll(writes);
    Check(isolatedStore.Snapshot().Profiles.Count(p => p.Access == "fake-updated") == pending.Length &&
        File.ReadAllBytes(activePath).SequenceEqual(first.Data), "concurrent inactive renewals preserve each update and active login");
    var client = new Codex(home, () => [new(Environment.ProcessPath!, true), new(Environment.ProcessPath!, false)]);
    var catalog = await client.HistoryChoices(default);
    Check(catalog is [{ Title: "Other local chat" }], "picker includes chats outside the current account");
    var historyFile = Path.Combine(root, "current.prismhistory");
    await Reject(() => client.ExportHistory(historyFile, phrase, (_, _) => { }, default, new HistoryScope.Current()),
        "current account filter excludes unrelated local history");
    Check(!File.Exists(historyFile), "empty scope leaves no archive");
    var previousSettings = JsonSerializer.Deserialize<Dashboard.SyncSettings>(
        """{"Provider":1,"Folder":"drive","Workspace":"local","Automatic":true,"ProtectedKey":"AQ==","Last":""}""")!;
    Check(previousSettings.Automatic && previousSettings.Minutes == 5, "old sync schedule defaults to five minutes");
    var changedSettings = previousSettings with { IntervalMinutes = 37 };
    var restored = JsonSerializer.Deserialize<Dashboard.SyncSettings>(JsonSerializer.Serialize(changedSettings))!;
    Check(restored.Minutes == 37 && restored.ProtectedKey.SequenceEqual(previousSettings.ProtectedKey),
        "custom sync interval survives reload with saved password");
    Check((changedSettings with { IntervalMinutes = 0 }).Minutes == 5 &&
          (changedSettings with { IntervalMinutes = 1441 }).Minutes == 5 &&
          (changedSettings with { IntervalMinutes = 1 }).Minutes == 1 &&
          (changedSettings with { IntervalMinutes = 1440 }).Minutes == 1440, "sync period bounds");
    const string syncPassword = "7";
    var cloud = Directory.CreateDirectory(Path.Combine(root, "drive")).FullName;
    var receiver = new Codex(Path.Combine(root, "receiver"), () => [new(Environment.ProcessPath!, true)]);
    var sent = await client.SyncChats(cloud, root, syncPassword, () => true, default);
    Check(sent.Sent == 1 && Directory.GetFiles(cloud, "*.prismchat").Length == 1, "encrypted per-chat file");
    var repeated = await client.SyncChats(cloud, root, syncPassword, () => true, default);
    Check(repeated.Sent == 0, "unchanged chat is not sent again");
    await Reject(() => receiver.SyncChats(cloud, root, "8", () => true, default), "sync rejects another key");
    var deferred = await receiver.SyncChats(cloud, root, syncPassword, () => false, default);
    Check(deferred.Pending == 1 && deferred.Added == 0, "sync waits for idle Codex");
    var received = await receiver.SyncChats(cloud, root, syncPassword, () => true, default);
    Check(received.Added == 1, "new sync chat placed in local workspace");
    static string Touch(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "");
        return path;
    }
    var package = Path.Combine(root, "WindowsApps", "OpenAI.Codex");
    var local = Path.Combine(root, "Local");
    var programs = Path.Combine(root, "Program Files");
    var bin = Path.Combine(root, "bin");
    var winCli = Touch(Path.Combine(bin, "codex.exe"));
    var gui = Path.Combine(package, "app");
    Touch(Path.Combine(gui, "Codex.exe"));
    Touch(Path.Combine(gui, "resources", "app.asar"));
    var msix = Touch(Path.Combine(gui, "resources", "codex.exe"));
    var relocated = Touch(Path.Combine(local, "OpenAI", "Codex", "bin", "abcde01234", "codex.exe"));
    var windows = RuntimeLocator.WindowsDesktop([package], local, programs);
    var candidates = RuntimeLocator.Candidates(windows, [gui, bin], true).ToArray();
    Check(candidates.SequenceEqual([new CodexBinary(msix, true), new(relocated, true), new(winCli, false)]),
        "Store Desktop before CLI, skip GUI executable");
    var uninstalled = RuntimeLocator.WindowsDesktop([], local, programs);
    Check(RuntimeLocator.Candidates(uninstalled, [bin], true).Single() == new CodexBinary(winCli, false),
        "ignore stale Store binaries after uninstall");
    var standalone = Touch(Path.Combine(local, "Programs", "Codex", "resources", "codex.exe"));
    Check(RuntimeLocator.Candidates(uninstalled, [], true).Single() == new CodexBinary(standalone, true),
        "standalone Windows desktop without CLI");
    var linuxCli = Touch(Path.Combine(root, "linux-bin", "codex"));
    var linux = RuntimeLocator.LinuxDesktop([Path.Combine(root, "opt")]);
    var linuxDesktop = Touch(Path.Combine(root, "opt", "codex-desktop", "resources", "codex"));
    Check(RuntimeLocator.Candidates(linux, [], false, linuxCli).First() == new CodexBinary(linuxDesktop, true),
        "Linux Desktop takes priority over configured CLI");
    File.Delete(linuxDesktop);
    Check(RuntimeLocator.Candidates(linux, ["relative", Path.GetDirectoryName(linuxCli)!], false).Single() ==
        new CodexBinary(linuxCli, false), "Linux CLI fallback");
    var empty = Directory.CreateDirectory(Path.Combine(root, "read-only")).FullName;
    var readOnly = new Codex(empty, () => [new(Environment.ProcessPath!, true)]);
    var current = await readOnly.ReadCurrent(default);
    Check(readOnly.Source == "Codex Desktop" && current.Profile?.Email == "beta@example.com" &&
        current.Limits?.Hours?.Remaining == 64 && !File.Exists(Path.Combine(empty, "auth.json")),
        "read-only Desktop account and limits without exporting login");
    var fallback = new Codex(empty, () => [new(Path.Combine(root, "gone"), true), new(Environment.ProcessPath!, false)]);
    await fallback.Check();
    Check(fallback.Source == "Codex CLI", "fallback when Desktop cannot start");
    await Reject(() => new Codex(empty, () => []).Check(), "no runtime installed");
    await Reject(() => client.Limits(Fixture("alpha", "expired"), default), "Desktop auth failure");
    Check(client.Source == "Codex Desktop", "keep Desktop on rejected request");
    Check(first.Profile.Id != second.Profile.Id && first.Profile.Id == fresh.Profile.Id, "stable IDs within one workspace");
    store.Import(second);
    var vault = File.ReadAllBytes(Path.Combine(storage, "profiles.bin"));
    Check(!Encoding.UTF8.GetString(vault).Contains("fake-refresh"), "protected vault");
    await Reject(() => store.Switch(second.Profile.Id, _ => throw new PrismException("fail")), "failed first activation");
    Check(!File.Exists(auth), "failed first activation removed staged auth");
    File.WriteAllBytes(auth, first.Data);
    var initial = store.Snapshot();
    Check(initial.Active?.Profile.Id == first.Profile.Id && initial.Profiles.Count == 1,
        "show Desktop file login without saving it");
    var lastWrite = store.AuthModified;
    store.Import();
    File.WriteAllBytes(auth, fresh.Data);
    File.SetLastWriteTimeUtc(auth, lastWrite.AddSeconds(5));
    Check(store.AuthModified != lastWrite && store.Snapshot().Active!.Data.SequenceEqual(fresh.Data),
        "detect externally refreshed login");
    var path = Path.Combine(root, "transfer.prism");
    var ids = new[] { first.Profile.Id, second.Profile.Id };
    await Reject(() => Task.Run(() => store.ExportProfiles(ids, path, "short")), "short password rejected");
    store.ExportProfiles(ids, path, phrase);
    var archive = File.ReadAllBytes(path);
    store.ExportProfiles(ids, path, phrase);
    Check(!File.ReadAllBytes(path).SequenceEqual(archive) && !Encoding.UTF8.GetString(archive).Contains("fake-refresh"),
        "authenticated export uses random salt and nonce");
    var other = new Store(Path.Combine(root, "imported"), Path.Combine(root, "other"), new TestProtection());
    await Reject(() => Task.Run(() => other.ImportProfiles(path, phrase + "!")), "wrong password rejected");
    archive[35] ^= 1;
    await Reject(() => Task.Run(() => Transfer.Open(archive, phrase)), "corrupt file rejected");
    Check(other.Snapshot().Profiles.Count == 0, "rejected transfer leaves vault unchanged");
    other.Import(second);
    Check(other.ImportProfiles(path, phrase.Normalize(NormalizationForm.FormD)) == (1, 1) &&
          other.ImportProfiles(path, phrase) == (0, 2), "merge is idempotent");
    Check(other.Snapshot().Profiles.Any(s => s.Access == fresh.Access) && other.Snapshot().Active == null &&
        File.ReadAllBytes(auth).SequenceEqual(fresh.Data), "transfer latest saved login without switching");
    await Reject(() => store.Switch(second.Profile.Id, _ => throw new PrismException("fail")), "verification rejection");
    Check(File.ReadAllBytes(auth).SequenceEqual(fresh.Data), "rollback restores current bytes");
    await Reject(() => store.Switch(second.Profile.Id, client.Verify, () => throw new PrismException("reopened")),
        "reopened desktop blocked under store lock");
    Check(File.ReadAllBytes(auth).SequenceEqual(fresh.Data), "guard did not replace active login");
    await store.Switch(second.Profile.Id, client.Verify);
    var currentLimits = await client.ActiveLimits(second.Profile, default);
    Check(currentLimits.Hours?.Remaining == 64 && File.ReadAllBytes(auth).SequenceEqual(second.Data),
        "current limits use Codex login without switching");
    await Reject(() => client.ActiveLimits(first.Profile, default), "reject current limits for a different profile");
    File.WriteAllBytes(auth, Fixture("beta", "metadata-down").Data);
    Check((await client.ActiveLimits(second.Profile, default)).Hours?.Remaining == 64,
        "metadata outage permits isolated limits read");
    File.WriteAllBytes(auth, second.Data);
    await Reject(() => client.ActiveLimits(second.Profile with { Email = "other@example.com" }, default),
        "reject current limits when Codex reports a different email");
    var snapshot = store.Snapshot();
    Check(snapshot.Active?.Profile.Id == second.Profile.Id && snapshot.Profiles.Any(s => s.Data.SequenceEqual(fresh.Data)),
        "verified switch preserves latest credentials");
    await Reject(() => Task.Run(() => store.Remove(second.Profile.Id)), "active profile cannot be deleted");
    await Reject(() => store.Switch(first.Profile.Id, _ =>
    {
        File.WriteAllBytes(auth, second.Data);
        throw new PrismException("fail");
    }), "external replacement detected");
    Check(File.ReadAllBytes(auth).SequenceEqual(second.Data), "external write preserved");
    var login = await client.Login(default, url => Check(url.Host == "auth.openai.com", "browser URL validated"));
    Check(login.Profile.Id == first.Profile.Id && File.ReadAllBytes(auth).SequenceEqual(second.Data),
        "isolated browser login");
    if (OperatingSystem.IsWindows())
    {
        string? busyFolder = null;
        FileStream? plugin = null;
        try
        {
            var result = await client.Login(default, url =>
            {
                var name = url.Fragment.TrimStart('#');
                if (!name.StartsWith("Prism-") || Path.GetFileName(name) != name) throw new Exception("fixture path");
                busyFolder = Path.Combine(Path.GetTempPath(), name);
                var folder = Directory.CreateDirectory(Path.Combine(busyFolder, ".tmp", "plugins-clone-test"));
                plugin = File.Create(Path.Combine(folder.FullName, "FETCH_HEAD"));
            });
            Check(result.Profile.Id == first.Profile.Id && !File.Exists(Path.Combine(busyFolder!, "auth.json")) &&
                File.ReadAllBytes(auth).SequenceEqual(second.Data), "browser login survives locked plugin and clears temporary credentials");
            returning.Import(result);
            Check(returning.Snapshot().Profiles.Any(s => s.Data.SequenceEqual(result.Data)),
                "browser login is persisted before plugin unlock");
        }
        finally { plugin?.Dispose(); }
        for (int i = 0; i < 50 && Directory.Exists(busyFolder); i++) await Task.Delay(100);
        Check(!Directory.Exists(busyFolder), "browser login workspace removed after unlock");
    }
    var limits = await client.Limits(second, default);
    Check(limits.Hours?.Remaining == 64 && limits.Week?.Remaining == 0 &&
          limits.Hours.Reset == DateTimeOffset.FromUnixTimeSeconds(1800000000) && limits.Plan == "free",
          "limits and confirmed free status");
    await Reject(() => client.Limits(Fixture("alpha", "expired"), default), "read-only usage refuses token renewal");
    foreach (var status in new[] { "403", "429" })
    {
        try
        {
            await client.SavedLimits(store, Fixture("alpha", status), default);
            throw new Exception("Expected limit request rejection");
        }
        catch (PrismException ex)
        {
            Check(ex is not RenewalRequired && ex.Message.Contains(status) && !ex.Temporary,
                $"HTTP {status} skips session renewal and immediate retry");
        }
    }
    var missing = Usage.Parse(JsonNode.Parse("""{"rateLimits":{"planType":"unknown","primary":{"windowDurationMins":300,"usedPercent":2}}}""")!);
    Check(missing.Week == null && missing.Plan == null && missing.Hours is { Reset: null }, "missing values remain unknown");
    store.Remove(first.Profile.Id);
    Check(store.Snapshot().Profiles.Count == 1, "remove inactive profile");
    await Reject(() => Task.Run(() => Files.Replace(auth, first.Data, second.Data)), "stale write refused");
    if (!OperatingSystem.IsWindows())
    {
        var link = Path.Combine(root, "link");
        File.CreateSymbolicLink(link, auth);
        await Reject(() => Task.Run(() => Files.Read(link)), "symlink refused");
    }
    if (args.Contains("--live-runtime"))
    {
        var isolated = Directory.CreateDirectory(Path.Combine(root, "empty")).FullName;
        var live = new Codex(isolated);
        await live.Check();
        var result = await live.ReadCurrent(default);
        Check(result.Profile == null && !File.Exists(Path.Combine(isolated, "auth.json")),
            $"real {live.Source} config and empty login in an isolated home");
    }
    if (OperatingSystem.IsWindows() || args.Contains("--keyring"))
    {
        var sealedData = new SystemProtection().Seal(first.Data);
        Check(new SystemProtection().Open(sealedData).SequenceEqual(first.Data), "OS protection round trip");
    }
}
finally { Directory.Delete(root, true); }

static void Server()
{
    var mode = Environment.GetCommandLineArgs();
    var folder = Environment.GetEnvironmentVariable("CODEX_HOME")!;
    var expired = false;
    static void Send(object message) => Console.WriteLine(JsonSerializer.Serialize(message));
    while (Console.ReadLine() is string line)
    {
        var request = JsonNode.Parse(line)!;
        var id = request["id"]?.GetValue<int>();
        var method = request["method"].Text();
        var p = request["params"];
        switch (method)
        {
            case "initialize": Send(new { id, result = new { } }); break;
            case "project/list": Send(new { id, result = new { data = Array.Empty<object>() } }); break;
            case "thread/list":
                var include = p!["currentAccountOnly"]!.GetValue<bool>() == false && !p["archived"]!.GetValue<bool>();
                object[] rows = include && Path.GetFileName(folder) != "receiver"
                    ? [new { id = "01912345-1234-7000-8000-0123456789ab", name = "Other local chat" }] : [];
                Send(new { id, result = new { data = rows } });
                break;
            case "thread/turns/list":
                var userItem = new { type = "userMessage", content = new[] { new { type = "text", text = "test message" } } };
                Send(new { id, result = new { data = new[] { new { items = new[] { userItem } } } } });
                break;
            case "thread/read":
                Send(new { id, result = new { thread = new { id = p!["threadId"].Text() } } });
                break;
            case "thread/name/set": Send(new { id, result = new { } }); break;
            case "config/read": Send(new { id, result = new { config = new { cli_auth_credentials_store = "file" } } }); break;
            case "account/read":
                if (File.Exists(Path.Combine(folder, "auth.json")) &&
                    Session.Parse(File.ReadAllBytes(Path.Combine(folder, "auth.json"))).Access == "fake-metadata-down")
                {
                    Send(new { id, error = new { message = "HTTP 503" } });
                    break;
                }
                if (p?["refreshToken"]?.GetValue<bool>() == false &&
                    File.Exists(Path.Combine(folder, "auth.json")) &&
                    Session.Parse(File.ReadAllBytes(Path.Combine(folder, "auth.json"))).Access == "fake-expired")
                {
                    Send(new { id, error = new { message = "401 Unauthorized" } });
                    break;
                }
                if (p?["refreshToken"]?.GetValue<bool>() == true)
                {
                    var loginPath = Path.Combine(folder, "auth.json");
                    if (Session.Parse(File.ReadAllBytes(loginPath)).Access != "fake-expired") return;
                    File.WriteAllBytes(loginPath, Fixture("beta", "renewed").Data);
                }
                Send(new { id, result = new { account = new { type = "chatgpt", email = "beta@example.com" } } });
                break;
            case "account/login/start":
                if (p?["type"].Text() == "chatgpt")
                {
                    if (!mode.Contains("cli_auth_credentials_store=\"file\"") || File.Exists(Path.Combine(folder, "auth.json"))) return;
                    File.WriteAllBytes(Path.Combine(folder, "auth.json"), Fixture("alpha").Data);
                    Send(new { method = "account/login/completed", @params = new { success = true, loginId = "test" } });
                    Send(new { id, result = new { authUrl = "https://auth.openai.com/example#" + Path.GetFileName(folder), loginId = "test" } });
                }
                else
                {
                    if (!mode.Contains("cli_auth_credentials_store=\"ephemeral\"") || p?["refreshToken"] != null ||
                        p?["chatgptAccountId"].Text() != "shared" || File.Exists(Path.Combine(folder, "auth.json"))) return;
                    expired = p["accessToken"].Text() == "fake-expired";
                    var access = p["accessToken"].Text();
                    if (access is "fake-403" or "fake-429")
                    {
                        Send(new { id, error = new { message = "HTTP " + access[5..] } });
                        break;
                    }
                    Send(new { id, result = new { type = "chatgptAuthTokens" } });
                }
                break;
            case "account/rateLimits/read":
                if (expired) Send(new { id, method = "account/chatgptAuthTokens/refresh" });
                else Send(new
                {
                    id,
                    result = new
                    {
                        rateLimitsByLimitId = new
                        {
                            codex = new
                            {
                                planType = "free",
                                primary = new { windowDurationMins = 10080, usedPercent = 100 },
                                secondary = new { windowDurationMins = 300, usedPercent = 36, resetsAt = 1800000000 }
                            }
                        }
                    }
                });
                break;
        }
    }
}

internal sealed class TestProtection : IProtection
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    public byte[] Seal(byte[] data)
    {
        var bytes = new byte[data.Length + 28];
        RandomNumberGenerator.Fill(bytes.AsSpan(0, 12));
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(bytes.AsSpan(0, 12), data, bytes.AsSpan(28), bytes.AsSpan(12, 16));
        return bytes;
    }
    public byte[] Open(byte[] data)
    {
        var plain = new byte[data.Length - 28];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
        return plain;
    }
}
