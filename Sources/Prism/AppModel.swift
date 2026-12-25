import AppKit
import Foundation
import PrismCore
import SwiftUI

enum Theme: String, CaseIterable, Identifiable {
    case system, light, dark
    var id: String { rawValue }
    var title: String {
        switch self {
        case .system: return "Системная"
        case .light: return "Светлая"
        case .dark: return "Тёмная"
        }
    }
    var icon: String {
        switch self {
        case .system: return "circle.lefthalf.filled"
        case .light: return "sun.max"
        case .dark: return "moon.stars"
        }
    }
    var scheme: ColorScheme? {
        switch self {
        case .system: return nil
        case .light: return .light
        case .dark: return .dark
        }
    }
}

struct Confirmation: Identifiable {
    enum Operation { case activate, remove }
    let operation: Operation
    let profile: Profile
    var id: String { profile.id }
}

struct Notice: Identifiable {
    let id = UUID()
    let text: String
    let error: Bool
}

struct LimitDisplay {
    let limits: UsageLimits?
    let plan: String?
    let error: String?
    let needsLogin: Bool

    init(limits: UsageLimits?, previousPlan: String? = nil, error: String? = nil, needsLogin: Bool = false) {
        self.needsLogin = needsLogin
        self.limits = limits
        self.plan = limits?.plan ?? previousPlan
        self.error = error
    }
}

@MainActor
final class AppModel: ObservableObject {
    @Published var profiles: [Profile] = []
    @Published var active: AccountIdentity?
    @Published var unsupported = false
    @Published var operation: String?
    @Published var canCancel = false
    @Published var confirmation: Confirmation?
    @Published var notice: Notice?
    @Published var usage: [String: LimitDisplay] = [:]
    @Published var loadingUsage: Set<String> = []
    @Published var theme: Theme {
        didSet { if !preview { UserDefaults.standard.set(theme.rawValue, forKey: "appearance") } }
    }

    let preview: Bool
    let store: AccountStore?
    let home: URL
    private var task: Task<Void, Never>?
    private var toastTask: Task<Void, Never>?
    private var usageTask: Task<Void, Never>?
    private var lastUsageAttempt = Date.distantPast
    private let limitCache = "lastKnownLimitsV1"

