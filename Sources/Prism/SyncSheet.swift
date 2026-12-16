import AppKit
import PrismCore
import SwiftUI

struct SyncSettings: Codable {
    var provider = "iCloud Drive"
    var folder = ""
    var workspace = FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent("Prism Chats").path
    var automatic = false
    var last = ""
    // Missing in 1.10.0. Preserve the existing five-minute schedule on upgrade.
    var intervalMinutes: Int?
    var minutes: Int {
        guard let value = intervalMinutes, (1...1440).contains(value) else { return 5 }
        return value
    }
    var interval: TimeInterval { TimeInterval(minutes * 60) }

    static let key = "chatSyncV1"
    static let passwords = Keychain(service: "local.prism.codex.sync")
    static func read() -> Self? {
        UserDefaults.standard.data(forKey: key).flatMap { try? JSONDecoder().decode(Self.self, from: $0) }
    }
}

struct SyncSheet: View {
    @ObservedObject var model: AppModel
    @Environment(\.dismiss) private var dismiss
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Namespace private var selection
    @State private var draft: SyncSettings
    @State private var period: String
    @State private var password = ""
    @State private var repeatPassword = ""
    @FocusState private var field: Field?
    private enum Field { case password, confirmation, period }
    private let saved: SyncSettings?
    private let providers = ["iCloud Drive", "Google Диск", "Другая папка"]

    init(model: AppModel) {
        self.model = model
        let previous = SyncSettings.read()
        saved = previous
        let settings = previous ?? SyncSettings()
        _draft = State(initialValue: settings)
        _period = State(initialValue: String(settings.minutes))
    }

