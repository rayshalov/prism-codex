import Darwin
import Foundation
import PrismCore

private struct CheckFailure: Error { let label: String }

private func check(_ passed: Bool, _ label: String) throws {
    if !passed { throw CheckFailure(label: label) }
}

private final class MemorySecrets: SecretStore, @unchecked Sendable {
    private var values: [String: Data] = [:]
    private let lock = NSLock()
    func load(_ id: String) throws -> Data? { lock.lock(); defer { lock.unlock() }; return values[id] }
    func save(_ data: Data, id: String) throws { lock.lock(); defer { lock.unlock() }; values[id] = data }
    func remove(_ id: String) throws { lock.lock(); defer { lock.unlock() }; values[id] = nil }
}

private actor Gate {
    private var continuation: CheckedContinuation<Void, Never>?
    func wait() async { await withCheckedContinuation { continuation = $0 } }
    var waiting: Bool { continuation != nil }
    func release() { continuation?.resume(); continuation = nil }
}

private func fixture(_ user: String, workspace: String = "test-team", revision: String = "1") throws -> Credential {
    let claims: [String: Any] = [
        "sub": user, "email": "\(user)@example.com", "name": user.capitalized,
        "https://api.openai.com/auth": ["chatgpt_user_id": user, "chatgpt_account_id": workspace, "chatgpt_plan_type": "plus"]
    ]
    let jwt = try JSONSerialization.data(withJSONObject: claims, options: [.sortedKeys]).base64EncodedString()
        .replacingOccurrences(of: "=", with: "").replacingOccurrences(of: "+", with: "-").replacingOccurrences(of: "/", with: "_")
    let value: [String: Any] = [
        "auth_mode": "chatgpt",
        "tokens": ["id_token": "test.\(jwt).test", "account_id": workspace, "access_token": "fixture-\(revision)",
                   "refresh_token": "fixture-only-\(revision)"]
    ]
    return try Credential(JSONSerialization.data(withJSONObject: value, options: [.sortedKeys]))
}

private func record(_ name: String, _ body: () async throws -> Void) async throws {
    try await body()
    print("PASS \(name)")
}

@main
struct Checks {
    static func main() async {
        if CommandLine.arguments.contains("app-server") {
            do { try mockServer() }
            catch { exit(2) }
            return
        }
        do {
            if CommandLine.arguments.count == 4 && ["--history-export","--history-import","--sync"].contains(CommandLine.arguments[1]) {
                try await HistoryCheck.run()
                return
            }
            try await tests()
        } catch let failure as CheckFailure {
            print("FAIL \(failure.label)")
            exit(1)
        } catch {
            print("FAIL \(String(describing: error))")
            exit(1)
        }
    }

