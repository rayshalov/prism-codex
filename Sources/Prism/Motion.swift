import SwiftUI

// Interpolate the phase so a reversal continues from the current blur radius.
private struct BlurPulse: AnimatableModifier {
    var animatableData: CGFloat
    let radius: CGFloat

    func body(content: Content) -> some View {
        let phase = animatableData
        let amount = phase > 0 && phase < 1 ? sin(.pi * phase) : 0
        return content.blur(radius: radius * amount)
    }
}

private struct FocusChange<Value: Equatable>: ViewModifier {
    let value: Value
    let radius: CGFloat
    let duration: Double
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var phase = false

    func body(content: Content) -> some View {
        content
            .modifier(BlurPulse(animatableData: phase ? 1 : 0, radius: reduceMotion ? 0 : radius))
            .onChange(of: value) { _ in
                guard !reduceMotion else { return }
                withAnimation(.timingCurve(0.22, 0.1, 0.26, 1, duration: duration)) {
                    phase.toggle()
                }
            }
    }
}

private struct FocusEntrance: ViewModifier {
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var revealed = false

    func body(content: Content) -> some View {
        content
            .blur(radius: reduceMotion || revealed ? 0 : 5)
            .opacity(reduceMotion || revealed ? 1 : 0)
            .onAppear {
                withAnimation(reduceMotion ? nil : .easeOut(duration: 0.50)) { revealed = true }
            }
    }
}

private struct Defocus: ViewModifier {
    let radius: CGFloat
    func body(content: Content) -> some View { content.blur(radius: radius) }
}

extension AnyTransition {
    static var focus: AnyTransition {
        .modifier(active: Defocus(radius: 4), identity: Defocus(radius: 0)).combined(with: .opacity)
    }
}

enum Motion {
    static let themeDuration = 0.68
    static let theme = Animation.easeInOut(duration: themeDuration)
}

extension View {
    func focusEntrance() -> some View {
        modifier(FocusEntrance())
    }

    func focusChange<Value: Equatable>(_ value: Value, radius: CGFloat = 0.9,
                                       duration: Double = 0.18) -> some View {
        modifier(FocusChange(value: value, radius: radius, duration: duration))
    }

    func themeBlur(_ scheme: ColorScheme, radius: CGFloat) -> some View {
        modifier(BlurPulse(animatableData: scheme == .dark ? 1 : 0, radius: radius))
    }
}