    init(preview: Bool) {
        self.preview = preview
        theme = preview ? .light : Theme(rawValue: UserDefaults.standard.string(forKey: "appearance") ?? "") ?? .system
        let fs = FileManager.default
        let path = ProcessInfo.processInfo.environment["CODEX_HOME"]
        home = (path.flatMap { $0.hasPrefix("/") ? URL(fileURLWithPath: $0, isDirectory: true) : nil }
            ?? fs.homeDirectoryForCurrentUser.appendingPathComponent(".codex", isDirectory: true))
            .standardizedFileURL.resolvingSymlinksInPath()
        if preview {
            store = nil
            let primary = AccountIdentity(workspace: "demo-personal", principal: "demo-1", email: "alex@example.com", name: "Алекс Морозов", plan: "pro")
            let studio = AccountIdentity(workspace: "demo-studio", principal: "demo-2", email: "studio@example.com", name: "Рабочий аккаунт", plan: "team")
            let lab = AccountIdentity(workspace: "demo-lab", principal: "demo-3", email: "labs@example.com", name: "Лаборатория", plan: "plus")
            active = primary
            profiles = [primary, studio, lab].map { Profile(identity: $0) }
            for (index, profile) in profiles.enumerated() {
                usage[profile.id] = LimitDisplay(limits: UsageLimits(
                    fiveHours: UsageWindow(remainingPercent: [78, 33, 91][index], resetsAt: .now.addingTimeInterval([9500, 4200, 16400][index])),
                    week: UsageWindow(remainingPercent: [62, 84, 47][index], resetsAt: .now.addingTimeInterval([345600, 98500, 467400][index])),
                    plan: ["pro", "team", "free"][index]))
            }
        } else {
            let appData = fs.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0]
                .appendingPathComponent("Prism", isDirectory: true)
            store = AccountStore(home: home, root: appData)
            if let data = UserDefaults.standard.data(forKey: limitCache),
               let cached = try? JSONDecoder().decode([String: UsageLimits].self, from: data) {
                usage = cached.compactMapValues { limits in
                    guard let valid = limits.validWindows(at: .now) else { return nil }
                    return LimitDisplay(limits: valid, error: "Последние полученные данные.")
                }
            }
        }
    }

    func refresh(forceLimits: Bool = false) async {
        guard let store = store, operation == nil else { return }
        do {
            let old = active?.id
            try await read(store)
            if old != active?.id, let pending = usageTask {
                pending.cancel()
                await pending.value
            }
            refreshUsage(force: forceLimits || old != active?.id)
        }
        catch { show(message(error), error: true) }
    }

    @Published var syncStatus = SyncSettings.read()?.last ?? ""
    private var nextSync = Date.now.addingTimeInterval(12)

    func disconnectSync() {
        UserDefaults.standard.removeObject(forKey: SyncSettings.key)
        syncStatus = ""
        do { try SyncSettings.passwords.remove("history"); show("Синхронизация отключена. Файлы остались в облачной папке.") }
        catch { show("Синхронизация отключена. Пароль не удалось удалить из Связки ключей.", error: true) }
    }

    func automaticSync() {
        guard !preview, operation == nil, confirmation == nil, Date.now >= nextSync,
              let settings = SyncSettings.read(), settings.automatic else { return }
        runSync(settings, password: nil, automatic: true)
    }

    func saveSchedule(_ settings: SyncSettings) {
        do {
            UserDefaults.standard.set(try JSONEncoder().encode(settings), forKey: SyncSettings.key)
            nextSync = Date.now.addingTimeInterval(settings.interval)
            show(settings.automatic ? "Интервал синхронизации — \(settings.minutes) мин." : "Включена ручная синхронизация.")
        } catch { show(message(error), error: true) }
    }

    func runSync(_ settings: SyncSettings, password: String?, automatic: Bool = false) {
        guard !preview, operation == nil else { return }
        nextSync = Date.now.addingTimeInterval(settings.interval)
        operation = "Синхронизация чатов…"
        let pending = usageTask
        pending?.cancel()
        task = Task {
            await pending?.value
            defer { operation = nil; task = nil }
            do {
                let key: String
                if let provided = password { key = provided }
                else {
                    guard let saved = try SyncSettings.passwords.load("history"),
                          let value = String(data: saved, encoding: .utf8) else { throw PrismError.invalidArchive }
                    key = value
                }
                let destination = URL(fileURLWithPath: settings.workspace, isDirectory: true)
                if settings.workspace == SyncSettings().workspace {
                    try FileManager.default.createDirectory(at: destination, withIntermediateDirectories: true)
                }
                guard try destination.resourceValues(forKeys: [.isDirectoryKey]).isDirectory == true else { throw PrismError.fileIO }
                let runtime = try CodexRuntime.locate()
                let result = try await runtime.syncChats(home: home, folder: URL(fileURLWithPath: settings.folder, isDirectory: true),
                    workspace: destination, password: key, canImport: { [home] in
                        await Desktop(home: home).idleForSync()
                    })
                if password != nil { try SyncSettings.passwords.save(Data(key.utf8), id: "history") }
                var updated = settings
                updated.last = Date.now.formatted(date: .abbreviated, time: .shortened) + " · " + result.summary
                UserDefaults.standard.set(try JSONEncoder().encode(updated), forKey: SyncSettings.key)
                syncStatus = updated.last
                if !automatic || result.added + result.extended + result.conflicts > 0 { show(result.summary) }
            } catch {
                syncStatus = "Сбой синхронизации. " + message(error)
                show(syncStatus, error: true)
            }
        }
    }

    func transfer(_ request: TransferRequest, password: String, scope: HistoryScope) {
        guard let store = store else { return }
        if request.history {
            perform(request.exporting ? "Читаю историю Codex…" : "Проверяю историю…", cancellable: request.exporting) {
                let runtime = try CodexRuntime.locate()
                let progress: @Sendable (Int, Int) async -> Void = { [weak self] number, total in
                    await self?.historyProgress(number, total)
                }
                if request.exporting {
                    let result = try await runtime.exportHistory(home: self.home, to: request.url, password: password, scope: scope,
                                                                 progress: progress)
                    self.show("Чатов — \(result.chats), проектов — \(result.projects), без текста — \(result.empty).")
                } else {
                    let result = try await runtime.importHistory(home: self.home, from: request.url, password: password,
                        choose: { name, path in await TransferRequest.folder(name, path) }, progress: progress)
                    self.show("Добавлено чатов — \(result.added), проектов — \(result.projects). Пропущено — \(result.skipped). Перезапусти Codex.")
                }
            }
            return
        }
        perform(request.exporting ? "Шифрую аккаунты…" : "Проверяю файл Prism…") {
            if request.exporting {
                let ids = request.profiles.map(\.id)
                try await store.exportProfiles(ids: ids, to: request.url, password: password)
                self.show("Файл зашифрован. Сохранено аккаунтов — \(ids.count).")
            } else {
                let result = try await store.importProfiles(from: request.url, password: password)
                try await self.read(store)
                self.show("Добавлено — \(result.added). Уже в Prism — \(result.skipped).")
            }
        }
    }

    private func historyProgress(_ number: Int, _ total: Int) {
        operation = "Перенос истории · чат \(number) из \(total)"
    }

    func saveActive() {
        perform("Сохраняю аккаунт…") {
            guard let store = self.store else {
                self.show("Демонстрационный аккаунт уже сохранён.")
                return
            }
            _ = try await store.importCurrent()
            try await self.read(store)
            self.show("Текущий вход сохранён в Связке ключей.")
        }
    }

    func addAccount(forLimits profile: Profile? = nil, renew: Profile? = nil) {
        guard operation == nil, let browser = LoginBrowser.choose(for: (profile ?? renew)?.id) else { return }
        let prompt = profile.map { "Вход для лимитов · \($0.identity.email ?? $0.identity.displayName) · только на этом Mac" }
        perform(prompt ?? "Ожидаю входа в браузере…", cancellable: true) {
            guard let store = self.store else {
                try await Task.sleep(nanoseconds: 450_000_000)
                let example = AccountIdentity(workspace: UUID().uuidString, principal: "demo", email: "guest@example.com", name: "Гостевой аккаунт", plan: "free")
                self.profiles.append(Profile(identity: example))
                self.show("Демонстрационный аккаунт добавлен.")
                return
            }
            let runtime = try CodexRuntime.locate()
            let credential = try await runtime.signIn { url in
                await browser.open(url)
            }
            try Task.checkCancellation()
            if let expected = profile ?? renew, credential.identity.id != expected.id {
                self.show("Выбери тот же аккаунт и рабочее пространство. Вход не изменён.", error: true)
                return
            }
            if let profile {
                try await store.connectLimits(credential, id: profile.id)
                browser.save(for: profile.id)
                self.show("Лимиты подключены на этом Mac. Вход в Codex сохранён.")
                return
            }
            try await store.saveBrowserLogin(credential)
            browser.save(for: credential.identity.id)
            try await self.read(store)
            self.show("Аккаунт добавлен. Его можно выбрать в списке.")
        }
    }

    func cancel() { if canCancel { task?.cancel() } }

    func confirm(_ action: Confirmation) {
        switch action.operation {
        case .remove:
            perform("Удаляю сохранённую сессию…") {
                if let store = self.store {
                    try await store.remove(action.profile.id)
                    LoginBrowser.forget(action.profile.id)
                    try await self.read(store)
                } else {
                    self.profiles.removeAll { $0.id == action.profile.id }
                }
                self.show("Сохранённая сессия удалена.")
            }
        case .activate:
            perform("Проверяю режим хранения Codex…") {
                guard let store = self.store else {
                    try await Task.sleep(nanoseconds: 520_000_000)
                    self.active = action.profile.identity
                    self.show("Аккаунт переключён в режиме демонстрации.")
                    return
                }
                let runtime = try CodexRuntime.locate()
                let home = self.home
                try await store.validateTarget(action.profile.id)
                try await runtime.checkStorage(home: home)
                let desktop = Desktop(home: home)
                let wasRunning = desktop.isRunning
                self.operation = "Ожидаю завершения Codex…"
                try await desktop.close()
                do {
                    try await desktop.waitForCLI()
                    self.operation = "Проверяю выбранный аккаунт…"
                    _ = try await store.activate(action.profile.id) { identity in
                        try await runtime.verify(identity, home: home)
                    }
                } catch {
                    if wasRunning { try? await desktop.open() }
                    throw error
                }
                try await self.read(store)
                do {
                    try await desktop.open()
                    self.show("Аккаунт переключён. Codex открыт.")
                } catch {
                    self.show("Аккаунт переключён. Открой Codex вручную.")
                }
            }
        }
    }

    private func read(_ store: AccountStore) async throws {
        let snapshot = try await store.snapshot(rememberKnown: true)
        profiles = snapshot.profiles
        active = snapshot.active
        unsupported = snapshot.activeUnsupported
    }

    private func perform(_ text: String, cancellable: Bool = false, body: @escaping () async throws -> Void) {
        guard operation == nil else { return }
        operation = text
        canCancel = cancellable
        let pending = usageTask
        pending?.cancel()
        task = Task {
            await pending?.value
            var finished = false
            do {
                try Task.checkCancellation()
                try await body()
                finished = true
            }
            catch is CancellationError { show("Операция отменена.") }
            catch { show(message(error), error: true) }
            operation = nil
            canCancel = false
            task = nil
            refreshUsage(force: finished)
        }
    }

    func monitorUsage() async {
        guard !preview else { return }
        while !Task.isCancelled {
            do { try await Task.sleep(for: .seconds(300)) }
            catch { return }
            await refresh()
        }
    }

    private func refreshUsage(force: Bool) {
        guard let store = store, operation == nil, usageTask == nil,
              force || Date.now.timeIntervalSince(lastUsageAttempt) >= 90 else { return }
        let activeIDs = active.map { [$0.id] } ?? []
        let ids = activeIDs + profiles.map(\.id).filter { !activeIDs.contains($0) }
        let currentIDs = Set(ids)
        usage = usage.filter { currentIDs.contains($0.key) }
        guard !ids.isEmpty else {
            UserDefaults.standard.removeObject(forKey: limitCache)
            return
        }
        lastUsageAttempt = .now
        loadingUsage = currentIDs
        usageTask = Task {
            defer {
                loadingUsage = []
                usageTask = nil
                let samples = usage.compactMapValues { $0.limits?.validWindows(at: .now) }
                if let data = try? JSONEncoder().encode(samples) {
                    UserDefaults.standard.set(data, forKey: limitCache)
                }
            }
            guard let runtime = try? CodexRuntime.locate() else {
                for id in ids { usageFailed(id, .runtimeMissing) }
                return
            }
            await withTaskGroup(of: (String, Result<UsageLimits, PrismError>).self) { group in
                var remaining = ids.makeIterator()
                func enqueue() {
                    guard !Task.isCancelled, let id = remaining.next() else { return }
                    group.addTask {
                        do {
                            do {
                                return (id, .success(try await store.usage(id, runtime: runtime)))
                            } catch let error as PrismError where error.retryUsage {
                                try await Task.sleep(nanoseconds: 750_000_000)
                                return (id, .success(try await store.usage(id, runtime: runtime)))
                            }
                        } catch {
                            return (id, .failure(error as? PrismError ?? .runtimeFailed))
                        }
                    }
                }
                for _ in 0..<min(ids.count, 3) { enqueue() }
                for await (id, result) in group {
                    guard !Task.isCancelled else { group.cancelAll(); break }
                    await MainActor.run { finishUsage(id, result) }
                    enqueue()
                }
            }
        }
    }

    private func finishUsage(_ id: String, _ result: Result<UsageLimits, PrismError>) {
        switch result {
        case .success(let limits):
            let last = usage[id]
            let samePlan = limits.plan == nil || limits.plan == last?.plan
            let previous = samePlan ? last?.limits?.validWindows(at: .now) : nil
            let display = UsageLimits(fiveHours: limits.fiveHours ?? previous?.fiveHours,
                                      week: limits.week ?? previous?.week, plan: limits.plan)
            let hint = display == limits ? nil : "Codex вернул неполные данные. Часть лимитов из кэша."
            usage[id] = LimitDisplay(limits: display, previousPlan: last?.plan, error: hint)
        case .failure(let error): usageFailed(id, error)
        }
        loadingUsage.remove(id)
    }

    private func usageFailed(_ id: String, _ error: PrismError) {
        let last = usage[id]
        let login = error == .usageReauthentication
        let saved = profiles.contains { $0.id == id }
        let hint = login && !saved ? "Сохрани вход, чтобы подключить лимиты на этом Mac." : error.localizedDescription
        usage[id] = LimitDisplay(limits: last?.limits?.validWindows(at: .now), previousPlan: last?.plan,
                                 error: hint, needsLogin: login && saved)
    }

    private func message(_ error: Error) -> String {
        (error as? PrismError)?.errorDescription ?? "Не удалось завершить операцию с локальным хранилищем."
    }

    private func show(_ text: String, error: Bool = false) {
        toastTask?.cancel()
        let shown = Notice(text: text, error: error)
        notice = shown
        toastTask = Task {
            do { try await Task.sleep(nanoseconds: error ? 11_000_000_000 : 4_800_000_000) }
            catch { return }
            if notice?.id == shown.id { notice = nil }
        }
    }
}

