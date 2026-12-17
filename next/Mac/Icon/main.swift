import AppKit

// Render the three paths from Brand in ui/entry.jsx at each native Finder size.
let folder = URL(fileURLWithPath: CommandLine.arguments[1], isDirectory: true)
for size in [16, 32, 128, 256, 512] {
    for scale in 1...2 {
        let n = size * scale
        let canvas = CGContext(data: nil, width: n, height: n, bitsPerComponent: 8, bytesPerRow: 0,
                               space: CGColorSpace(name: CGColorSpace.sRGB)!,
                               bitmapInfo: CGImageAlphaInfo.premultipliedLast.rawValue)!
        canvas.translateBy(x: 0, y: CGFloat(n))
        canvas.scaleBy(x: CGFloat(n) / 48, y: -CGFloat(n) / 48)
        canvas.setFillColor(red: 22/255, green: 27/255, blue: 50/255, alpha: 1)
        canvas.addPath(CGPath(roundedRect: CGRect(x: 4, y: 4, width: 40, height: 40),
                              cornerWidth: 9, cornerHeight: 9, transform: nil))
        canvas.fillPath()
        canvas.translateBy(x: 8, y: 12)
        func stripe(_ x: CGFloat, _ top: CGFloat, _ r: CGFloat, _ g: CGFloat, _ b: CGFloat) {
            canvas.setFillColor(red: r/255, green: g/255, blue: b/255, alpha: 1)
            canvas.addLines(between: [CGPoint(x: x, y: 23), CGPoint(x: top, y: 1),
                                      CGPoint(x: top + 7, y: 1), CGPoint(x: x + 7, y: 23)])
            canvas.fillPath()
        }
        stripe(16, 25, 252, 121, 75)
        stripe(16, 9, 165, 173, 255)
        stripe(0, 9, 255, 255, 255)
        let bitmap = NSBitmapImageRep(cgImage: canvas.makeImage()!)
        let name = "icon_\(size)x\(size)" + (scale == 2 ? "@2x" : "") + ".png"
        try bitmap.representation(using: .png, properties: [:])!.write(to: folder.appendingPathComponent(name))
    }
}
