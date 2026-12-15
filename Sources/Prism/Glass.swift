import AppKit
import SwiftUI

enum Palette {
    static let paper = Color(red: 0.94, green: 0.93, blue: 0.90)
    static let graphite = Color(white: 0.16)
    static let coal = Color(red: 0.052, green: 0.050, blue: 0.047)

    static func accent(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? paper : coal
    }

    static func background(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? coal : paper
    }

    static func weekly(_ scheme: ColorScheme) -> Color {
        scheme == .dark ? Color(red: 0.70, green: 0.73, blue: 0.72) : Color(red: 0.26, green: 0.30, blue: 0.29)
    }
}

// Use the desktop behind the window as the blur source, including on Ventura.
private struct WindowBlur: NSViewRepresentable {
    final class Backdrop: NSVisualEffectView {
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            window?.isOpaque = false
            window?.backgroundColor = .clear
        }
    }

    func makeNSView(context: Context) -> Backdrop {
        let view = Backdrop()
        view.blendingMode = .behindWindow
        view.material = .sidebar
        view.state = .active
        return view
    }

    func updateNSView(_ view: Backdrop, context: Context) {}
}

struct WindowBackground: View {
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency

    var body: some View {
        ZStack {
            if !reduceTransparency { WindowBlur() }
            Horizon()
        }
        .allowsHitTesting(false)
        .accessibilityHidden(true)
    }
}

struct GlassSurface: View {
    let radius: CGFloat
    let intensity: Double
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceTransparency) private var reduceTransparency

    var body: some View {
        let shape = RoundedRectangle(cornerRadius: radius, style: .continuous)
        let dark = scheme == .dark
        let tint = dark ? Palette.graphite : Color.white
        ZStack {
            shape.fill(tint.opacity(reduceTransparency ? 1 : min(1, (dark ? 0.38 : 0.18) + intensity)))
            shape.fill(LinearGradient(colors: [.white.opacity(dark ? 0.055 : 0.36), .clear, .white.opacity(0.04)],
                                      startPoint: .topLeading, endPoint: .bottomTrailing))
            shape.strokeBorder(LinearGradient(colors: [.white.opacity(dark ? 0.24 : 0.95),
                                                       .white.opacity(dark ? 0.07 : 0.32),
                                                       .white.opacity(dark ? 0.13 : 0.70)],
                                              startPoint: .topLeading, endPoint: .bottomTrailing), lineWidth: 1)
        }
        .accessibilityHidden(true)
    }
}

struct GlassButton: ButtonStyle {
    var prominent = false
    @Environment(\.colorScheme) private var scheme
    @Environment(\.isEnabled) private var enabled
    @Environment(\.accessibilityReduceMotion) private var reduceMotion

    func makeBody(configuration: Configuration) -> some View {
        let surface = scheme == .dark ? Palette.graphite : Color(white: 0.98)
        return configuration.label
            .foregroundStyle(prominent ? Palette.background(scheme) : Color.primary)
            .contentShape(Rectangle())
            .background {
                RoundedRectangle(cornerRadius: 4, style: .continuous)
                    .fill(prominent ? Palette.accent(scheme) : surface.opacity(0.88))
                    .overlay { RoundedRectangle(cornerRadius: 4).strokeBorder(Color.primary.opacity(0.12)) }
            }
            .opacity(enabled ? (configuration.isPressed ? 0.7 : 1) : 0.46)
            .focusChange(configuration.isPressed, radius: 0.8, duration: 0.18)
            .scaleEffect(configuration.isPressed && !reduceMotion ? 0.96 : 1)
            .animation(reduceMotion ? nil : .spring(response: 0.27, dampingFraction: 0.69), value: configuration.isPressed)
    }
}