    static func tests() async throws {
        let root = FileManager.default.temporaryDirectory.appendingPathComponent("prism-tests-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: false,
                                                attributes: [.posixPermissions: 0o700])
        defer { try? FileManager.default.removeItem(at: root) }
        let home = root.appendingPathComponent("codex")
        let auth = home.appendingPathComponent("auth.json")
        let appData = root.appendingPathComponent("registry")
        let memory = MemorySecrets()
        let store = AccountStore(home: home, root: appData, secrets: memory)
        let alex = try fixture("alex"), rotatedAlex = try fixture("alex", revision: "2"), dana = try fixture("dana")
        let stage = root.appendingPathComponent("rpc")
        try FileManager.default.createDirectory(at: stage, withIntermediateDirectories: false)
        let executable = URL(fileURLWithPath: CommandLine.arguments[0]).standardizedFileURL
        let runtime = CodexRuntime(executable: executable)

        try await record("picker includes other local chats and current account scope excludes them") {
            let choices = try await runtime.historyChoices(home: stage)
            try check(choices.map { $0.title } == ["Other local chat"], "unexpected catalog")
            let url = root.appendingPathComponent("current.prismhistory")
            do {
                _ = try await runtime.exportHistory(home: stage, to: url, password: "synthetic history", scope: .current) { _, _ in }
                try check(false, "current scope included other chats")
            } catch PrismError.historyEmpty {}
            try check(!FileManager.default.fileExists(atPath: url.path), "empty scope wrote a file")
        }

        try await record("distinct identities sharing a workspace and stable token refresh") {
            try check(alex.identity.id != dana.identity.id, "same workspace collapsed two users")
            try check(alex.identity.id == rotatedAlex.identity.id, "refresh changed the identity")
            let otherWorkspace = try fixture("alex", workspace: "different")
            try check(alex.identity.id != otherWorkspace.identity.id, "different workspaces collapsed")
        }

        try await record("manual Codex sign-in survives restart and older active login cannot replace it") {
            let folder = root.appendingPathComponent("manual")
            let path = folder.appendingPathComponent("auth.json")
            let secrets = MemorySecrets()
            let vault = root.appendingPathComponent("manual-vault")
            let local = AccountStore(home: folder, root: vault, secrets: secrets)
            func dated(_ value: Credential, _ stamp: String) throws -> Credential {
                var object = try JSONSerialization.jsonObject(with: value.data) as! [String: Any]
                object["last_refresh"] = stamp
                return try Credential(JSONSerialization.data(withJSONObject: object))
            }
            let old = try dated(alex, "2026-01-01T10:00:00Z")
            let fresh = try dated(rotatedAlex, "2026-01-01T11:00:00.123456Z")
            let id = alex.identity.id
            try PrivateFile.write(fresh.data, to: path, replacing: nil)
            _ = try await local.snapshot(rememberKnown: true)
            try check(try secrets.load(id) == nil, "saved unknown account")
            _ = try await local.save(old)
            _ = try await local.snapshot(rememberKnown: true)
            try check(try secrets.load(id) == fresh.data, "manual login lost")
            try PrivateFile.write(old.data, to: path, replacing: fresh.data)
            let restarted = AccountStore(home: folder, root: vault, secrets: secrets)
            _ = try await restarted.snapshot(rememberKnown: true)
            _ = try await restarted.save(dana)
            _ = try await restarted.activate(dana.identity.id) { _ in }
            _ = try await restarted.activate(id) { _ in }
            try check(try PrivateFile.read(path) == fresh.data, "stale login restored")
        }

        try await record("import, switch, and preserve freshly refreshed previous credentials") {
            try PrivateFile.write(alex.data, to: auth, replacing: nil)
            _ = try await store.importCurrent()
            _ = try await store.save(dana)
            try PrivateFile.write(rotatedAlex.data, to: auth, replacing: alex.data)
            let selected = try await store.activate(dana.identity.id) { expected in
                let data = try PrivateFile.read(auth)
                try check(data == dana.data && expected.id == dana.identity.id, "wrong staged credential")
            }
            let saved = try memory.load(alex.identity.id)
            let snapshot = try await store.snapshot()
            let mode = try FileManager.default.attributesOfItem(atPath: auth.path)[.posixPermissions] as? Int
            try check(selected.id == dana.identity.id && snapshot.active?.id == selected.id &&
                      snapshot.profiles.count == 2 && saved == rotatedAlex.data && mode == 0o600, "incorrect commit")
        }

        let archive = root.appendingPathComponent("source.prism")
        let phrase = "тестовый паролёк 🔒"
        let ids = [alex.identity.id, dana.identity.id]
        let otherSecrets = MemorySecrets()
        let other = AccountStore(home: root.appendingPathComponent("clean"), root: root.appendingPathComponent("archive"),
                                 secrets: otherSecrets)
        try await record("encrypted export, unique salts, active login unchanged") {
            do {
                try await store.exportProfiles(ids: ids, to: archive, password: "short")
                throw CheckFailure(label: "weak password accepted")
            } catch PrismError.weakPassword {}
            try await store.exportProfiles(ids: ids, to: archive, password: phrase)
            let first = try Data(contentsOf: archive)
            try await store.exportProfiles(ids: ids, to: archive, password: phrase)
            let next = try Data(contentsOf: archive)
            let original = try PrivateFile.read(auth)
            try check(first != next && original == dana.data && first.range(of: Data("fixture-only".utf8)) == nil &&
                      next.range(of: Data("example.com".utf8)) == nil, "export leaked data or reused salt")
        }
        try await record("invalid password and modified archive leave destination empty") {
            do {
                _ = try await other.importProfiles(from: archive, password: phrase + "!")
                throw CheckFailure(label: "wrong password accepted")
            } catch PrismError.invalidArchive {}
            var bad = try Data(contentsOf: archive)
            bad[35] ^= 1
            let broken = root.appendingPathComponent("broken.prism")
            try bad.write(to: broken)
            do {
                _ = try await other.importProfiles(from: broken, password: phrase)
                throw CheckFailure(label: "modified file accepted")
            } catch PrismError.invalidArchive {}
            try check(try await other.snapshot().profiles.isEmpty, "changed on failed import")
        }
        try await record("rollback on second keychain conflict") {
            try otherSecrets.save(dana.data, id: dana.identity.id)
            do {
                _ = try await other.importProfiles(from: archive, password: phrase)
                throw CheckFailure(label: "unregistered keychain item overwritten")
            } catch PrismError.changed {}
            try check(try otherSecrets.load(alex.identity.id) == nil, "partial import")
            try otherSecrets.remove(dana.identity.id)
        }
        try await record("encrypted import skips duplicates without changing active login") {
            _ = try await other.save(alex)
            let counts = try await other.importProfiles(from: archive, password: phrase.decomposedStringWithCanonicalMapping)
            let again = try await other.importProfiles(from: archive, password: phrase)
            let result = try await other.snapshot()
            try check(counts == (1, 1) && again == (0, 2) && result.profiles.count == 2 && result.active == nil, "merge")
            try check(try otherSecrets.load(alex.identity.id) == alex.data, "duplicate replaced local profile")
        }
        if CommandLine.arguments.contains("--interop") {
            try await record("Swift to .NET to Swift with two synthetic accounts and a Unicode password") {
                let output = root.appendingPathComponent("return.prism")
                let process = Process()
                process.executableURL = URL(fileURLWithPath: "/usr/bin/env")
                process.arguments = ["dotnet", "Desktop/Checks/bin/Release/net10.0/Checks.dll", "--interop", archive.path, output.path]
                try process.run()
                process.waitUntilExit()
                try check(process.terminationStatus == 0, "desktop import failed")
                let restored = AccountStore(home: root.appendingPathComponent("foreign"), root: root.appendingPathComponent("received"),
                                             secrets: MemorySecrets())
                let counts = try await restored.importProfiles(from: output, password: phrase)
                let snapshot = try await restored.snapshot()
                try check(counts == (2, 0) && Set(snapshot.profiles.map(\.id)) == Set(ids), "interop identities")
            }
        }

        try await record("verification failure restores original bytes") {
            do {
                _ = try await store.activate(alex.identity.id) { _ in throw PrismError.verification }
                throw CheckFailure(label: "verification accepted a failure")
            } catch PrismError.verification {}
            let data = try PrivateFile.read(auth)
            try check(data == dana.data, "rollback did not restore exact bytes")
        }

        try await record("failed activation with no previous login removes staged credential") {
            let empty = root.appendingPathComponent("empty")
            let other = AccountStore(home: empty, root: root.appendingPathComponent("other"), secrets: MemorySecrets())
            _ = try await other.save(alex)
            do {
                _ = try await other.activate(alex.identity.id) { _ in throw PrismError.verification }
                throw CheckFailure(label: "failed initial activation appeared successful")
            } catch PrismError.verification {}
            let data = try PrivateFile.read(empty.appendingPathComponent("auth.json"))
            try check(data == nil, "failed first activation left an active credential")
        }

        try await record("corrupt or mismatched saved credential cannot overwrite active account") {
            try memory.save(dana.data, id: alex.identity.id)
            do {
                _ = try await store.activate(alex.identity.id) { _ in throw CheckFailure(label: "verifier called on wrong identity") }
                throw CheckFailure(label: "mismatch accepted")
            } catch PrismError.verification {}
            try memory.save(rotatedAlex.data, id: alex.identity.id)
            let data = try PrivateFile.read(auth)
            try check(data == dana.data, "mismatch altered auth.json")
        }

        try await record("concurrent operations are excluded while verification is pending") {
            let gate = Gate()
            let task = Task { try await store.activate(alex.identity.id) { _ in await gate.wait() } }
            for _ in 0..<100 {
                if await gate.waiting { break }
                try await Task.sleep(nanoseconds: 5_000_000)
            }
            let waiting = await gate.waiting
            try check(waiting, "verification did not start")
            let second = AccountStore(home: home, root: appData, secrets: memory)
            do {
                _ = try await second.importCurrent()
                await gate.release()
                _ = try await task.value
                throw CheckFailure(label: "second instance bypassed lease")
            } catch PrismError.busy {}
            task.cancel()
            await gate.release()
            do {
                _ = try await task.value
                throw CheckFailure(label: "cancelled verification committed")
            } catch is CancellationError {}
            let data = try PrivateFile.read(auth)
            try check(data == dana.data, "cancelled transaction failed to roll back")
        }

        try await record("external replacement is preserved if rollback would overwrite it") {
            let third = try fixture("third")
            do {
                _ = try await store.activate(alex.identity.id) { _ in
                    try PrivateFile.write(third.data, to: auth, replacing: rotatedAlex.data)
                    throw PrismError.verification
                }
                throw CheckFailure(label: "concurrent change accepted")
            } catch PrismError.rollback {}
            let data = try PrivateFile.read(auth)
            try check(data == third.data, "rolled back over newer external credential")
        }

        try await record("symlink and stale replacement are refused") {
            let marker = root.appendingPathComponent("outside")
            let link = root.appendingPathComponent("link")
            try PrivateFile.write(Data([1]), to: marker, replacing: nil)
            try FileManager.default.createSymbolicLink(at: link, withDestinationURL: marker)
            do {
                try PrivateFile.write(Data([2]), to: link, replacing: nil)
                throw CheckFailure(label: "symlink accepted")
            } catch PrismError.unsafeFile {}
            do {
                try PrivateFile.write(Data([2]), to: marker, replacing: nil)
                throw CheckFailure(label: "stale replace succeeded")
            } catch PrismError.changed {}
            let data = try PrivateFile.read(marker)
            try check(data == Data([1]), "unsafe write modified the target")
        }

        try await record("browser login uses a temporary CODEX_HOME and leaves active auth unchanged") {
            let before = try PrivateFile.read(auth)
            let credential = try await runtime.signIn { url in url.host == "auth.openai.com" }
            let after = try PrivateFile.read(auth)
            try check(credential.identity.id == dana.identity.id && before == after, "sign-in touched active auth")
        }

        try await record("RPC checks effective file mode and verifies the selected identity") {
            try await runtime.checkStorage(home: stage)
            try await runtime.verify(dana.identity, home: stage)
            do {
                try await runtime.verify(alex.identity, home: stage)
                throw CheckFailure(label: "RPC accepted wrong email")
            } catch PrismError.verification {}
            try Data().write(to: stage.appendingPathComponent("use-keyring"))
            do {
                try await runtime.checkStorage(home: stage)
                throw CheckFailure(label: "keyring configuration accepted")
            } catch PrismError.storageMode {}
        }

        try await record("usage picks the current credential or the matching saved credential") {
            let active = try fixture("third")
            let fresh = try fixture("third", revision: "3")
            _ = try await store.save(active)
            let before = try PrivateFile.read(auth)
            try PrivateFile.write(fresh.data, to: auth, replacing: before)
            let current = try await store.credentialForUsage(active.identity.id)
            let inactive = try await store.credentialForUsage(dana.identity.id)
            let unchanged = try PrivateFile.read(auth)
            try check(current.data == fresh.data && inactive.data == dana.data && unchanged == fresh.data,
                      "quota read picked stale or wrong credentials")
        }

        try await record("usage selects the Codex bucket and identifies both durations regardless of order") {
            let before = try PrivateFile.read(auth)
            let usage = try await runtime.usage(for: dana)
            let after = try PrivateFile.read(auth)
            try check(usage.fiveHours?.remainingPercent == 67.5 && usage.week?.remainingPercent == 0 &&
                      usage.week?.resetsAt == Date(timeIntervalSince1970: 1_794_000_000) && before == after,
                      "incorrect windows or live auth changed")
        }

        try await record("a confirmed free plan overrides the saved paid plan without quota windows") {
            let paid = try fixture("dana", revision: "free")
            let usage = try await runtime.usage(for: paid)
            try check(paid.identity.plan == "plus" && usage.plan == "free" &&
                      usage.fiveHours == nil && usage.week == nil, "downgrade not detected")
        }

        try await record("Codex plan wins over the legacy snapshot and unknown is not free") {
            let paid = try await runtime.usage(for: fixture("dana", revision: "upgrade"))
            let unknown = try await runtime.usage(for: fixture("dana", revision: "unknown"))
            try check(paid.plan == "pro" && unknown.plan == nil, "incorrect subscription status")
        }

        try await record("missing windows and reset timestamps remain unknown") {
            let partial = try await runtime.usage(for: fixture("dana", revision: "partial"))
            try check(partial.fiveHours?.remainingPercent == 44 && partial.fiveHours?.resetsAt == nil &&
                      partial.week == nil && partial.plan == nil, "unknown window displayed as an allowance")
        }

        try await record("expired quota token refuses a refresh instead of touching saved sessions") {
            let expired = try fixture("dana", revision: "expired")
            let before = try PrivateFile.read(auth)
            do {
                _ = try await runtime.usage(for: expired)
                throw CheckFailure(label: "expired quota token was renewed")
            } catch PrismError.usageReauthentication {}
            let after = try PrivateFile.read(auth)
            try check(before == after, "expired quota attempt changed auth.json")
        }

        try await record("quota HTTP failures preserve status without treating the body as a login error") {
            for code in [403, 429, 503] {
                do {
                    _ = try await runtime.usage(for: fixture("dana", revision: "http" + String(code)))
                    throw CheckFailure(label: "accepted failed response")
                } catch let error as PrismError {
                    try check(error == .usageResponse("Чтение лимитов", code) && error.retryUsage == (code == 503),
                              "incorrect HTTP classification")
                }
            }
        }

        try await record("renew only inactive local browser login, preserve live Codex") {
            let folder = root.appendingPathComponent("local-browser")
            let path = folder.appendingPathComponent("auth.json")
            let secrets = MemorySecrets()
            let local = AccountStore(home: folder, root: root.appendingPathComponent("local-vault"), secrets: secrets)
            let login = try fixture("dana", revision: "local")
            let id = login.identity.id
            try await local.saveBrowserLogin(login)
            try PrivateFile.write(login.data, to: path, replacing: nil)
            do {
                _ = try await local.usage(id, runtime: runtime)
                throw CheckFailure(label: "renewed active login")
            } catch PrismError.usageReauthentication {}
            try PrivateFile.write(alex.data, to: path, replacing: login.data)
            _ = try await local.usage(id, runtime: runtime)
            try check(try secrets.load(id) == fixture("dana", revision: "renewed").data, "inactive renewal lost")
            try check(try PrivateFile.read(path) == alex.data, "touched active session")
        }

        try await record("quota login stays local, rotates independently and survives repeat reads") {
            let folder = root.appendingPathComponent("limits")
            let path = folder.appendingPathComponent("auth.json")
            let secrets = MemorySecrets()
            let isolated = AccountStore(home: folder, root: root.appendingPathComponent("quota-store"), secrets: secrets)
            let expired = try fixture("dana", revision: "expired")
            let local = try fixture("dana", revision: "local")
            let renewed = try fixture("dana", revision: "renewed")
            let id = expired.identity.id
            try PrivateFile.write(alex.data, to: path, replacing: nil)
            _ = try await isolated.save(expired)
            do {
                _ = try await isolated.usage(id, runtime: runtime)
                throw CheckFailure(label: "renewed main credential")
            } catch PrismError.usageReauthentication {}
            for invalid in [expired, alex] {
                do {
                    try await isolated.connectLimits(invalid, id: id)
                    throw CheckFailure(label: "accepted wrong or shared credential")
                } catch PrismError.verification {}
            }
            try await isolated.connectLimits(local, id: id)
            for _ in 0..<2 {
                let usage = try await isolated.usage(id, runtime: runtime)
                try check(usage.fiveHours?.remainingPercent == 67.5, "quota read failed")
            }
            try check(try secrets.load("limits-" + id) == renewed.data, "lost renewed local credential")
            try check(try PrivateFile.read(path) == alex.data && secrets.load(id) == expired.data, "login was modified")
            let file = root.appendingPathComponent("quota.prism")
            try await isolated.exportProfiles(ids: [id], to: file, password: phrase)
            let imported = AccountStore(home: root.appendingPathComponent("foreign"),
                                        root: root.appendingPathComponent("foreign-store"), secrets: MemorySecrets())
            _ = try await imported.importProfiles(from: file, password: phrase)
            let copy = try await imported.credentialForUsage(id)
            let originalObject = try JSONSerialization.jsonObject(with: expired.data) as? NSDictionary
            let copiedObject = try JSONSerialization.jsonObject(with: copy.data) as? NSDictionary
            try check(originalObject != nil && copiedObject == originalObject, "local quota credential leaked into export")
            try await isolated.remove(id)
            try check(try secrets.load("limits-" + id) == nil, "orphan quota login")
            try PrivateFile.write(expired.data, to: path, replacing: alex.data)
            _ = try await isolated.save(dana)
            let recovered = try await isolated.usage(id, runtime: runtime)
            try check(recovered.fiveHours?.remainingPercent == 67.5, "new browser login was ignored")
            try check(try PrivateFile.read(path) == expired.data, "recovery replaced active login")
        }

        try await record("stale quota display never crosses its reset") {
            let now = Date()
            let sample = UsageLimits(fiveHours: UsageWindow(remainingPercent: 12, resetsAt: now),
                                     week: UsageWindow(remainingPercent: 65, resetsAt: now.addingTimeInterval(60)))
            let bytes = try JSONEncoder().encode(["account": sample])
            let restored = try JSONDecoder().decode([String: UsageLimits].self, from: bytes)
            try check(restored["other"] == nil && restored["account"]?.validWindows(at: now)?.fiveHours == nil &&
                      restored["account"]?.validWindows(at: now)?.week?.remainingPercent == 65 &&
                      restored["account"]?.validWindows(at: now.addingTimeInterval(60)) == nil, "stale reset shown")
        }

        if CommandLine.arguments.contains("--live-runtime") {
            try await record("installed Codex responds over stdio in a new isolated home") {
                let isolated = root.appendingPathComponent("live-runtime")
                try FileManager.default.createDirectory(at: isolated, withIntermediateDirectories: false,
                                                        attributes: [.posixPermissions: 0o700])
                try await CodexRuntime.locate().checkStorage(home: isolated)
            }
        }
        if CommandLine.arguments.contains("--keychain") {
            try await record("Keychain save, update and deletion of a synthetic test item") {
                let keychain = Keychain(service: "local.prism.tests.\(UUID().uuidString)")
                let key = "fixture"
                defer { try? keychain.remove(key) }
                try keychain.save(Data([1, 2]), id: key)
                let first = try keychain.load(key)
                try keychain.save(Data([3]), id: key)
                let second = try keychain.load(key)
                try keychain.remove(key)
                let removed = try keychain.load(key)
                try check(first == Data([1, 2]) && second == Data([3]) && removed == nil, "Keychain round trip")
            }
        }
    }

