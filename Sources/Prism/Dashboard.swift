import AppKit
import PrismCore
import SwiftUI

struct Dashboard: View {
    @ObservedObject var model: AppModel
    @State private var syncing = false
    @State private var transfer: TransferRequest?
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.scenePhase) private var scenePhase

    var body: some View {
        ZStack(alignment: .bottomTrailing) {
            accountsPage.focusEntrance()
            if let operation = model.operation {
                statusBanner(operation)
                    .padding(24)
                    .transition(reduceMotion ? .identity : .move(edge: .bottom).combined(with: .focus))
            } else if let notice = model.notice {
                noticeBanner(notice)
                    .padding(24)
                    .transition(reduceMotion ? .identity : .move(edge: .bottom).combined(with: .focus))
            }
        }
        .foregroundStyle(Palette.accent(scheme))
        .background { WindowBackground() }
        .animation(reduceMotion ? nil : Motion.theme, value: scheme)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.30), value: model.operation != nil)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.30), value: model.notice?.id)
        .task { await model.refresh() }
        .task(id: scenePhase) {
            if scenePhase == .active { await model.monitorUsage() }
        }
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.didBecomeActiveNotification)) { _ in
            Task { await model.refresh() }
        }
        .task {
            while !Task.isCancelled {
                do { try await Task.sleep(for: .seconds(15)) } catch { return }
                if !syncing && transfer == nil && NSApp.modalWindow == nil { model.automaticSync() }
            }
        }
        .sheet(isPresented: $syncing) { SyncSheet(model: model).focusEntrance() }
        .sheet(item: $transfer) { item in TransferSheet(model: model, request: item).focusEntrance() }
        .sheet(item: $model.confirmation) { action in confirmationSheet(action).focusEntrance() }
    }

    private var accountsPage: some View {
        VStack(alignment: .leading, spacing: 16) {
            HStack(spacing: 10) {
                ChatGPTMark()
                Text("CODEX").font(.system(size: 16, weight: .bold)).tracking(-0.6)
                if model.preview {
                    Text("Демонстрация").foregroundStyle(.secondary).font(.system(size: 12))
                }
                Spacer()
                ThemePicker(selection: $model.theme)
                Button { Task { await model.refresh(forceLimits: true) } } label: {
                    Group {
                        if model.loadingUsage.isEmpty {
                            Image(systemName: "arrow.clockwise").font(.system(size: 13, weight: .semibold))
                        } else {
                            ProgressView().controlSize(.small)
                        }
                    }.frame(width: 35, height: 35)
                }
                .buttonStyle(GlassButton())
                .help("Обновить аккаунты, тарифы и лимиты")
                .accessibilityLabel("Обновить аккаунты, тарифы и лимиты")
                .disabled(model.operation != nil || !model.loadingUsage.isEmpty)
                Button { model.addAccount() } label: {
                    HStack(spacing: 10) {
                        Text("Добавить").font(.system(size: 13, weight: .semibold))
                        Image(systemName: "arrow.up.right").font(.system(size: 13, weight: .bold))
                            .foregroundStyle(Palette.accent(scheme)).frame(width: 25, height: 25)
                            .background(Palette.background(scheme), in: RoundedRectangle(cornerRadius: 3))
                    }
                    .padding(.leading, 10).padding(.trailing, 5).frame(height: 35)
                }
                .frame(width: 114)
                .buttonStyle(GlassButton(prominent: true))
                .disabled(model.operation != nil)
            }
            .frame(height: 36)
            .themeBlur(scheme, radius: reduceMotion ? 0 : 1.2)

            VStack(alignment: .leading, spacing: 16) {
                activeCard

                HStack(spacing: 8) {
                    Text("Сохранённые аккаунты").font(.system(size: 16, weight: .semibold))
                    Text(String(model.profiles.count))
                        .font(.system(size: 12, weight: .medium)).foregroundStyle(.secondary)
                    Spacer()
                    Menu {
                        Button("Синхронизация чатов…") { syncing = true }
                        Divider()
                        Button("Экспорт чатов и проектов…") {
                            transfer = TransferRequest.choose(exporting: true, profiles: [], history: true)
                        }
                        Button("Импорт чатов и проектов…") {
                            transfer = TransferRequest.choose(exporting: false, profiles: [], history: true)
                        }
                    } label: {
                        Label("История", systemImage: "bubble.left.and.bubble.right")
                            .font(.system(size: 11, weight: .medium))
                    }
                    .fixedSize().disabled(model.preview || model.operation != nil)
                    .help("Перенос чатов и проектов Codex")
                    transferButton(exporting: false)
                    transferButton(exporting: true)
                    Divider().frame(height: 13).padding(.horizontal, 4)
                    Label("Связка ключей", systemImage: "lock")
                        .font(.system(size: 11)).foregroundStyle(.secondary)
                }
                .padding(.horizontal, 4)
                .padding(.top, 4)
                if model.profiles.isEmpty { emptyCard }
                else {
                    ScrollView {
                        LazyVStack(spacing: 10) {
                            ForEach(model.profiles) { profile in
                                AccountRow(profile: profile, active: model.active?.id == profile.id,
                                           usage: model.usage[profile.id], loading: model.loadingUsage.contains(profile.id),
                                           disabled: model.operation != nil,
                                           connect: { model.addAccount(forLimits: profile) }, renew: { model.addAccount(renew: profile) }, select: {
                                    model.confirmation = Confirmation(operation: .activate, profile: profile)
                                }, remove: {
                                    model.confirmation = Confirmation(operation: .remove, profile: profile)
                                })
                            }
                        }
                        .padding(.bottom, 3)
                    }
                }
            }
            .themeBlur(scheme, radius: reduceMotion ? 0 : 4.5)
        }
        .padding(.horizontal, 24)
        .padding(.top, 12)
        .padding(.bottom, 17)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }

    private func transferButton(exporting: Bool) -> some View {
        Button {
            transfer = TransferRequest.choose(exporting: exporting, profiles: model.profiles)
        } label: {
            Label(exporting ? "Экспорт" : "Импорт", systemImage: exporting ? "square.and.arrow.up" : "square.and.arrow.down")
                .font(.system(size: 11, weight: .medium)).padding(.horizontal, 8).frame(height: 26)
        }
        .buttonStyle(GlassButton())
        .disabled(model.preview || model.operation != nil || (exporting && model.profiles.isEmpty))
        .help(exporting ? "Зашифровать сохранённые аккаунты" : "Открыть файл .prism")
    }

    private var activeCard: some View {
        let identity = model.active
        let saved = model.profiles.contains { $0.id == identity?.id }
        return VStack(alignment: .leading, spacing: 19) {
            HStack(spacing: 13) {
                VStack(alignment: .leading, spacing: 4) {
                    if identity != nil {
                        Text("СЕЙЧАС В CODEX").font(.system(size: 9, weight: .medium, design: .monospaced))
                            .tracking(1.2).foregroundStyle(Palette.accent(scheme).opacity(0.85))
                    }
                    HStack(spacing: 8) {
                        Text(identity?.displayName ?? "Вход не обнаружен")
                            .font(.system(size: 20, weight: .semibold)).lineLimit(1)
                        if let identity = identity { PlanBadge(identity: identity, usage: model.usage[identity.id]) }
                    }
                    Text(identity?.email ?? (identity != nil ? "Codex" : model.unsupported ? "Активный вход использует другой режим." : "Войди через Codex или добавь аккаунт в Prism."))
                        .foregroundStyle(.secondary).font(.system(size: 12)).lineLimit(identity == nil ? 2 : 1)
                }
                Spacer(minLength: 6)
                if identity != nil && !saved {
                    Button { model.saveActive() } label: {
                        Label("Сохранить вход", systemImage: "tray.and.arrow.down")
                            .font(.system(size: 11, weight: .semibold)).padding(.horizontal, 11).frame(height: 32)
                    }
                    .buttonStyle(GlassButton()).disabled(model.operation != nil)
                }
                PrismWordmark().frame(width: 219, height: 56).layoutPriority(1)
            }
            .frame(minHeight: 58)
            if let identity = identity {
                LimitStrip(usage: model.usage[identity.id], loading: model.loadingUsage.contains(identity.id), expanded: true)
            }
        }
        .padding(.horizontal, 4)
        .padding(.top, 13)
        .padding(.bottom, 21)
        .frame(maxWidth: .infinity, minHeight: 125, alignment: .leading)
    }

    private var emptyCard: some View {
        HStack(spacing: 13) {
            Image(systemName: "person.crop.circle.badge.plus")
                .font(.system(size: 23, weight: .light)).foregroundStyle(Palette.accent(scheme))
                .frame(width: 42, height: 42)
                .background(.ultraThinMaterial, in: RoundedRectangle(cornerRadius: 13))
            VStack(alignment: .leading, spacing: 4) {
                Text("Здесь будут твои аккаунты").font(.system(size: 14, weight: .semibold))
                Text("Сохрани текущий вход или добавь ещё один через браузер.").font(.system(size: 12))
                    .foregroundStyle(.secondary)
            }
            Spacer()
        }
        .padding(15).frame(maxWidth: .infinity, alignment: .leading)
        .background { GlassSurface(radius: 17, intensity: 0.20) }
    }

    private func statusBanner(_ title: String) -> some View {
        HStack(spacing: 10) {
            ProgressView().controlSize(.small)
            Text(title).font(.system(size: 12, weight: .semibold))
            if model.canCancel { Button("Отменить") { model.cancel() }.controlSize(.small) }
        }
        .padding(.horizontal, 14).padding(.vertical, 11)
        .background { GlassSurface(radius: 15, intensity: 0.67) }
        .shadow(color: .black.opacity(0.14), radius: 9, y: 3)
        .accessibilityElement(children: .combine)
    }

    private func noticeBanner(_ notice: Notice) -> some View {
        HStack(spacing: 9) {
            Image(systemName: notice.error ? "exclamationmark.circle.fill" : "checkmark.circle.fill")
                .foregroundStyle(notice.error ? .orange : Palette.accent(scheme))
            Text(notice.text).font(.system(size: 12, weight: .medium))
                .fixedSize(horizontal: false, vertical: true)
        }
        .padding(.horizontal, 13).padding(.vertical, 11)
        .frame(maxWidth: 390, alignment: .leading)
        .background { GlassSurface(radius: 15, intensity: 0.75) }
        .shadow(color: .black.opacity(0.14), radius: 9, y: 3)
    }

    private func confirmationSheet(_ action: Confirmation) -> some View {
        let activation = action.operation == .activate
        return VStack(alignment: .leading, spacing: 13) {
            Avatar(identity: action.profile.identity, size: 46)
            Text(activation ? "Переключить аккаунт?" : "Удалить сохранённый вход?")
                .font(.system(size: 22, weight: .semibold, design: .rounded))
            Text(action.profile.identity.email ?? action.profile.identity.displayName)
                .font(.system(size: 13, weight: .semibold))
            Text(activation
                 ? "Prism сохранит текущий вход, закроет Codex и откроет его с выбранным аккаунтом. Перед переключением заверши активные задачи."
                 : "Сессия исчезнет из Prism. В этот аккаунт можно войти снова через браузер.")
                .font(.system(size: 13)).foregroundStyle(.secondary).fixedSize(horizontal: false, vertical: true)
            HStack(spacing: 10) {
                Spacer()
                Button("Отмена") { model.confirmation = nil }.keyboardShortcut(.cancelAction)
                Button(activation ? "Переключить" : "Удалить") {
                    model.confirmation = nil
                    model.confirm(action)
                }
                .keyboardShortcut(.defaultAction)
                .buttonStyle(.borderedProminent)
                .tint(activation ? Palette.accent(scheme) : .red)
            }
            .padding(.top, 7)
        }
        .padding(23).frame(width: 410)
        .background(.ultraThinMaterial)
    }
}

