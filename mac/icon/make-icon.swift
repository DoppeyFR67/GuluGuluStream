// Draws the GuluGuluStream app icon and writes mac/AppIcon.icns (plus a 1024 px preview PNG).
// Run from the mac folder:  swift icon/make-icon.swift
import CoreGraphics
import Foundation
import ImageIO
import UniformTypeIdentifiers

func color(_ hex: UInt32, _ alpha: CGFloat = 1) -> CGColor {
    CGColor(srgbRed: CGFloat((hex >> 16) & 0xFF) / 255, green: CGFloat((hex >> 8) & 0xFF) / 255,
            blue: CGFloat(hex & 0xFF) / 255, alpha: alpha)
}

func gradient(_ colors: [CGColor], _ locations: [CGFloat]) -> CGGradient {
    CGGradient(colorsSpace: CGColorSpace(name: CGColorSpace.sRGB), colors: colors as CFArray, locations: locations)!
}

/// macOS-style rounded square ("squircle"): a superellipse with exponent 5.
func squircle(_ rect: CGRect) -> CGPath {
    let path = CGMutablePath()
    let n: CGFloat = 5, steps = 720
    let a = rect.width / 2, b = rect.height / 2
    for i in 0...steps {
        let t = CGFloat(i) / CGFloat(steps) * 2 * .pi
        let c = cos(t), s = sin(t)
        let x = rect.midX + a * (c < 0 ? -1 : 1) * pow(abs(c), 2 / n)
        let y = rect.midY + b * (s < 0 ? -1 : 1) * pow(abs(s), 2 / n)
        i == 0 ? path.move(to: CGPoint(x: x, y: y)) : path.addLine(to: CGPoint(x: x, y: y))
    }
    path.closeSubpath()
    return path
}

func drawIcon(_ ctx: CGContext) {
    let size: CGFloat = 1024
    // Apple's icon grid: the tile is 824 px inside the 1024 canvas.
    let tile = CGRect(x: 100, y: 100, width: 824, height: 824)
    let shape = squircle(tile)

    // Soft drop shadow under the tile.
    ctx.saveGState()
    ctx.setShadow(offset: CGSize(width: 0, height: -12), blur: 28, color: color(0x000000, 0.45))
    ctx.addPath(shape)
    ctx.setFillColor(color(0x0B0B1E))
    ctx.fillPath()
    ctx.restoreGState()

    // Background: deep night blue to indigo, with a violet glow behind the waveform.
    ctx.saveGState()
    ctx.addPath(shape)
    ctx.clip()
    ctx.drawLinearGradient(gradient([color(0x241A5C), color(0x120E33), color(0x070818)], [0, 0.55, 1]),
                           start: CGPoint(x: 0, y: size - 100), end: CGPoint(x: 0, y: 100), options: [])
    ctx.drawRadialGradient(gradient([color(0x7C3AED, 0.55), color(0x7C3AED, 0)], [0, 1]),
                           startCenter: CGPoint(x: 512, y: 500), startRadius: 0,
                           endCenter: CGPoint(x: 512, y: 500), endRadius: 430, options: [])

    // A faint "stream": two flowing sine ribbons across the tile, behind the bars.
    for (amplitude, phase, alpha, width) in [(CGFloat(70), CGFloat(0), CGFloat(0.22), CGFloat(10)),
                                             (CGFloat(48), CGFloat(1.9), CGFloat(0.14), CGFloat(6))] {
        let wave = CGMutablePath()
        for i in 0...200 {
            let x = tile.minX - 20 + (tile.width + 40) * CGFloat(i) / 200
            let y = 500 + amplitude * sin((x - tile.minX) / tile.width * 2.6 * .pi + phase)
            i == 0 ? wave.move(to: CGPoint(x: x, y: y)) : wave.addLine(to: CGPoint(x: x, y: y))
        }
        ctx.saveGState()
        ctx.addPath(wave)
        ctx.setLineWidth(width)
        ctx.setLineCap(.round)
        ctx.replacePathWithStrokedPath()
        ctx.clip()
        ctx.drawLinearGradient(gradient([color(0x22D3EE, alpha), color(0xF472B6, alpha)], [0, 1]),
                               start: CGPoint(x: tile.minX, y: 0), end: CGPoint(x: tile.maxX, y: 0), options: [])
        ctx.restoreGState()
    }

    // Glass highlight on the upper half.
    ctx.drawLinearGradient(gradient([color(0xFFFFFF, 0.10), color(0xFFFFFF, 0)], [0, 1]),
                           start: CGPoint(x: 0, y: tile.maxY), end: CGPoint(x: 0, y: tile.midY + 60), options: [])
    ctx.restoreGState()

    // Hairline rim.
    ctx.saveGState()
    ctx.addPath(shape)
    ctx.setStrokeColor(color(0xFFFFFF, 0.10))
    ctx.setLineWidth(3)
    ctx.strokePath()
    ctx.restoreGState()

    // The waveform: seven rounded bars, cyan to pink, glowing.
    let heights: [CGFloat] = [0.30, 0.56, 0.84, 1.0, 0.72, 0.48, 0.26]
    let barWidth: CGFloat = 62, gap: CGFloat = 30, maxHeight: CGFloat = 470
    let total = CGFloat(heights.count) * barWidth + CGFloat(heights.count - 1) * gap
    let bars = CGMutablePath()
    for (i, h) in heights.enumerated() {
        let x = 512 - total / 2 + CGFloat(i) * (barWidth + gap)
        let height = maxHeight * h
        bars.addRoundedRect(in: CGRect(x: x, y: 500 - height / 2, width: barWidth, height: height),
                            cornerWidth: barWidth / 2, cornerHeight: barWidth / 2)
    }
    // Outer glow (two passes: wide and soft, then tight).
    for (blur, glow) in [(CGFloat(70), color(0xC084FC, 0.85)), (CGFloat(22), color(0x67E8F9, 0.6))] {
        ctx.saveGState()
        ctx.setShadow(offset: .zero, blur: blur, color: glow)
        ctx.addPath(bars)
        ctx.setFillColor(color(0x8B5CF6))
        ctx.fillPath()
        ctx.restoreGState()
    }
    // Gradient fill.
    ctx.saveGState()
    ctx.addPath(bars)
    ctx.clip()
    let left = 512 - total / 2, right = 512 + total / 2
    ctx.drawLinearGradient(gradient([color(0x22D3EE), color(0xA78BFA), color(0xF472B6)], [0, 0.5, 1]),
                           start: CGPoint(x: left, y: 0), end: CGPoint(x: right, y: 0), options: [])
    // A light sheen on the top of each bar.
    ctx.drawLinearGradient(gradient([color(0xFFFFFF, 0.35), color(0xFFFFFF, 0)], [0, 1]),
                           start: CGPoint(x: 0, y: 500 + maxHeight / 2), end: CGPoint(x: 0, y: 500), options: [])
    ctx.restoreGState()
}

