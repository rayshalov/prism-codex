import AppKit

let folder = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

func writeIcon(_ size: Int, name: String) throws {
    let image = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: size, pixelsHigh: size,
                                bitsPerSample: 8, samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
    let context = NSGraphicsContext(bitmapImageRep: image)!
    NSGraphicsContext.saveGraphicsState()
    NSGraphicsContext.current = context
    let cg = context.cgContext
    cg.scaleBy(x: CGFloat(size) / 512, y: CGFloat(size) / 512)
    let bounds = CGRect(x: 46, y: 46, width: 420, height: 420)
    let face = CGPath(roundedRect: bounds, cornerWidth: 96, cornerHeight: 96, transform: nil)
    let small = size == 16
    let orbitWidth: CGFloat = size <= 64 ? 14 : 9
    let paper = NSColor(srgbRed: 0.96, green: 0.95, blue: 0.91, alpha: 1)
    let coal = NSColor(srgbRed: 0.046, green: 0.045, blue: 0.042, alpha: 1)

    cg.saveGState()
    cg.setShadow(offset: CGSize(width: 0, height: -6), blur: 10,
                 color: NSColor.black.withAlphaComponent(0.35).cgColor)
    cg.setFillColor(coal.cgColor)
    cg.addPath(face)
    cg.fillPath()
    cg.restoreGState()

    cg.saveGState()
    cg.addPath(face)
    cg.clip()
    let sky = NSColor(srgbRed: 0.36, green: 0.39, blue: 0.39, alpha: 1)
    let skyGradient = NSGradient(starting: sky, ending: coal)!
    skyGradient.draw(from: CGPoint(x: 256, y: 466), to: CGPoint(x: 256, y: 226),
                     options: [.drawsBeforeStartingLocation, .drawsAfterEndingLocation])
    if size >= 128 {
        cg.setFillColor(NSColor.black.withAlphaComponent(0.28).cgColor)
        for row in 0..<62 {
            let y = CGFloat(row * 7 + 44)
            let radius = 0.55 + 1.35 * (y - 44) / 420
            for column in 0..<62 {
                let x = CGFloat(column * 7 + 44) + (row.isMultiple(of: 2) ? 0 : 3.5)
                cg.fillEllipse(in: CGRect(x: x - radius, y: y - radius, width: radius * 2, height: radius * 2))
            }
        }
    }
    cg.addPath(face)
    cg.setLineWidth(4)
    cg.setStrokeColor(NSColor.white.withAlphaComponent(0.19).cgColor)
    cg.strokePath()
    cg.restoreGState()

    // A tilted orbit passes behind the bowl and in front of the stem.
    func orbit(front: Bool, width: CGFloat, color: NSColor) {
        cg.saveGState()
        cg.translateBy(x: 256, y: 245)
        cg.rotate(by: .pi / 7)
        cg.scaleBy(x: 1, y: 0.29)
        cg.addArc(center: .zero, radius: 185, startAngle: front ? .pi : 0,
                  endAngle: front ? 2 * .pi : .pi, clockwise: false)
        cg.scaleBy(x: 1, y: 1 / 0.29)
        cg.setLineWidth(width)
        cg.setStrokeColor(color.cgColor)
        cg.strokePath()
        cg.restoreGState()
    }
    if !small { orbit(front: false, width: orbitWidth * 0.8, color: paper.withAlphaComponent(0.68)) }

    cg.saveGState()
    let tilt = CGAffineTransform(a: 1, b: 0, c: 0.13, d: 1, tx: -33, ty: 0)
    cg.concatenate(tilt)
    let letter = CGMutablePath()
    letter.move(to: CGPoint(x: 187, y: 123))
    letter.addLine(to: CGPoint(x: 187, y: 356))
    letter.addLine(to: CGPoint(x: 280, y: 356))
    letter.addCurve(to: CGPoint(x: 280, y: 236), control1: CGPoint(x: 371, y: 356),
                    control2: CGPoint(x: 371, y: 236))
    letter.addLine(to: CGPoint(x: 187, y: 236))
    cg.addPath(letter)
    cg.setLineWidth(60)
    cg.setStrokeColor(paper.cgColor)
    cg.strokePath()
    cg.restoreGState()

    if !small {
        cg.saveGState()
        cg.addPath(letter.copy(strokingWithWidth: 60, lineCap: .butt, lineJoin: .miter,
                               miterLimit: 10, transform: tilt))
        cg.clip()
        orbit(front: true, width: orbitWidth + 15, color: coal)
        cg.restoreGState()
        orbit(front: true, width: orbitWidth, color: paper)
    }
    context.flushGraphics()
    NSGraphicsContext.restoreGraphicsState()
    try image.representation(using: .png, properties: [:])!.write(to: folder.appendingPathComponent(name))
}

for size in [16, 32, 128, 256, 512] {
    try writeIcon(size, name: "icon_\(size)x\(size).png")
    try writeIcon(size * 2, name: "icon_\(size)x\(size)@2x.png")
}
