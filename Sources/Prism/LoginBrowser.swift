import AppKit

@MainActor
struct LoginBrowser: Sendable {
    let bundle: String
    let remember: Bool
    private static func key(_ id: String) -> String { "loginBrowser." + id }

    func save(for id: String) {
        if remember { UserDefaults.standard.set(bundle, forKey: Self.key(id)) }
    }

    static func forget(_ id: String) {
        UserDefaults.standard.removeObject(forKey: key(id))
    }

    static func choose(for id: String?, editing: Bool = false) -> Self? {
        let known = [("Safari", "com.apple.Safari"), ("Google Chrome", "com.google.Chrome"),
                     ("Firefox", "org.mozilla.firefox"), ("Microsoft Edge", "com.microsoft.edgemac"),
                     ("Brave", "com.brave.Browser"), ("Arc", "company.thebrowser.Browser"),
                     ("Opera", "com.operasoftware.Opera"), ("Vivaldi", "com.vivaldi.Vivaldi")]
        let choices = [("Браузер по умолчанию", "system")] + known.filter {
            NSWorkspace.shared.urlForApplication(withBundleIdentifier: $0.1) != nil
        }
        let saved = id.flatMap { UserDefaults.standard.string(forKey: key($0)) }
        if !editing, let saved, choices.contains(where: { $0.1 == saved }) {
            return Self(bundle: saved, remember: false)
        }
        let alert = NSAlert()
        alert.messageText = "Браузер для входа"
        alert.addButton(withTitle: editing ? "Сохранить" : "Продолжить")
        alert.addButton(withTitle: "Отмена")
        let list = NSPopUpButton(frame: NSRect(x: 0, y: editing ? 0 : 32, width: 310, height: 28))
        if editing { list.addItem(withTitle: "Спрашивать каждый раз") }
        list.addItems(withTitles: choices.map { $0.0 })
        if let index = choices.firstIndex(where: { $0.1 == saved }) { list.selectItem(at: index + (editing ? 1 : 0)) }
        let box = NSButton(checkboxWithTitle: "Запомнить выбор для этого аккаунта", target: nil, action: nil)
        box.sizeToFit()
        let view = NSView(frame: NSRect(x: 0, y: 0, width: 310, height: editing ? 30 : 62))
        view.addSubview(list)
        if !editing { view.addSubview(box) }
        alert.accessoryView = view
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        let index = list.indexOfSelectedItem - (editing ? 1 : 0)
        if editing, let id {
            if index < 0 { forget(id) }
            else { UserDefaults.standard.set(choices[index].1, forKey: key(id)) }
            return nil
        }
        return Self(bundle: choices[index].1, remember: box.state == .on)
    }

    func open(_ url: URL) async -> Bool {
        if bundle == "system" { return NSWorkspace.shared.open(url) }
        guard let app = NSWorkspace.shared.urlForApplication(withBundleIdentifier: bundle) else { return false }
        return await withCheckedContinuation { result in
            NSWorkspace.shared.open([url], withApplicationAt: app, configuration: .init()) { running, error in
                result.resume(returning: running != nil && error == nil)
            }
        }
    }
}