func render(_ pixels: Int) -> CGImage {
    let ctx = CGContext(data: nil, width: pixels, height: pixels, bitsPerComponent: 8, bytesPerRow: 0,
                        space: CGColorSpace(name: CGColorSpace.sRGB)!,
                        bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
    ctx.interpolationQuality = .high
    ctx.scaleBy(x: CGFloat(pixels) / 1024, y: CGFloat(pixels) / 1024)
    drawIcon(ctx)
    return ctx.makeImage()!
}

func writePNG(_ image: CGImage, to url: URL) {
    let dest = CGImageDestinationCreateWithURL(url as CFURL, UTType.png.identifier as CFString, 1, nil)!
    CGImageDestinationAddImage(dest, image, nil)
    precondition(CGImageDestinationFinalize(dest), "could not write \(url.path)")
}

let fm = FileManager.default
let iconset = URL(fileURLWithPath: NSTemporaryDirectory()).appendingPathComponent("AppIcon.iconset")
try? fm.removeItem(at: iconset)
try fm.createDirectory(at: iconset, withIntermediateDirectories: true)
for base in [16, 32, 128, 256, 512] {
    writePNG(render(base), to: iconset.appendingPathComponent("icon_\(base)x\(base).png"))
    writePNG(render(base * 2), to: iconset.appendingPathComponent("icon_\(base)x\(base)@2x.png"))
}
writePNG(render(1024), to: URL(fileURLWithPath: "icon/preview.png"))

let iconutil = Process()
iconutil.executableURL = URL(fileURLWithPath: "/usr/bin/iconutil")
iconutil.arguments = ["-c", "icns", iconset.path, "-o", "AppIcon.icns"]
try iconutil.run()
iconutil.waitUntilExit()
precondition(iconutil.terminationStatus == 0, "iconutil failed")
try? fm.removeItem(at: iconset)
print("wrote AppIcon.icns and icon/preview.png")