    private var ink: Color { Palette.accent(scheme) }
    private var reuse: Bool { saved?.folder == draft.folder && password.isEmpty }
    private var validPeriod: Int? {
        guard let value = Int(period), (1...1440).contains(value) else { return nil }
        return value
    }
    private var scheduleOnly: Bool {
        guard let saved = saved, reuse, saved.provider == draft.provider, saved.workspace == draft.workspace else { return false }
        return saved.automatic != draft.automatic || (draft.automatic && saved.minutes != validPeriod)
    }
    private var valid: Bool {
        let phrase = password.precomposedStringWithCanonicalMapping
        return !draft.folder.isEmpty && (!draft.automatic || validPeriod != nil) &&
            (reuse || (phrase.utf8.count <= 1024 && !phrase.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
                password == repeatPassword))
    }
    private var hint: String {
        if draft.automatic && validPeriod == nil { return "Введи интервал от 1 до 1440 минут." }
        if reuse { return "Пароль хранится в Связке ключей этого Mac." }
        if password.precomposedStringWithCanonicalMapping.utf8.count > 1024 { return "Пароль превышает 1024 байта." }
        if !repeatPassword.isEmpty && password != repeatPassword { return "Пароли не совпадают." }
        return "Используй один пароль на обоих устройствах. Он сохранится в Связке ключей."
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

    private var providerBar: some View {
        HStack(spacing: 3) {
            ForEach(providers, id: \.self) { name in
                let selected = draft.provider == name
                Button {
                    if !selected {
                        draft.provider = name
                        draft.folder = ""
                    }
                } label: {
                    Text(name).font(.system(size: 12, weight: .semibold))
                        .foregroundStyle(selected ? Palette.background(scheme) : ink)
                        .frame(maxWidth: .infinity).frame(height: 30)
                        .background {
                            if selected {
                                RoundedRectangle(cornerRadius: 4).fill(ink)
                                    .matchedGeometryEffect(id: "provider", in: selection)
                            }
                        }.contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
        }
        .padding(3).background(GlassSurface(radius: 7, intensity: 0.18))
        .animation(reduceMotion ? nil : .spring(response: 0.32, dampingFraction: 0.84), value: draft.provider)
    }

    private func folder(_ title: String, _ path: String, cloud: Bool) -> some View {
        HStack(spacing: 10) {
            Image(systemName: cloud ? "icloud" : "folder")
                .font(.system(size: 16, weight: .medium)).frame(width: 24).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 3) {
                Text(title).fontWeight(.semibold)
                Text(path.isEmpty ? "Не выбрана" : (path as NSString).abbreviatingWithTildeInPath)
                    .lineLimit(1).truncationMode(.middle).foregroundStyle(ink.opacity(0.75))
                    .font(.system(size: 11)).help(path)
            }
            Spacer(minLength: 0)
            Button { pick(cloud) } label: {
                Text("Выбрать…").font(.system(size: 12, weight: .medium)).frame(width: 86, height: 28)
            }.buttonStyle(GlassButton()).accessibilityLabel("Выбрать папку — " + title)
        }.padding(.horizontal, 12).frame(height: 52)
    }

    private func secret(_ title: String, text: Binding<String>, focus: Field) -> some View {
        HStack(spacing: 8) {
            Image(systemName: focus == .password ? "lock" : "checkmark.shield").frame(width: 15)
                .foregroundStyle(ink.opacity(0.68)).accessibilityHidden(true)
            SecureField("", text: text, prompt: Text(title).foregroundColor(ink.opacity(0.62)))
                .textFieldStyle(.plain).focused($field, equals: focus).accessibilityLabel(title)
        }.padding(.horizontal, 11).frame(height: 36)
        .background(GlassSurface(radius: 5, intensity: 0.10))
        .overlay(RoundedRectangle(cornerRadius: 5).strokeBorder(ink.opacity(field == focus ? 0.64 : 0)))
    }

    private func adjust(_ amount: Int) -> some View {
        Button {
            period = String(min(1440, max(1, (validPeriod ?? draft.minutes) + amount)))
        } label: {
            Image(systemName: amount > 0 ? "plus" : "minus").font(.system(size: 11, weight: .semibold))
                .frame(width: 28, height: 28)
        }.buttonStyle(GlassButton())
            .disabled(validPeriod == (amount > 0 ? 1440 : 1))
            .accessibilityLabel(amount > 0 ? "Увеличить интервал" : "Уменьшить интервал")
    }

    private var schedule: some View {
        HStack(spacing: 10) {
            Toggle("Автосинхронизация", isOn: $draft.automatic).labelsHidden()
                .toggleStyle(.switch).controlSize(.small).tint(Palette.weekly(scheme))
            VStack(alignment: .leading, spacing: 3) {
                Text("Автосинхронизация").fontWeight(.semibold)
                Text(draft.automatic ? "Пока открыт Prism" : "Сейчас только вручную")
                    .font(.system(size: 11)).foregroundStyle(ink.opacity(0.72))
            }
            Spacer()
            HStack(spacing: 7) {
                adjust(-1)
                TextField("5", text: $period).textFieldStyle(.plain).multilineTextAlignment(.center)
                    .monospacedDigit().frame(width: 45, height: 28).focused($field, equals: .period)
                    .background(ink.opacity(0.07), in: RoundedRectangle(cornerRadius: 4))
                    .overlay(RoundedRectangle(cornerRadius: 4).strokeBorder(ink.opacity(field == .period ? 0.6 : 0.12)))
                    .accessibilityLabel("Интервал в минутах")
                Text("мин").font(.system(size: 12))
                adjust(1)
            }.disabled(!draft.automatic).opacity(draft.automatic ? 1 : 0.58)
        }.padding(.horizontal, 12).frame(height: 56)
        .background(GlassSurface(radius: 6, intensity: 0.06))
        .animation(reduceMotion ? nil : .easeInOut(duration: 0.26), value: draft.automatic)
    }

    private var actions: some View {
        HStack(spacing: 9) {
            if saved != nil {
                Button("Отключить") { model.disconnectSync(); dismiss() }
                    .buttonStyle(.plain).foregroundStyle(ink.opacity(0.78))
                    .help("Остановить обмен и забыть пароль на этом Mac. Файлы останутся в папке.")
            }
            Spacer()
            Button { dismiss() } label: {
                Text("Отмена").fontWeight(.medium).padding(.horizontal, 14).frame(height: 34)
            }.buttonStyle(GlassButton()).keyboardShortcut(.cancelAction)
            Button {
                draft.intervalMinutes = validPeriod ?? draft.minutes
                if scheduleOnly { model.saveSchedule(draft) }
                else { model.runSync(draft, password: reuse ? nil : password) }
                dismiss()
            } label: {
                HStack(spacing: 10) {
                    Text(scheduleOnly ? "Сохранить" : "Синхронизировать").fontWeight(.semibold)
                    Image(systemName: scheduleOnly ? "checkmark" : "arrow.triangle.2.circlepath")
                        .font(.system(size: 12, weight: .bold)).foregroundStyle(ink)
                        .frame(width: 24, height: 24).background(Palette.background(scheme), in: RoundedRectangle(cornerRadius: 3))
                }.padding(.leading, 12).padding(.trailing, 5).frame(height: 34)
            }.buttonStyle(GlassButton(prominent: true)).disabled(!valid).keyboardShortcut(.defaultAction)
        }
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 13) {
            HStack {
                Text("Синхронизация чатов").font(.system(size: 22, weight: .bold)).tracking(-0.65)
                Spacer()
                PrismWordmark().frame(width: 104, height: 28)
            }.padding(.bottom, 4)
            providerBar
            VStack(spacing: 0) {
                folder("Общая папка на обоих устройствах", draft.folder, cloud: true)
                Rectangle().fill(ink.opacity(0.14)).frame(height: 1).padding(.horizontal, 12)
                folder("Рабочая папка новых чатов", draft.workspace, cloud: false)
            }.background(GlassSurface(radius: 6, intensity: 0.23))
            VStack(alignment: .leading, spacing: 7) {
                HStack(spacing: 9) {
                    secret(reuse ? "Сохранённый пароль" : "Общий пароль", text: $password, focus: .password)
                    if !reuse { secret("Повтори пароль", text: $repeatPassword, focus: .confirmation) }
                }
                Text(hint).font(.system(size: 11)).foregroundStyle(ink.opacity(0.75)).fixedSize(horizontal: false, vertical: true)
            }
            schedule
            Text("Prism шифрует чаты всех аккаунтов, включая архив. Разные продолжения сохраняются отдельно. Для приёма закрой Codex.")
                .font(.system(size: 12)).foregroundStyle(ink.opacity(0.8)).fixedSize(horizontal: false, vertical: true)
            if !model.syncStatus.isEmpty {
                Text(model.syncStatus).font(.system(size: 11)).foregroundStyle(ink.opacity(0.8))
                    .lineLimit(2).help(model.syncStatus)
            }
            actions
        }
        .font(.system(size: 13)).foregroundStyle(ink)
        .frame(width: 486).padding(22)
        .background { WindowBackground() }
        .onDisappear { password = ""; repeatPassword = "" }
    }
}
