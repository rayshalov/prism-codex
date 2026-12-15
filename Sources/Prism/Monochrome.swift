import AppKit
import SwiftUI

struct Horizon: View {
    @Environment(\.colorScheme) private var scheme

    // A small, repeatable halftone tile keeps the texture fixed while resizing.
    private static let screen: Image = {
        let side = 192
        var pixels = [UInt8]()
        pixels.reserveCapacity(side * side * 4)
        var seed: UInt32 = 107
        for y in 0..<side {
            for x in 0..<side {
                seed = 1664525 &* seed &+ 1013904223
                let noise = Int(seed >> 24)
                let dx = (x + (y / 6 % 2) * 3) % 6 - 3
                let dy = y % 6 - 3
                let dot = dx * dx + dy * dy <= 2
                let tone: UInt8 = !dot && noise > 127 ? 255 : 0
                pixels += [tone, tone, tone, UInt8(dot ? 82 : abs(noise - 128) / 8)]
            }
        }
        let provider = CGDataProvider(data: Data(pixels) as CFData)!
        let image = CGImage(width: side, height: side, bitsPerComponent: 8, bitsPerPixel: 32,
                            bytesPerRow: side * 4, space: CGColorSpaceCreateDeviceRGB(),
                            bitmapInfo: CGBitmapInfo(rawValue: CGImageAlphaInfo.last.rawValue),
                            provider: provider, decode: nil, shouldInterpolate: true, intent: .defaultIntent)!
        return Image(decorative: image, scale: 2)
    }()

    var body: some View {
        let dark = scheme == .dark
        let ground = Palette.background(scheme)
        let sky = dark ? Color(red: 0.32, green: 0.35, blue: 0.35) : Color(red: 0.72, green: 0.75, blue: 0.74)
        let haze = dark ? Color(red: 0.54, green: 0.50, blue: 0.43) : Color(red: 0.62, green: 0.59, blue: 0.53)
        ZStack(alignment: .top) {
            ground.opacity(0.94)
            GeometryReader { proxy in
                let width = proxy.size.width
                sky.mask(LinearGradient(colors: [.white, .white.opacity(0.85), .clear],
                                        startPoint: .top, endPoint: .bottom))
                    .frame(height: 212)
                ForEach([-1, 1], id: \.self) { sign in
                    Ellipse().fill(ground)
                        .frame(width: width * 1.1, height: 224)
                        .rotationEffect(.degrees(Double(sign) * -19))
                        .blur(radius: 28)
                        .position(x: sign < 0 ? 0 : width, y: 190)
                }
                Ellipse().fill(haze.opacity(0.45))
                    .frame(width: width * 0.85, height: 40)
                    .blur(radius: 22)
                    .position(x: width * 0.57, y: 168)
                Ellipse().fill(.white.opacity(dark ? 0.4 : 0.85))
                    .frame(width: width * 0.55, height: 8)
                    .blur(radius: 8)
                    .position(x: width * 0.56, y: 168)
            }
            Self.screen.resizable(resizingMode: .tile)
                .opacity(dark ? 1 : 0.34)
                .mask(LinearGradient(colors: [.white, .white.opacity(dark ? 0.73 : 0.32), .white.opacity(dark ? 0.14 : 0.06)],
                                     startPoint: .top, endPoint: .bottom))
        }
        .clipped()
        .accessibilityHidden(true)
    }
}

struct ChatGPTMark: View {
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        (scheme == .dark ? Color.white : Palette.coal)
            .mask(knot)
            .frame(width: 32, height: 32)
            .accessibilityLabel("ChatGPT")
    }

    private var knot: some View {
        Canvas { context, size in
            context.translateBy(x: size.width / 2, y: size.height / 2)
            let scale = min(size.width, size.height) / 58
            context.scaleBy(x: scale, y: scale)

            // Six identical strands form the knot and its central hexagon.
            var strand = Path()
            strand.move(to: CGPoint(x: 0, y: 16 / sqrt(3)))
            strand.addLine(to: CGPoint(x: -16, y: 0))
            strand.addLine(to: CGPoint(x: -16, y: -14))
            strand.addArc(center: CGPoint(x: -3, y: -14), radius: 13,
                          startAngle: .degrees(180), endAngle: .degrees(321), clockwise: false)
            for _ in 0..<6 {
                context.stroke(strand, with: .color(.white.opacity(0.92)),
                               style: StrokeStyle(lineWidth: 2.4, lineCap: .round, lineJoin: .round))
                context.rotate(by: .degrees(60))
            }
        }
    }
}

