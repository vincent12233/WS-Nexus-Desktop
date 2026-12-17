import AppKit
import ImageIO

@MainActor
final class AvatarWindow: NSObject, NSWindowDelegate {
    private var panel: NSWindow?
    private let canvas = AvatarCanvas()
    private var customer = 0
    private(set) var epoch = 0
    var reload: ((Int) -> Void)?

    func clear() {
        epoch += 1
        customer = 0
        canvas.image = nil
        canvas.removeFromSuperview()
        canvas.ratio.removeFromSuperview()
        panel?.delegate = nil
        panel?.contentView = nil
        panel?.close()
        panel = nil
    }

    func windowWillClose(_ notification: Notification) {
        panel?.delegate = nil
        panel = nil
        clear()
    }

    func update(_ result: [String: Any], args: [String: Any], owner: NSWindow) {
        let refresh = args["reload"] as? Bool == true
        if refresh && args["id"] as? Int != customer { return }
        guard owner.isVisible, !owner.isMiniaturized, !NSApp.isHidden,
              let record = result["customer"] as? [String: Any],
              let id = record["id"] as? Int, id > 0, id == args["id"] as? Int,
              let url = record["avatarData"] as? String, let comma = url.firstIndex(of: ",") else {
            clear()
            return
        }
        guard let bytes = Data(base64Encoded: String(url[url.index(after: comma)...])),
              canvas.load(bytes) else {
            clear()
            owner.title = "WS Nexus · 头像无法打开，请检查图片格式"
            return
        }
        customer = id
        if panel == nil { panel = makePanel() }
        guard let panel, !refresh else { return }
        if !panel.styleMask.contains(.fullScreen), let area = (owner.screen ?? NSScreen.main)?.visibleFrame {
            let w = min(area.width,780), h = min(area.height,680)
            panel.setFrame(NSRect(x: area.midX-w/2, y: area.midY-h/2, width: w, height: h), display: true)
        }
        if panel.isMiniaturized { panel.deminiaturize(nil) }
        panel.makeKeyAndOrderFront(nil)
    }

    private func makePanel() -> NSWindow {
        let view = NSView(frame: NSRect(x: 0, y: 0, width: 780, height: 660))
        let child = NSWindow(contentRect: view.frame, styleMask: [.titled,.closable,.resizable,.miniaturizable],
                             backing: .buffered, defer: false)
        child.title = "WS Nexus · 客户头像"
        child.isReleasedWhenClosed = false
        child.isRestorable = false
        child.collectionBehavior = [.fullScreenPrimary]
        child.contentMinSize = NSSize(width: 550, height: 240)
        child.appearance = NSAppearance(named: .darkAqua)
        child.contentView = view
        child.delegate = self
        canvas.frame = NSRect(x: 0, y: 50, width: view.bounds.width, height: view.bounds.height - 50)
        canvas.autoresizingMask = [.width,.height]
        view.addSubview(canvas)
        let tools = NSStackView()
        tools.orientation = .horizontal
        tools.spacing = 6
        for (tag,title) in ["适配","原图","缩小","放大","重载","切换全屏"].enumerated() {
            let button = NSButton(title: title, target: self, action: #selector(command(_:)))
            button.tag = tag
            tools.addArrangedSubview(button)
            if tag == 2 { tools.addArrangedSubview(canvas.ratio) }
        }
        tools.translatesAutoresizingMaskIntoConstraints = false
        view.addSubview(tools)
        tools.centerXAnchor.constraint(equalTo: view.centerXAnchor).isActive = true
        tools.centerYAnchor.constraint(equalTo: view.bottomAnchor, constant: -25).isActive = true
        return child
    }

    @objc private func command(_ sender: NSButton) {
        switch sender.tag {
        case 0: canvas.reset(fit: true)
        case 1: canvas.reset(fit: false)
        case 2: canvas.zoom(0.8)
        case 3: canvas.zoom(1.25)
        case 4: reload?(customer)
        default: panel?.toggleFullScreen(nil)
        }
    }
}

@MainActor
private final class AvatarCanvas: NSView {
    let ratio = NSTextField(labelWithString: "")
    var image: NSImage?
    private var pixels = NSSize.zero
    private var fit = true
    private var scale: CGFloat = 1
    private var offset = NSPoint.zero
    private var start = NSPoint.zero

    func load(_ data: Data) -> Bool {
        guard let source = CGImageSourceCreateWithData(data as CFData, nil),
              let properties = CGImageSourceCopyPropertiesAtIndex(source,0,nil) as? [CFString: Any],
              let w = properties[kCGImagePropertyPixelWidth] as? Int,
              let h = properties[kCGImagePropertyPixelHeight] as? Int, min(w,h) > 0 else { return false }
        let options: [CFString: Any] = [kCGImageSourceCreateThumbnailFromImageAlways: true,
              kCGImageSourceCreateThumbnailWithTransform: true, kCGImageSourceThumbnailMaxPixelSize: min(6144,max(w,h))]
        guard let bitmap = CGImageSourceCreateThumbnailAtIndex(source,0,options as CFDictionary) else { return false }
        let rotated = (properties[kCGImagePropertyOrientation] as? Int ?? 1) >= 5
        pixels = NSSize(width: CGFloat(rotated ? h : w), height: CGFloat(rotated ? w : h))
        image = NSImage(cgImage: bitmap, size: pixels)
        reset(fit: true)
        return true
    }

    func reset(fit: Bool) {
        self.fit = fit
        scale = 1
        offset = .zero
        needsDisplay = true
    }

    func zoom(_ factor: CGFloat) {
        fit = false
        let next = min(max(scale * factor, min(scale,0.02)), max(scale,32))
        offset.x *= next / scale
        offset.y *= next / scale
        scale = next
        needsDisplay = true
    }

    override func draw(_ dirtyRect: NSRect) {
        NSColor(srgbRed: 0.09, green: 0.10, blue: 0.16, alpha: 1).setFill()
        bounds.fill()
        guard let image, bounds.width > 0, bounds.height > 0 else { return }
        let dpi = window?.backingScaleFactor ?? 1
        if fit { scale = min(bounds.width/pixels.width, bounds.height/pixels.height) * dpi }
        let w = pixels.width * scale / dpi, h = pixels.height * scale / dpi
        let dx = max(0,(w-bounds.width)/2), dy = max(0,(h-bounds.height)/2)
        offset.x = min(dx,max(-dx,offset.x))
        offset.y = min(dy,max(-dy,offset.y))
        let rect = NSRect(x: bounds.midX-w/2+offset.x, y: bounds.midY-h/2+offset.y, width: w, height: h)
        NSBezierPath(rect: bounds).addClip()
        image.draw(in: rect)
        let value = String(format: "%.1f%%", scale * 100)
        if ratio.stringValue != value { ratio.stringValue = value }
    }

    override func setFrameSize(_ newSize: NSSize) {
        super.setFrameSize(newSize)
        needsDisplay = true
    }
    override func viewDidChangeBackingProperties() { needsDisplay = true }
    override func magnify(with event: NSEvent) { zoom(1 + event.magnification) }
    override func scrollWheel(with event: NSEvent) { zoom(event.scrollingDeltaY > 0 ? 1.1 : 1/1.1) }
    override func mouseDown(with event: NSEvent) {
        start = convert(event.locationInWindow, from: nil)
        if event.clickCount == 2 { reset(fit: !fit) }
    }
    override func mouseDragged(with event: NSEvent) {
        let point = convert(event.locationInWindow, from: nil)
        offset.x += point.x - start.x
        offset.y += point.y - start.y
        start = point
        needsDisplay = true
    }
}
