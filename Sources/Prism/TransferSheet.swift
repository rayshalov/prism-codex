import AppKit
import PrismCore
import SwiftUI
import UniformTypeIdentifiers

struct TransferRequest: Identifiable {
    let id = UUID()
    let url: URL
    let exporting: Bool
    let profiles: [Profile]
    let history: Bool

    var title: String {
        if history { return exporting ? "Экспорт чатов и проектов" : "Импорт чатов и проектов" }
        return exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов"
    }
    var explanation: String {
        if history {
            return exporting
                ? "Текст локальных чатов, включая архив, проекты и пути к папкам. Файлы, вложения и вывод инструментов не копируются."
                : "Открывай только свою историю. Выбери папки проектов на этом Mac. Существующие чаты останутся без изменений."
        }
        return exporting
            ? "Сохранённых аккаунтов в файле — \(profiles.count). Файл и пароль дают доступ к ним. Храни их отдельно."
            : "Открывай только свой файл Prism. Существующие аккаунты и текущий вход останутся без изменений."
    }

    @MainActor static func folder(_ name: String, _ path: String) -> URL? {
        let panel = NSOpenPanel()
        panel.canChooseDirectories = true
        panel.canChooseFiles = false
        panel.canCreateDirectories = true
        panel.prompt = "Выбрать папку"
        panel.message = path.isEmpty ? "Выбери рабочую папку для чатов без проекта" :
            "Проект «\(name)» — выбери папку на этом Mac.\nИсходная папка — \(path)"
        return panel.runModal() == .OK ? panel.url : nil
    }

    @MainActor static func choose(exporting: Bool, profiles: [Profile], history: Bool = false) -> Self? {
        let panel: NSSavePanel = exporting ? NSSavePanel() : NSOpenPanel()
        panel.allowedContentTypes = [UTType(filenameExtension: history ? "prismhistory" : "prism") ?? .data]
        panel.title = history ? "Чаты и проекты" : (exporting ? "Экспорт аккаунтов" : "Импорт аккаунтов")
        panel.prompt = exporting ? "Продолжить" : "Открыть"
        if exporting {
            let formatter = DateFormatter()
            formatter.locale = Locale(identifier: "en_US_POSIX")
            formatter.dateFormat = "yyyy-MM-dd-HHmmss"
            panel.nameFieldStringValue = history ? "Codex-\(formatter.string(from: Date())).prismhistory" : "Prism-accounts.prism"
        }
        guard panel.runModal() == .OK, let url = panel.url else { return nil }
        return Self(url: url, exporting: exporting, profiles: profiles, history: history)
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
    @State private var mode: Mode = .all
    @State private var choices: [HistoryChoice]?
    @State private var selected = Set<String>()
    @State private var search = ""
    @State private var loadError = false

    private enum Mode { case all, current, selected }
    private var scope: HistoryScope {
        switch mode {
        case .all: return .all
        case .current: return .current
        case .selected: return .selected(selected)
        }
    }

    private var visible: [HistoryChoice] {
        let term = search.trimmingCharacters(in: .whitespacesAndNewlines)
        return (choices ?? []).filter {
            term.isEmpty || $0.title.localizedCaseInsensitiveContains(term) ||
            ($0.project?.localizedCaseInsensitiveContains(term) ?? false)
        }
    }

    private var historyPicker: some View {
        VStack(alignment: .leading, spacing: 9) {
            Picker("Экспортировать", selection: $mode) {
                Text("Все локальные").tag(Mode.all)
                Text("Текущий аккаунт").tag(Mode.current)
                Text("Выбрать чаты").tag(Mode.selected)
            }.labelsHidden().pickerStyle(.segmented)
            switch mode {
            case .all:
                Text("Все доступные локальные чаты и проекты на этом Mac, включая другие аккаунты и архив.")
                    .fixedSize(horizontal: false, vertical: true)
            case .current:
                Text("Чаты, видимые текущему аккаунту Codex, и связанные проекты.").fixedSize(horizontal: false, vertical: true)
            case .selected:
                HStack {
                    TextField("Поиск по названию или проекту", text: $search)
                        .textFieldStyle(.roundedBorder)
                    Text("Выбрано — \(selected.count)").monospacedDigit()
                }
                Group {
                    if loadError {
                        Text("Не удалось загрузить список. Обнови Codex и повтори.").foregroundStyle(.secondary)
                    } else if choices == nil {
                        ProgressView("Загружаю список…").controlSize(.small)
                    } else if visible.isEmpty {
                        Text("Чаты не найдены").foregroundStyle(.secondary)
                    } else {
                        ScrollView {
                            LazyVStack(alignment: .leading, spacing: 0) {
                                ForEach(visible) { chat in
                                    Toggle(isOn: Binding(get: { selected.contains(chat.id) }, set: { on in
                                        if on { selected.insert(chat.id) } else { selected.remove(chat.id) }
                                    })) {
                                        VStack(alignment: .leading, spacing: 3) {
                                            Text(chat.title).fontWeight(.medium).lineLimit(1)
                                            HStack(spacing: 5) {
                                                Text(chat.project ?? "Без проекта").lineLimit(1)
                                                if chat.archived { Text("· Архив") }
                                                Spacer()
                                                Text(chat.updated, style: .date)
                                            }.font(.caption).foregroundStyle(.secondary)
                                        }.frame(maxWidth: .infinity, alignment: .leading)
                                    }.toggleStyle(.checkbox).padding(.horizontal, 10).padding(.vertical, 7)
                                    Divider()
                                }
                            }
                        }
                    }
                }
                .frame(maxWidth: .infinity).frame(height: 164)
                .background(.primary.opacity(0.045), in: RoundedRectangle(cornerRadius: 7))
                .task {
                    guard choices == nil else { return }
                    loadError = false
                    do {
                        choices = try await CodexRuntime.locate().historyChoices(home: model.home)
                    } catch { if !Task.isCancelled { loadError = true } }
                }
            }
        }.font(.system(size: 12))
    }

    private var exporting: Bool { request.exporting }
    private var valid: Bool {
        let phrase = password.precomposedStringWithCanonicalMapping
        return (mode != .selected || !selected.isEmpty) && !phrase.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
            (12...1024).contains(phrase.unicodeScalars.count) && phrase.utf8.count <= 1024 &&
            (!exporting || password == repeatPassword)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 15) {
            Label(request.title, systemImage: "lock.shield")
                .font(.system(size: 20, weight: .semibold))
            Text(request.url.lastPathComponent).lineLimit(1).truncationMode(.middle).font(.system(size: 12, design: .monospaced))
            if request.history && exporting {
                historyPicker
            } else {
                Text(request.explanation)
                    .font(.system(size: 13)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            }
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
                    model.transfer(request, password: password, scope: scope)
                    dismiss()
                }.keyboardShortcut(.defaultAction).disabled(!valid)
            }
        }
        .padding(24).frame(width: request.history && exporting ? 500 : 440).background(Palette.background(scheme))
        .onAppear { focused = true }
        .onDisappear { password = ""; repeatPassword = "" }
    }
}