private struct ThemePicker: View {
    @Binding var selection: Theme
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @Environment(\.layoutDirection) private var direction
    @State private var hovered: Theme?

    private let width: CGFloat = 31
    private let spacing: CGFloat = 2

    private var indicatorOffset: CGFloat {
        let index = Theme.allCases.firstIndex(of: selection) ?? 0
        return CGFloat(index) * (width + spacing) * (direction == .rightToLeft ? -1 : 1)
    }

    var body: some View {
        HStack(spacing: spacing) {
            ForEach(Theme.allCases) { theme in
                let selected = selection == theme
                Button { selection = theme } label: {
                    Image(systemName: theme.icon)
                        .font(.system(size: 13, weight: .medium))
                        .foregroundColor(selected ? Palette.accent(scheme) : hovered == theme ? .primary : .secondary)
                        .scaleEffect(reduceMotion ? 1 : selected ? 1.09 : hovered == theme ? 1.05 : 1)
                        .focusChange(hovered == theme, radius: 0.7, duration: 0.14)
                        .frame(width: width, height: 29)
                        .contentShape(Rectangle())
                }
                .buttonStyle(ThemeButtonStyle())
                .onHover { inside in
                    if inside { hovered = theme }
                    else if hovered == theme { hovered = nil }
                }
                .help(theme.title + " тема")
                .accessibilityLabel(theme.title + " тема")
                .accessibilityAddTraits(selected ? .isSelected : [])
            }
        }
        .background(alignment: .leading) {
            GlassSurface(radius: 16, intensity: 0.55)
                .frame(width: width)
                .shadow(color: .black.opacity(0.10), radius: 3, y: 1)
                .focusChange(selection, radius: 1.6, duration: 0.24)
                .offset(x: indicatorOffset)
                .allowsHitTesting(false)
        }
        .animation(reduceMotion ? nil : .spring(response: 0.37, dampingFraction: 0.82), value: selection)
        .animation(reduceMotion ? nil : .easeOut(duration: 0.14), value: hovered)
        .padding(3)
        .background { GlassSurface(radius: 18, intensity: 0.09) }
    }
}