    static func mockServer() throws {
        let home = URL(fileURLWithPath: ProcessInfo.processInfo.environment["CODEX_HOME"]!)
        var experimental = false, accessToken: String?
        func send(_ object: [String: Any]) throws {
            let data = try JSONSerialization.data(withJSONObject: object)
            FileHandle.standardOutput.write(data + Data([10]))
        }
        while let line = readLine() {
            guard let request = try JSONSerialization.jsonObject(with: Data(line.utf8)) as? [String: Any],
                  let id = request["id"] as? Int, let method = request["method"] as? String else { continue }
            switch method {
            case "initialize":
                let params = request["params"] as? [String: Any]
                let capabilities = params?["capabilities"] as? [String: Any]
                experimental = capabilities?["experimentalApi"] as? Bool == true
                try send(["id": id, "result": ["userAgent": "fixture"]])
            case "project/list":
                try send(["id": id, "result": ["data": [[String: Any]]()]])
            case "thread/list":
                let params = request["params"] as? [String: Any]
                let include = params?["currentAccountOnly"] as? Bool == false && params?["archived"] as? Bool == false
                let rows = include ? [["id": "other", "name": "Other local chat"]] : []
                try send(["id": id, "result": ["data": rows]])
            case "config/read":
                let mode = FileManager.default.fileExists(atPath: home.appendingPathComponent("use-keyring").path) ? "keyring" : "file"
                try send(["id": id, "result": ["config": ["cli_auth_credentials_store": mode]]])
            case "account/read":
                let auth = home.appendingPathComponent("auth.json")
                let params = request["params"] as? [String: Any]
                if let data = try PrivateFile.read(auth), data == (try fixture("dana", revision: "local").data) {
                    if params?["refreshToken"] as? Bool != true {
                        try send(["id": id, "error": ["message": "401 Unauthorized"]])
                        continue
                    }
                    guard CommandLine.arguments.contains("cli_auth_credentials_store=\"file\"") else {
                        throw CheckFailure(label: "unsafe local renewal")
                    }
                    try PrivateFile.write(fixture("dana", revision: "renewed").data, to: auth, replacing: data)
                }
                if let data = try PrivateFile.read(auth), data == (try fixture("dana", revision: "renewed").data) {
                    if params?["refreshToken"] as? Bool != true {
                        try send(["id": id, "error": ["message": "workspace routing discovery failed"]])
                        continue
                    }
                    accessToken = "fixture-renewed"
                }
                try send(["id": id, "result": ["account": ["type": "chatgpt", "email": "DANA@example.com"]]])
            case "account/login/start":
                let params = request["params"] as? [String: Any]
                let auth = home.appendingPathComponent("auth.json")
                if params?["type"] as? String == "chatgptAuthTokens" {
                    let exists = try PrivateFile.read(auth) != nil
                    guard experimental, !exists, params?["refreshToken"] == nil, params?["chatgptAccountId"] as? String == "test-team",
                          CommandLine.arguments.contains("cli_auth_credentials_store=\"ephemeral\""),
                          let token = params?["accessToken"] as? String else { throw CheckFailure(label: "unsafe quota request") }
                    accessToken = token
                    try send(["id": id, "result": ["type": "chatgptAuthTokens"]])
                } else {
                    try send(["id": id, "result": ["type": "chatgpt", "authUrl": "https://auth.openai.com/fixture"]])
                    try PrivateFile.write(fixture("dana").data, to: auth, replacing: nil)
                    try send(["method": "account/login/completed", "params": ["success": true]])
                }
            case "account/rateLimits/read":
                if accessToken == nil, let data = try PrivateFile.read(home.appendingPathComponent("auth.json")) {
                    if data == (try fixture("dana", revision: "local").data) {
                        try send(["id": id, "error": ["message": "GET /usage failed: 401 Unauthorized"]])
                        continue
                    }
                    if data == (try fixture("dana", revision: "renewed").data) { accessToken = "fixture-renewed" }
                }
                guard let token = accessToken else { throw CheckFailure(label: "missing access token") }
                if token.hasPrefix("fixture-http") {
                    let message = "GET /usage failed: " + token.suffix(3) + " Failure; body=401 unauthorized private"
                    try send(["id": id, "error": ["message": message]])
                    continue
                }
                if token == "fixture-expired" || token == "fixture-local" {
                    try send(["id": id, "method": "account/chatgptAuthTokens/refresh", "params": ["reason": "unauthorized"]])
                } else if token == "fixture-free" {
                    try send(["id": id, "result": ["rateLimits": ["planType": "free"]]])
                } else if token == "fixture-upgrade" || token == "fixture-unknown" {
                    let result: [String: Any] = [
                        "rateLimits": ["limitId": "codex_other", "planType": "free"],
                        "rateLimitsByLimitId": ["codex": ["planType": token == "fixture-upgrade" ? "pro" : "unknown"]]
                    ]
                    try send(["id": id, "result": result])
                } else if token == "fixture-partial" {
                    let limits: [String: Any] = ["primary": ["windowDurationMins": 300, "usedPercent": 56],
                                                  "secondary": ["windowDurationMins": 15, "usedPercent": 0]]
                    try send(["id": id, "result": ["rateLimits": limits]])
                } else {
                    let limits: [String: Any] = ["primary": ["windowDurationMins": 10_080, "usedPercent": 100, "resetsAt": 1_794_000_000],
                                                  "secondary": ["windowDurationMins": 300, "usedPercent": 32.5]]
                    let result: [String: Any] = ["rateLimits": ["limitId": "codex_other"], "rateLimitsByLimitId": ["codex": limits]]
                    try send(["id": id, "result": result])
                }
            default:
                try send(["id": id, "error": ["code": -32601]])
            }
        }
    }
}
