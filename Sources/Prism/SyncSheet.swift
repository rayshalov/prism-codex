import AppKit
import PrismCore
import SwiftUI

struct SyncSettings: Codable {
    var provider = "iCloud Drive"
    var folder = ""
    var workspace = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Prism Chats").path
    var automatic = false
    var last = ""

    static let key = "chatSyncV1"
    static let passwords = Keychain(service: "local.prism.codex.sync")
    static func read() -> Self? {
        UserDefaults.standard.data(forKey: key).flatMap { try? JSONDecoder().decode(Self.self, from: $0) }
    }
}

struct SyncSheet: View {
    @ObservedObject var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @State private var draft = SyncSettings.read() ?? SyncSettings()
    @State private var password = ""
    @State private var repeatPassword = ""
    private let saved = SyncSettings.read()
    private var reuse: Bool { saved?.folder == draft.folder && password.isEmpty }
    private var valid: Bool {
        let phrase = password.precomposedStringWithCanonicalMapping
        return !draft.folder.isEmpty && (reuse || (phrase.unicodeScalars.count >= 12 && phrase.utf8.count <= 1024 &&
            !phrase.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty && password == repeatPassword))
    }

    private func pick(_ cloud: Bool) {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.prompt = "Выбрать"
        panel.message = cloud ? "Выбери общую папку в \(draft.provider) на обоих устройствах." : "Рабочая папка для новых чатов на этом Mac"
        let path = cloud ? draft.folder : draft.workspace
        let home = FileManager.default.homeDirectoryForCurrentUser
        let suggested = draft.provider == "iCloud Drive" ? "Library/Mobile Documents/com~apple~CloudDocs" : "Library/CloudStorage"
        panel.directoryURL = path.isEmpty ? home.appendingPathComponent(suggested) : URL(fileURLWithPath: path)
        guard panel.runModal() == .OK, let url = panel.url else { return }
        if cloud { draft.folder = url.path } else { draft.workspace = url.path }
    }

    private func folder(_ title: String, _ path: String, cloud: Bool) -> some View {
        HStack {
            VStack(alignment: .leading, spacing: 3) {
                Text(title).fontWeight(.medium)
                Text(path.isEmpty ? "Папка не выбрана" : path).lineLimit(1).truncationMode(.middle)
                    .foregroundStyle(.secondary).font(.caption).help(path)
            }
            Spacer()
            Button("Выбрать…") { pick(cloud) }
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Label("Синхронизация чатов", systemImage: "icloud").font(.system(size: 20, weight: .semibold))
            Picker("Облако", selection: $draft.provider) {
                ForEach(["iCloud Drive", "Google Диск", "Другая папка"], id: \.self) { Text($0) }
            }.pickerStyle(.segmented).labelsHidden()
                .onChange(of: draft.provider) { _ in draft.folder = "" }
            folder("Общая папка на обоих устройствах", draft.folder, cloud: true)
            folder("Рабочая папка новых чатов", draft.workspace, cloud: false)
            Divider()
            Text("Prism зашифрует текст чатов всех локальных аккаунтов, включая архив. Расходящиеся версии сохранятся отдельно. Для приёма закрой Codex.")
                .fixedSize(horizontal: false, vertical: true)
            VStack(spacing: 7) {
                SecureField(saved?.folder == draft.folder ? "Пароль сохранён в Связке ключей" : "Общий пароль от 12 символов", text: $password)
                if !reuse { SecureField("Повтори пароль", text: $repeatPassword) }
            }.textFieldStyle(.roundedBorder).controlSize(.large)
            Toggle("Автоматически каждые 5 минут, пока открыт Prism", isOn: $draft.automatic)
            Text(model.syncStatus.isEmpty ? "На обоих устройствах укажи один пароль. Он сохранится в Связке ключей Mac." : model.syncStatus)
                .font(.caption).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack {
                if saved != nil {
                    Button("Отключить") { model.disconnectSync(); dismiss() }
                        .help("Остановить синхронизацию и забыть пароль на этом Mac. Файлы останутся в папке.")
                }
                Spacer()
                Button("Отмена") { dismiss() }.keyboardShortcut(.cancelAction)
                Button("Синхронизировать") {
                    model.runSync(draft, password: reuse ? nil : password)
                    dismiss()
                }.disabled(!valid).keyboardShortcut(.defaultAction)
            }
        }.frame(width: 452).padding(24)
    }
}