private struct ThemeButtonStyle: ButtonStyle {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func makeBody(configuration: Configuration) -> some View {
        configuration.label
            .focusChange(configuration.isPressed, radius: 0.8, duration: 0.14)
            .scaleEffect(configuration.isPressed && !reduceMotion ? 0.87 : 1)
            .animation(reduceMotion ? nil : .spring(response: 0.24, dampingFraction: 0.72),
                       value: configuration.isPressed)
    }
}

private struct AccountRow: View {
    let profile: Profile
    let active: Bool
    let usage: LimitDisplay?
    let loading: Bool
    let disabled: Bool
    let connect: () -> Void
    let renew: () -> Void
    let select: () -> Void
    let remove: () -> Void
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var hovering = false

    var body: some View {
        HStack(spacing: 12) {
            Avatar(identity: profile.identity, size: 38)
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 6) {
                    Text(profile.identity.displayName).font(.system(size: 14, weight: .semibold)).lineLimit(1)
                    PlanBadge(identity: profile.identity, usage: usage)
                    if let message = usage?.error {
                        Image(systemName: "exclamationmark.circle.fill")
                            .foregroundStyle(.orange).help(message).accessibilityLabel(message)
                    }
                }
                if let email = profile.identity.email {
                    Text(email).font(.system(size: 11)).foregroundStyle(.secondary).lineLimit(1)
                }
            }
            .help([profile.identity.displayName, profile.identity.email].compactMap { $0 }.joined(separator: "\n"))
            .frame(maxWidth: .infinity, alignment: .leading)
            LimitStrip(usage: usage, loading: loading, expanded: false)
                .frame(width: 284)
            HStack(spacing: 6) {
                if active {
                    Label("Активен", systemImage: "checkmark.circle.fill")
                        .font(.system(size: 12, weight: .semibold)).foregroundStyle(Palette.accent(scheme))
                        .frame(width: 91, height: 31)
                } else {
                    let needsLogin = usage?.needsLogin == true
                    Button(action: needsLogin ? renew : select) {
                        Text(needsLogin ? "Войти" : "Выбрать")
                            .font(.system(size: 12, weight: .semibold))
                            .frame(width: 91, height: 31)
                    }
                    .buttonStyle(GlassButton())
                    .disabled(disabled || (needsLogin && loading))
                    .help(needsLogin ? "Обновить сохранённый вход без переключения Codex." : "Переключить Codex на этот аккаунт.")
                }
                Menu {
                    Button("Войти заново", action: renew)
                    Button("Вход для лимитов", action: connect)
                    Button("Браузер для входа…") { _ = LoginBrowser.choose(for: profile.id, editing: true) }
                    if !active { Button("Удалить сохранённый вход", role: .destructive, action: remove) }
                } label: {
                    Image(systemName: "ellipsis").frame(width: 22)
                }
                .menuStyle(.borderlessButton)
                .menuIndicator(.hidden)
                .fixedSize()
                .disabled(disabled)
                .accessibilityLabel("Действия с аккаунтом")
            }
            .frame(width: 125)
        }
        .padding(.horizontal, 16).padding(.vertical, 13)
        .background {
            let ink = scheme == .dark ? Color.white : Color.black
            RoundedRectangle(cornerRadius: 5)
                .fill(ink.opacity(hovering ? 0.10 : active ? 0.075 : 0.035))
                .overlay { RoundedRectangle(cornerRadius: 5).strokeBorder(ink.opacity(0.10)) }
        }
        .focusChange(hovering, radius: 0.65, duration: 0.20)
        .onHover { hovering = $0 }
        .animation(reduceMotion ? nil : .easeOut(duration: 0.19), value: hovering)
    }
}

