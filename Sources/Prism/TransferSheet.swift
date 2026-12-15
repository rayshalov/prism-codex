import AppKit
import PrismCore
import SwiftUI
import UniformTypeIdentifiers

struct TransferRequest: Identifiable {
    let id = UUID()
    let url: URL
    let exporting: Bool
    let profiles: [Profile]

    @MainActor static func choose(exporting: Bool, profiles: [Profile]) -> Self? {
        let panel: NSSavePanel = exporting ? NSSavePanel() : NSOpenPanel()
        panel.allowedContentTypes = [UTType(filenameExtension: "prism") ?? .data]
        panel.title = exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов"
        panel.prompt = exporting ? "Продолжить" : "Открыть"
        if exporting { panel.nameFieldStringValue = "Prism-accounts.prism" }
        guard panel.runModal() == .OK, let url = panel.url else { return nil }
        return Self(url: url, exporting: exporting, profiles: profiles)
    }
}

struct TransferSheet: View {
    @ObservedObject var model: AppModel
    let request: TransferRequest
    @Environment(\.dismiss) private var dismiss
    @Environment(\.colorScheme) private var scheme
    @State private var password = ""
    @State private var repeatPassword = ""
    @FocusState private var focused: Bool
    private var exporting: Bool { request.exporting }
    private var valid: Bool {
        let phrase = password.precomposedStringWithCanonicalMapping
        return !phrase.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
            (12...1024).contains(phrase.unicodeScalars.count) && phrase.utf8.count <= 1024 &&
            (!exporting || password == repeatPassword)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            Label(exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов", systemImage: "lock.shield")
                .font(.system(size: 20, weight: .semibold))
            Text(request.url.lastPathComponent).lineLimit(1).truncationMode(.middle).font(.system(size: 12, design: .monospaced))
            Text(exporting
                 ? "Сохранённых аккаунтов в файле — \(request.profiles.count). Файл и пароль дают доступ к ним. Храни их отдельно."
                 : "Открывай только свой файл Prism. Существующие аккаунты и текущий вход останутся без изменений.")
                .font(.system(size: 13)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            VStack(alignment: .leading, spacing: 9) {
                SecureField(exporting ? "Новый пароль, минимум 12 символов" : "Пароль файла", text: $password)
                    .focused($focused)
                if exporting {
                    SecureField("Повтори пароль", text: $repeatPassword)
                    Text(!repeatPassword.isEmpty && password != repeatPassword ? "Пароли не совпадают" :
                            "Восстановить пароль от файла нельзя.")
                        .font(.caption).foregroundStyle(.secondary)
                }
            }.textFieldStyle(.roundedBorder).controlSize(.large)
            HStack(spacing: 10) {
                Spacer()
                Button("Отмена") { dismiss() }.keyboardShortcut(.cancelAction)
                Button(exporting ? "Зашифровать и сохранить" : "Импортировать") {
                    model.transfer(request, password: password)
                    dismiss()
                }.keyboardShortcut(.defaultAction).disabled(!valid)
            }
        }
        .padding(24).frame(width: 440).background(Palette.background(scheme))
        .onAppear { focused = true }
        .onDisappear { password = ""; repeatPassword = "" }
    }
}
