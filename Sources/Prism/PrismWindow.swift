import AppKit
import SwiftUI

struct PrismWindow: View {
    @ObservedObject private var model: AppModel
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var systemScheme: ColorScheme
    @State private var titleBarScheme: ColorScheme

    @MainActor
    init(model: AppModel) {
        self.model = model
        let systemScheme = Self.scheme(for: NSApplication.shared.effectiveAppearance)
        _systemScheme = State(initialValue: systemScheme)
        _titleBarScheme = State(initialValue: model.theme.scheme ?? systemScheme)
    }

    var body: some View {
        let scheme = model.theme.scheme ?? systemScheme
        Dashboard(model: model)
            .environment(\.colorScheme, scheme)
            .preferredColorScheme(reduceMotion ? scheme : titleBarScheme)
            .task(id: scheme) {
                guard titleBarScheme != scheme else { return }
                // AppKit switches the native title bar in one step. Match it to the midpoint.
                if !reduceMotion {
                    do { try await Task.sleep(for: .seconds(Motion.themeDuration / 2)) }
                    catch { return }
                }
                if !Task.isCancelled { titleBarScheme = scheme }
            }
            .onReceive(NSApplication.shared.publisher(for: \.effectiveAppearance)
                .map(Self.scheme(for:)).removeDuplicates()) { scheme in
                if systemScheme != scheme { systemScheme = scheme }
            }
    }

    private static func scheme(for appearance: NSAppearance) -> ColorScheme {
        appearance.bestMatch(from: [.aqua, .darkAqua]) == .darkAqua ? .dark : .light
    }
}