private struct LimitStrip: View {
    let usage: LimitDisplay?
    let loading: Bool
    let expanded: Bool

    var body: some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: expanded ? 32 : 20) {
                LimitMeter(title: "5 ч", window: usage?.limits?.fiveHours, expanded: expanded, weekly: false)
                LimitMeter(title: "Неделя", window: usage?.limits?.week, expanded: expanded, weekly: true)
            }
            .opacity(usage?.error == nil ? 1 : 0.73)
            if expanded, let error = usage?.error {
                Label(usage?.limits == nil ? error : "Показаны последние полученные данные.",
                      systemImage: "exclamationmark.circle")
                    .font(.system(size: 10, weight: .medium)).foregroundStyle(.secondary).help(error)
            } else if expanded && loading && usage == nil {
                Text("Загружаю лимиты…").font(.system(size: 10)).foregroundStyle(.secondary)
            }
        }
    }
}

private struct LimitMeter: View {
    let title: String
    let window: UsageWindow?
    let expanded: Bool
    let weekly: Bool
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    private var percent: String {
        guard let value = window?.remainingPercent else { return "—" }
        return value > 0 && value < 1 ? "<1%" : "\(Int(value.rounded(.down)))%"
    }

    private var reset: String? {
        guard let date = window?.resetsAt else { return nil }
        let style = Date.FormatStyle.dateTime.locale(Locale(identifier: "ru_RU"))
        let day = date.formatted(style.day().month(.abbreviated))
        let time = date.formatted(style.hour().minute())
        return "\(day), \(time)"
    }