@MainActor
private struct Desktop {
    let home: URL
    private let bundleID = "com.openai.codex"
    private var instances: [NSRunningApplication] {
        NSRunningApplication.runningApplications(withBundleIdentifier: bundleID).filter { !$0.isTerminated }
    }
    var isRunning: Bool { !instances.isEmpty }

    func idleForSync() -> Bool {
        !isRunning && (try? Self.cliRunning()) == false
    }

    func close() async throws {
        for app in instances where !app.terminate() && !app.isTerminated { throw PrismError.desktopBusy }
        let deadline = ProcessInfo.processInfo.systemUptime + 25
        while isRunning {
            guard ProcessInfo.processInfo.systemUptime < deadline else { throw PrismError.desktopBusy }
            try await Task.sleep(nanoseconds: 140_000_000)
        }
    }

    func waitForCLI() async throws {
        for _ in 0..<12 {
            guard !isRunning else { throw PrismError.desktopBusy }
            if try !Self.cliRunning() { return }
            try await Task.sleep(nanoseconds: 200_000_000)
        }
        throw PrismError.desktopBusy
    }

    func open() async throws {
        let workspace = NSWorkspace.shared
        let paths = ["/Applications/Codex.app", "/Applications/ChatGPT.app"]
        guard let url = workspace.urlForApplication(withBundleIdentifier: bundleID)
                ?? paths.map({ URL(fileURLWithPath: $0) }).first(where: { Bundle(url: $0)?.bundleIdentifier == bundleID })
        else { throw PrismError.desktopMissing }
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.environment = ["CODEX_HOME": home.path]
        _ = try await workspace.openApplication(at: url, configuration: configuration)
    }

    nonisolated private static func cliRunning() throws -> Bool {
        let proc = Process(), output = Pipe()
        proc.executableURL = URL(fileURLWithPath: "/bin/ps")
        proc.arguments = ["-axo", "comm="]
        proc.standardOutput = output
        proc.standardError = FileHandle.nullDevice
        do { try proc.run() }
        catch { throw PrismError.desktopBusy }
        let data = output.fileHandleForReading.readDataToEndOfFile()
        proc.waitUntilExit()
        guard proc.terminationStatus == 0, let text = String(data: data, encoding: .utf8)
        else { throw PrismError.desktopBusy }
        return text.split(whereSeparator: \.isNewline).contains { line in
            let executable = (line.trimmingCharacters(in: .whitespaces) as NSString).lastPathComponent.lowercased()
            return executable == "codex" || executable == "codex-cli" || executable == "codexcli"
        }
    }
}