struct PrismWordmark: View {
    @Environment(\.colorScheme) private var scheme
    @Environment(\.accessibilityReduceMotion) private var reduceMotion
    @State private var hovered: Int?

    // Keep the original lettering in its 312 × 80 design space.
    private static let edges: [CGFloat] = [0, 62, 123, 154, 223, 312]
    private static let glyphs: [Path] = {
        func bowl(_ x: CGFloat) -> Path {
            var path = Path()
            path.move(to: CGPoint(x: x, y: 79))
            path.addLine(to: CGPoint(x: x, y: 10))
            path.addLine(to: CGPoint(x: x + 24, y: 10))
            path.addCurve(to: CGPoint(x: x + 24, y: 44),
                          control1: CGPoint(x: x + 51, y: 10), control2: CGPoint(x: x + 51, y: 44))
            path.addLine(to: CGPoint(x: x, y: 44))
            return path
        }
        var r = bowl(72)
        r.addLines([CGPoint(x: 93, y: 44), CGPoint(x: 113, y: 75)])
        var i = Path()
        i.addLines([CGPoint(x: 145, y: 2), CGPoint(x: 133, y: 78)])
        var s = Path()
        s.move(to: CGPoint(x: 209, y: 25))
        s.addCurve(to: CGPoint(x: 164, y: 25), control1: CGPoint(x: 209, y: 3), control2: CGPoint(x: 164, y: 3))
        s.addCurve(to: CGPoint(x: 210, y: 54), control1: CGPoint(x: 164, y: 43), control2: CGPoint(x: 210, y: 35))
        s.addCurve(to: CGPoint(x: 162, y: 53), control1: CGPoint(x: 210, y: 77), control2: CGPoint(x: 162, y: 77))
        var m = Path()
        m.addLines([CGPoint(x: 235, y: 79), CGPoint(x: 235, y: 10), CGPoint(x: 239, y: 10),
                    CGPoint(x: 269, y: 69), CGPoint(x: 299, y: 10), CGPoint(x: 303, y: 10), CGPoint(x: 303, y: 79)])
        return [bowl(9), r, i, s, m]
    }()

    var body: some View {
        GeometryReader { proxy in
            let scale = proxy.size.width / 312
            let ink = scheme == .dark ? Color(red: 0.88, green: 0.87, blue: 0.83) : Palette.coal
            ZStack(alignment: .topLeading) {
                ForEach(Self.glyphs.indices, id: \.self) { index in
                    let selected = hovered == index
                    let raised = selected && !reduceMotion
                    Self.glyphs[index]
                        .applying(CGAffineTransform(scaleX: scale, y: proxy.size.height / 80))
                        .stroke(ink, style: StrokeStyle(lineWidth: 16 * scale, lineJoin: .round))
                        .opacity(selected ? 1 : 0.87)
                        .focusChange(selected, radius: 1.6, duration: 0.27)
                        .scaleEffect(x: 1, y: raised ? 1.08 : 1)
                        .offset(y: raised ? -6 : 0)
                        .animation(reduceMotion ? nil : .spring(response: 0.38, dampingFraction: 0.72), value: selected)
                }
            }
            .frame(width: proxy.size.width, height: proxy.size.height)
            .contentShape(Rectangle())
            .onContinuousHover { phase in
                switch phase {
                case .active(let point):
                    let index = Self.glyphs.indices.first { point.x < Self.edges[$0 + 1] * scale }
                    if hovered != index { hovered = index }
                case .ended:
                    hovered = nil
                }
            }
        }
        .aspectRatio(3.9, contentMode: .fit)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("Prism")
    }
}