    private var summary: String {
        guard window != nil else { return "\(title): нет данных" }
        let deadline = reset.map { "Сброс \($0)" } ?? "Время сброса неизвестно"
        return "\(title): осталось \(percent). \(deadline)."
    }

    private var meterColor: Color {
        if let value = window?.remainingPercent, value <= 15 { return scheme == .dark ? Color(red: 1, green: 0.52, blue: 0.40) : Color(red: 0.66, green: 0.21, blue: 0.12) }
        if weekly { return Palette.weekly(scheme) }
        return Palette.accent(scheme)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: expanded ? 7 : 5) {
            HStack(spacing: 4) {
                Text(title).foregroundStyle(.secondary).fixedSize(horizontal: true, vertical: false)
                Spacer(minLength: 0)
                Text(percent).foregroundStyle(window == nil ? Color.secondary : meterColor).monospacedDigit().fixedSize(horizontal: true, vertical: false)
            }
            .font(.system(size: expanded ? 13 : 11, weight: .semibold))
            ProgressView(value: (window?.remainingPercent ?? 0) / 100)
                .focusChange(window?.remainingPercent, radius: 1.1, duration: 0.28)
                .progressViewStyle(LimitBar(color: meterColor, expanded: expanded))
                .animation(reduceMotion ? nil : .easeOut(duration: 0.40), value: window?.remainingPercent)
            HStack(spacing: 4) {
                Image(systemName: "clock.arrow.circlepath")
                if let reset = reset {
                    Text(expanded ? "Сброс \(reset)" : reset)
                } else {
                    Text(window == nil ? "Нет данных" : "Сброс —")
                }
            }
            .font(.system(size: expanded ? 12 : 11)).monospacedDigit()
            .foregroundStyle(Color.primary.opacity(0.73)).lineLimit(1)
        }
        .frame(maxWidth: .infinity)
        .help(summary)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(summary)
    }
}

private struct LimitBar: ProgressViewStyle {
    let color: Color
    let expanded: Bool
    func makeBody(configuration: Configuration) -> some View {
        GeometryReader { geometry in
            ZStack(alignment: .leading) {
                Capsule().fill(Color.secondary.opacity(0.18))
                Capsule().fill(color).frame(width: geometry.size.width * (configuration.fractionCompleted ?? 0))
            }
        }
        .frame(height: expanded ? 6 : 4)
    }
}

private struct PlanBadge: View {
    let identity: AccountIdentity
    let usage: LimitDisplay?
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        if let plan = usage?.plan ?? identity.plan {
            let color = plan.lowercased() == "free" ? Color.secondary : Palette.accent(scheme)
            let current = usage?.limits?.plan != nil && usage?.error == nil
            Text(plan.uppercased()).font(.system(size: 9, weight: .semibold)).tracking(0.4)
                .lineLimit(1).frame(maxWidth: 105).fixedSize()
                .padding(.horizontal, 7).padding(.vertical, 3)
                .foregroundStyle(color)
                .background(color.opacity(0.12), in: RoundedRectangle(cornerRadius: 3))
                .layoutPriority(1)
                .help((current ? "Тариф Codex: " : "Последний известный тариф: ") + plan.uppercased())
        }
    }
}

private struct Avatar: View {
    let identity: AccountIdentity?
    let size: CGFloat
    @Environment(\.colorScheme) private var scheme

    private var tint: Color {
        let colors: [Color] = [Color(white: 0.38), Color(white: 0.29), Color(white: 0.33), Color(white: 0.44)]
        let index = identity?.id.utf8.reduce(0) { ($0 * 31 + Int($1)) % colors.count } ?? 0
        return colors[index]
    }
    var body: some View {
        ZStack {
            Circle()
                .fill(LinearGradient(colors: [tint, Palette.graphite],
                                     startPoint: .topLeading, endPoint: .bottomTrailing))
            if let identity = identity {
                Text(identity.displayName.split(separator: " ").prefix(2).compactMap(\.first).map(String.init).joined().uppercased())
                    .font(.system(size: size * 0.31, weight: .semibold, design: .rounded))
            } else {
                Image(systemName: "person.crop.circle").font(.system(size: size * 0.44, weight: .light))
            }
        }
        .foregroundStyle(.white)
        .frame(width: size, height: size)
        .overlay {
            Circle()
                .strokeBorder(.white.opacity(scheme == .dark ? 0.22 : 0.47), lineWidth: 1)
        }
        .accessibilityHidden(true)
    }
}
