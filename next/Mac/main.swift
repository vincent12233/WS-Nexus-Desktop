import AppKit
import CryptoKit
import UniformTypeIdentifiers
import UserNotifications
import WebKit

@MainActor
final class Desktop: NSObject, NSApplicationDelegate, WKNavigationDelegate, WKUIDelegate,
                     WKScriptMessageHandler, WKDownloadDelegate, NSWindowDelegate, UNUserNotificationCenterDelegate {
    private let assets = Bundle.main.resourceURL!
    private lazy var document = assets.appendingPathComponent("WS-Nexus.html")
    private lazy var bridge = Bridge(executable: assets.appendingPathComponent("Bridge/Nexus.Bridge"))
    private var browser: WKWebView!
    private var window: NSWindow!
    private var loading = true
    private var ready = false
    private var quitting = false
    private var draining = false
    private var failed = false
    private var exports: [ObjectIdentifier: (file: URL, target: URL, replace: Bool)] = [:]
    private let exportTypes = ["csv","tsv","txt","json","vcf","xlsx","png","jpg","jpeg","webp","wav","mp3","pdf","wsbackup","wsnx"]
    private var statusItem: NSStatusItem?
    private var picker: NSSavePanel?
    private var unlocked = false
    private var demo = false
    private var mounted = false
    private var pendingActivation: String?
    private var noticeOrigin: String?
    private var permission = false
    private var generation = 0
    private var targets: [String: [String: Any]] = [:]
    private var announced = Set<String>()
    private let inputWorld = WKContentWorld.world(name: "app.wsnexus.input")
    private var recordClick: TimeInterval?
    private let avatar = AvatarWindow()
    private var card: NSPanel?
    private var cardText: NSTextView?
    private var cardCustomer: Int?
    private var cardEpoch = 0

    func applicationWillFinishLaunching(_ notification: Notification) {
        UNUserNotificationCenter.current().delegate = self
    }

    func applicationDidFinishLaunching(_ notification: Notification) {
        // Finder normally reuses the process. Avoid a second writer on an explicit second launch.
        let current = NSRunningApplication.current
        if let identifier = current.bundleIdentifier,
           let first = NSRunningApplication.runningApplications(withBundleIdentifier: identifier)
            .filter({ !$0.isTerminated })
            .min(by: {
                let a = $0.launchDate ?? .distantPast
                let b = $1.launchDate ?? .distantPast
                return a == b ? $0.processIdentifier < $1.processIdentifier : a < b
            }), first.processIdentifier != current.processIdentifier {
            first.unhide()
            first.activate(options: [.activateAllWindows])
            NSApp.terminate(nil)
            return
        }
        installMenu()
        avatar.reload = { [weak self] id in
            guard let self, self.unlocked, !self.failed, !self.quitting, self.browser.url == self.document else { return }
            self.browser.callAsyncJavaScript("""
                window.dispatchEvent(new CustomEvent('nexus-avatar-reload', {detail: {id}}));
                """, arguments: ["id": id], in: nil, in: .page) { _ in }
        }
        let config = WKWebViewConfiguration()
        config.userContentController.addUserScript(WKUserScript(
            source: """
                Object.defineProperty(window,'nexusAvatarWindow',{value:true});
                Object.defineProperty(window,'nexusBackupPicker',{value:true});
                """,
            injectionTime: .atDocumentStart, forMainFrameOnly: true))
        config.websiteDataStore = .nonPersistent()
        config.preferences.javaScriptCanOpenWindowsAutomatically = false
        config.userContentController.add(self, name: "nexus")
        // Keep the click witness out of reach of the page's JavaScript.
        config.userContentController.add(self, contentWorld: inputWorld, name: "inputIntent")
        config.userContentController.addUserScript(WKUserScript(source: """
            document.addEventListener('click', event => {
                if (!event.isTrusted) return;
                const button = event.composedPath().find(element =>
                    element instanceof HTMLButtonElement && !element.disabled);
                if (!button) return;
                const input = window.webkit.messageHandlers.inputIntent;
                if (button.dataset.nexusRecord === 'true') input.postMessage('microphone');
                if (button.hasAttribute('data-nexus-backup-folder')) input.postMessage('backup-folder');
            }, true);
            """, injectionTime: .atDocumentStart, forMainFrameOnly: true, in: inputWorld))
        browser = WKWebView(frame: .zero, configuration: config)
        browser.navigationDelegate = self
        browser.uiDelegate = self

        let screen = NSScreen.main?.visibleFrame.size ?? NSSize(width: 1360, height: 860)
        let size = NSSize(width: min(screen.width, 1440), height: min(screen.height - 32, 960))
        window = NSWindow(contentRect: NSRect(origin: .zero, size: size),
                          styleMask: [.titled, .closable, .miniaturizable, .resizable],
                          backing: .buffered, defer: false)
        window.title = "WS Nexus"
        window.delegate = self
        window.isReleasedWhenClosed = false
        window.contentMinSize = NSSize(width: 720, height: 480)
        window.contentView = browser
        window.center()
        window.makeKeyAndOrderFront(nil)
        NSApp.activate()
        browser.loadFileURL(document, allowingReadAccessTo: document)
    }

    @objc private func revealWindow() {
        guard !quitting, let window else { return }
        NSApp.unhide(nil)
        if window.isMiniaturized { window.deminiaturize(nil) }
        window.makeKeyAndOrderFront(nil)
        NSApp.activate()
    }

    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        revealWindow()
        return false
    }

    private func setTray(_ enabled: Bool) {
        if !enabled {
            if let item = statusItem { NSStatusBar.system.removeStatusItem(item) }
            statusItem = nil
        } else if statusItem == nil {
            let item = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
            item.button?.title = "WS Nexus"
            item.button?.toolTip = "单击打开工作区，右键选择退出"
            item.button?.target = self
            item.button?.action = #selector(statusClicked(_:))
            _ = item.button?.sendAction(on: [.leftMouseUp, .rightMouseUp])
            statusItem = item
        }
    }

    @objc private func statusClicked(_ sender: NSStatusBarButton) {
        guard let event = NSApp.currentEvent,
              event.type == .rightMouseUp || event.modifierFlags.contains(.control) else {
            revealWindow()
            return
        }
        let menu = NSMenu()
        menu.addItem(withTitle: "打开工作区", action: #selector(revealWindow), keyEquivalent: "").target = self
        menu.addItem(.separator())
        menu.addItem(withTitle: "完全退出", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q").target = NSApp
        menu.popUp(positioning: nil, at: .zero, in: sender)
    }

    func windowShouldClose(_ sender: NSWindow) -> Bool {
        if sender !== window { return true }
        clearWindows()
        if statusItem == nil || quitting || failed { return true }
        NSApp.hide(nil)
        return false
    }

    func applicationWillHide(_ notification: Notification) { clearWindows(); stopRecording() }
    func windowWillMiniaturize(_ notification: Notification) { clearWindows() }
    func windowWillClose(_ notification: Notification) {
        if let sender = notification.object as? NSWindow, sender === card { clearCard(closing: true) }
    }

    private func clearWindows() {
        avatar.clear()
        clearCard()
    }

    private func clearCard(closing: Bool = false, invalidate: Bool = true) {
        if invalidate { cardEpoch += 1 }
        cardCustomer = nil
        cardText?.string = ""
        cardText = nil
        card?.delegate = nil
        if !closing { card?.close() }
        card = nil
    }

    private func placeCard(_ panel: NSPanel) {
        guard let screen = window.screen ?? NSScreen.main else { return }
        let area = screen.visibleFrame.insetBy(dx: 12, dy: 12)
        let width = min(panel.frame.width, area.width)
        let height = min(panel.frame.height, area.height)
        panel.setFrame(NSRect(x: area.maxX - width, y: area.maxY - height, width: width, height: height), display: true)
    }

    func applicationDidChangeScreenParameters(_ notification: Notification) {
        if let card, card.isVisible, !NSScreen.screens.contains(where: { $0.visibleFrame.contains(card.frame) }) {
            placeCard(card)
        }
    }

    // An independent, movable view of the current session. Never issue another database request.
    private func updateCard(_ result: [String: Any]) {
        guard unlocked, window.isVisible, !window.isMiniaturized, !NSApp.isHidden else { clearCard(); return }
        guard let open = result["open"] as? Bool, let record = result["customer"] as? [String: Any],
              let id = record["id"] as? Int, id > 0 else { clearCard(invalidate: false); return }
        if card == nil {
            guard open else { return }
            let panel = NSPanel(contentRect: NSRect(x: 0, y: 0, width: 340, height: 510),
                styleMask: [.titled, .closable, .resizable, .utilityWindow], backing: .buffered, defer: false)
            panel.title = "客户资料 · WS Nexus"
            panel.isReleasedWhenClosed = false
            panel.isRestorable = false
            panel.isFloatingPanel = true
            panel.level = .floating
            panel.collectionBehavior = [.moveToActiveSpace, .fullScreenAuxiliary]
            panel.contentMinSize = NSSize(width: 240, height: 200)
            let area = NSTextView.scrollableTextView()
            guard let view = panel.contentView, let text = area.documentView as? NSTextView else { return }
            area.frame = NSRect(x: 0, y: 50, width: view.bounds.width, height: view.bounds.height - 50)
            area.autoresizingMask = [.width, .height]
            text.isEditable = false
            text.textContainerInset = NSSize(width: 15, height: 16)
            view.addSubview(area)
            let button = NSButton(title: "打开主档", target: self, action: #selector(openCardCustomer))
            button.frame = NSRect(x: 14, y: 9, width: 104, height: 32)
            view.addSubview(button)
            panel.delegate = self
            card = panel
            cardText = text
        }
        guard let card, let text = cardText else { return }
        let dark = result["dark"] as? Bool == true, berry = result["berry"] as? Bool == true
        card.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        let accent: NSColor = berry
            ? NSColor(srgbRed: dark ? 1 : 0.67, green: dark ? 0.68 : 0.15, blue: dark ? 0.79 : 0.35, alpha: 1)
            : NSColor(srgbRed: dark ? 0.67 : 0.21, green: dark ? 0.74 : 0.30, blue: dark ? 1 : 0.80, alpha: 1)
        let body = NSMutableAttributedString(string: "")
        func line(_ value: String, _ size: CGFloat, _ color: NSColor, _ weight: NSFont.Weight = .regular) {
            body.append(NSAttributedString(string: value + "\n", attributes: [
                .font: NSFont.systemFont(ofSize: size, weight: weight), .foregroundColor: color]))
        }
        line(record["name"] as? String ?? "客户", 21, accent, .semibold)
        line(record["phone"] as? String ?? "", 15, .secondaryLabelColor)
        for (key, label) in [("phase","阶段"),("rating","评级"),("owner","负责人"),("group","群组"),
                             ("city","城市"),("job","职业"),("years","投资年限"),("note","备注")] {
            line("\n" + label, 11, .secondaryLabelColor, .medium)
            let value = record[key] as? String ?? ""
            line(value.isEmpty ? "未填写" : value, 14, .labelColor)
        }
        text.textStorage?.setAttributedString(body)
        if id != cardCustomer { text.scrollToBeginningOfDocument(nil) }
        cardCustomer = id
        if open {
            placeCard(card)
            card.orderFront(nil)
        }
    }

    @objc private func openCardCustomer() {
        guard let id = cardCustomer, unlocked, !failed, !quitting, browser.url == document else { clearCard(); return }
        revealWindow()
        dispatchActivation(["customerId": id])
    }

    private func stopRecording() {
        recordClick = nil
        if let browser, browser.microphoneCaptureState != .none {
            browser.setMicrophoneCaptureState(.none) {}
        }
    }

    private func installMenu() {
        let menu = NSMenu()
        func submenu(_ title: String) -> NSMenu {
            let sub = NSMenu(title: title)
            let item = menu.addItem(withTitle: title, action: nil, keyEquivalent: "")
            item.submenu = sub
            return sub
        }
        let appMenu = submenu("WS Nexus")
        appMenu.addItem(withTitle: "退出 WS Nexus", action: #selector(NSApplication.terminate(_:)), keyEquivalent: "q")
        let edit = submenu("编辑")
        for (title, command, key) in [("撤销","undo:","z"), ("重做","redo:","Z"), ("剪切","cut:","x"),
                                      ("复制","copy:","c"), ("粘贴","paste:","v"), ("全选","selectAll:","a")] {
            edit.addItem(withTitle: title, action: Selector(command), keyEquivalent: key)
        }
        let windows = submenu("窗口")
        windows.addItem(withTitle: "最小化", action: #selector(NSWindow.performMiniaturize(_:)), keyEquivalent: "m")
        windows.addItem(withTitle: "关闭", action: #selector(NSWindow.performClose(_:)), keyEquivalent: "w")
        NSApp.mainMenu = menu
    }

    func webView(_ webView: WKWebView, decidePolicyFor action: WKNavigationAction) async -> WKNavigationActionPolicy {
        guard action.targetFrame?.isMainFrame == true, !quitting, !failed else { return .cancel }
        if loading && action.request.url == document {
            loading = false
            return .allow
        }
        if webView.url == document && action.sourceFrame.isMainFrame && action.request.url?.scheme == "blob" {
            return .download
        }
        return .cancel
    }

    func webView(_ webView: WKWebView, createWebViewWith configuration: WKWebViewConfiguration,
                 for navigationAction: WKNavigationAction, windowFeatures: WKWindowFeatures) -> WKWebView? { nil }

    func webView(_ webView: WKWebView, decideMediaCapturePermissionsFor origin: WKSecurityOrigin,
                 initiatedBy frame: WKFrameInfo, type: WKMediaCaptureType) async -> WKPermissionDecision {
        defer { recordClick = nil }
        guard type == .microphone, !failed, !quitting, ready, unlocked, !NSApp.isHidden,
              webView === browser, browser.url == document, origin.protocol == "file",
              frame.isMainFrame, frame.request.url == document, let click = recordClick,
              ProcessInfo.processInfo.systemUptime - click < 3 else { return .deny }
        return .prompt
    }

    func userContentController(_ controller: WKUserContentController, didReceive message: WKScriptMessage) {
        guard !failed, message.webView === browser, message.frameInfo.isMainFrame,
              message.frameInfo.request.url == document, browser.url == document else { return }
        if message.name == "inputIntent" {
            guard unlocked, !quitting, !NSApp.isHidden else { return }
            if message.body as? String == "microphone" {
                recordClick = ProcessInfo.processInfo.systemUptime
            } else if !demo, message.body as? String == "backup-folder" {
                chooseBackupFolder()
            }
            return
        }
        guard message.name == "nexus", !draining else { return }
        if quitting, message.body as? String == "nexus-drafts-queued" {
            finishQuit()
            return
        }
        guard let request = message.body as? [String: Any], let id = request["id"] as? Int else { return }
        let action = request["action"] as? String
        if let action, ["session.lock","session.unlock","session.create","session.demo","maintenance.restore","maintenance.reset"].contains(action) {
            cancelPicker()
            clearWindows()
        }
        let epoch = cardEpoch, photoEpoch = avatar.epoch
        let avatarArgs = action == "desk.avatar" ? request["args"] as? [String: Any] : nil
        bridge.send(request) { [weak self] json in
            guard let self, !quitting, !failed, browser.url == document else { return }
            guard let json else { fail(); return }
            if action == "desk.avatar" {
                if unlocked, avatar.epoch == photoEpoch,
                   let args = avatarArgs,
                   let reply = try? JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any],
                   let result = reply["result"] as? [String: Any] {
                    avatar.update(result, args: args, owner: window)
                } else if avatar.epoch == photoEpoch { avatar.clear() }
            } else if let action, action != "desk.popout" || epoch == cardEpoch { observe(action, json: json) }
            // Pass all data as arguments, never as executable source.
            browser.callAsyncJavaScript("""
                const response = JSON.parse(payload);
                if (response.id !== requestId) throw new Error("Unexpected response");
                window.nexusReply(response);
                """, arguments: ["payload": json, "requestId": id], in: nil, in: .page) { [weak self] result in
                    if case .failure = result { self?.fail() }
                }
        }
    }


    // Invalidate the old sheet before cancellation can run its completion callback.
    private func cancelPicker() {
        let previous = picker
        picker = nil
        previous?.cancel(nil)
    }

    private func chooseBackupFolder() {
        guard picker == nil, window.attachedSheet == nil else { return }
        let panel = NSOpenPanel()
        picker = panel
        panel.prompt = "选择备份目录"
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        panel.beginSheetModal(for: window) { [weak self] result in
            guard let self, self.picker === panel else { return }
            self.picker = nil
            guard result == .OK, let url = panel.url, url.isFileURL, self.unlocked, !self.quitting,
                  !self.failed, self.browser.url == self.document else { return }
            self.browser.callAsyncJavaScript("""
                window.dispatchEvent(new CustomEvent('nexus-backup-folder', {detail: path}));
                """, arguments: ["path": url.path], in: nil, in: .page) { _ in }
        }
    }

    // Read only successful results already returned over the ordered local bridge.
    // AppKit never needs a database password, session token or a second SQL connection.
    private func observe(_ action: String, json: String) {
        guard ["session.create","session.unlock","session.demo","session.lock",
               "maintenance.restore","maintenance.reset","desk.alerts","desk.version","desk.popout"].contains(action) else { return }
        guard let reply = try? JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any],
              let result = reply["result"] as? [String: Any] else { clearCard(); return }
        switch action {
        case "desk.popout": updateCard(result)
        case "session.create", "session.unlock", "session.demo":
            mounted = false
            unlocked = true
            demo = (result["demo"] as? Bool) != false
            if demo { pendingActivation = nil }
        case "maintenance.restore", "maintenance.reset":
            clearNotices()
        case "session.lock":
            unlocked = false
            mounted = false
            stopRecording()
            // Keep the user's tray preference while the locked workspace is receiving.
            if !NSApp.isHidden && (result["background"] as? Bool) != true { setTray(false) }
            clearNotices()
        case "desk.version":
            // The workbench asks for data_version once its navigation listeners are installed.
            mounted = unlocked
            activatePending()
        case "desk.alerts":
            setTray(unlocked && (result["tray"] as? Bool) == true)
            guard unlocked, !demo, result["notifications"] as? Bool == true,
                  let origin = result["origin"] as? String, origin.count == 32,
                  origin.allSatisfy({ $0.isHexDigit }) else {
                clearNotices()
                return
            }
            updateNotices(origin, result: result)
        default: break
        }
    }

    private func clearNotices() {
        generation += 1
        targets.removeAll()
        announced.removeAll()
        noticeOrigin = nil
        permission = false
        pendingActivation = nil
        guard !demo else { return }
        let center = UNUserNotificationCenter.current()
        center.removeAllPendingNotificationRequests()
        center.removeAllDeliveredNotifications()
    }

    private func updateNotices(_ origin: String, result: [String: Any]) {
        let prefix = "nexus.\(origin)."
        var current: [String: [String: Any]] = [:]
        for chat in result["chats"] as? [[String: Any]] ?? [] {
            guard let id = chat["threadId"] as? Int, id > 0,
                  let account = chat["account"] as? String, !account.isEmpty else { continue }
            // An old notification must not open a different account after a local restore.
            let digest = SHA256.hash(data: Data("\(origin)/\(account)/\(id)".utf8))
            current[prefix + "chat." + Data(digest.prefix(12)).base64EncodedString()] = ["threadId": id, "account": account]
        }
        for event in result["events"] as? [[String: Any]] ?? [] {
            guard let id = event["eventId"] as? Int, id > 0,
                  let group = event["groupId"] as? Int, group > 0 else { continue }
            current[prefix + "event.\(group).\(id)"] = ["eventId": id, "groupId": group]
        }
        if let day = result["dueDay"] as? String, (result["due"] as? Int ?? 0) > 0 {
            current[prefix + "due." + day] = ["dueDay": day]
        }
        let center = UNUserNotificationCenter.current()
        if noticeOrigin != origin {
            if noticeOrigin != nil { clearNotices() }
            noticeOrigin = origin
            targets = current
            // Baseline only at unlock. New arrivals during the permission prompt remain eligible.
            announced.formUnion(current.keys)
            let version = generation
            center.requestAuthorization(options: [.alert]) { [weak self] granted, _ in
                guard granted else { return }
                UNUserNotificationCenter.current().getDeliveredNotifications { delivered in
                    let existing = Set(delivered.map { $0.request.identifier })
                    DispatchQueue.main.async {
                        guard let self, !self.quitting, self.generation == version else { return }
                        self.permission = true
                        self.announced.formUnion(existing)
                        self.deliverNotices()
                    }
                }
            }
        } else {
            targets = current
            deliverNotices()
        }
        activatePending()
    }

    private func deliverNotices() {
        guard !failed, !quitting, unlocked, !demo, noticeOrigin != nil, permission else { return }
        let center = UNUserNotificationCenter.current()
        let stale = announced.subtracting(targets.keys)
        if !stale.isEmpty {
            center.removePendingNotificationRequests(withIdentifiers: Array(stale))
            center.removeDeliveredNotifications(withIdentifiers: Array(stale))
            announced.subtract(stale)
        }
        for (key, target) in targets where !announced.contains(key) {
            announced.insert(key)
            let content = UNMutableNotificationContent()
            content.title = "WS Nexus"
            // Neither the message nor the account, group or customer name leaves the web view.
            content.body = target["dueDay"] != nil ? "有到期跟进待处理" : (target["threadId"] != nil ? "有新的未读消息" : "有新的群组提醒")
            let version = generation
            let request = UNNotificationRequest(identifier: key, content: content, trigger: nil)
            center.add(request) { [weak self] error in
                DispatchQueue.main.async {
                    guard let self else { return }
                    if self.generation != version || self.targets[key] == nil {
                        UNUserNotificationCenter.current().removeDeliveredNotifications(withIdentifiers: [key])
                    } else if error != nil {
                        self.announced.remove(key)
                    }
                }
            }
        }
    }

    nonisolated func userNotificationCenter(_ center: UNUserNotificationCenter,
            didReceive response: UNNotificationResponse, withCompletionHandler completionHandler: @escaping () -> Void) {
        let key = response.notification.request.identifier
        let opened = response.actionIdentifier == UNNotificationDefaultActionIdentifier
        DispatchQueue.main.async { [weak self] in
            defer { completionHandler() }
            guard let self, opened, !self.failed, !self.quitting, key.hasPrefix("nexus.") else { return }
            self.revealWindow()
            self.pendingActivation = key
            self.activatePending()
        }
    }

    private func activatePending() {
        guard unlocked, mounted, ready, !demo, !quitting, !failed, noticeOrigin != nil,
              browser.url == document, let key = pendingActivation else { return }
        pendingActivation = nil
        // Cold-start clicks are replayed only after unlock and a fresh match to an unread target.
        guard let detail = targets[key] else { return }
        announced.insert(key)
        dispatchActivation(detail)
    }

    private func dispatchActivation(_ detail: [String: Any]) {
        browser.callAsyncJavaScript("""
            window.dispatchEvent(new CustomEvent('nexus-activate', {detail: target}));
            """, arguments: ["target": detail], in: nil, in: .page) { _ in }
    }

    private func accepted(_ panel: NSSavePanel) async -> Bool {
        guard picker == nil, window.attachedSheet == nil, !quitting, !failed else { return false }
        picker = panel
        let result = await panel.beginSheetModal(for: window)
        guard picker === panel else { return false }
        picker = nil
        return result == .OK && !quitting && !failed
    }

    func webView(_ webView: WKWebView, runOpenPanelWith parameters: WKOpenPanelParameters,
                 initiatedByFrame frame: WKFrameInfo) async -> [URL]? {
        guard frame.isMainFrame, webView.url == document, !quitting else { return nil }
        let panel = NSOpenPanel()
        panel.allowedContentTypes = (exportTypes + ["xls","xlsm","xlsb","zip","gif","wsphone","vcard","sqlite","sqlite3","db"])
            .compactMap { UTType(filenameExtension: $0, conformingTo: .data) }
        panel.allowsMultipleSelection = parameters.allowsMultipleSelection
        panel.canChooseDirectories = false
        return await accepted(panel) ? panel.urls : nil
    }

    func webView(_ webView: WKWebView, navigationAction: WKNavigationAction, didBecome download: WKDownload) {
        download.delegate = self
    }

    func download(_ download: WKDownload, decideDestinationUsing response: URLResponse,
                  suggestedFilename: String) async -> URL? {
        let name = (suggestedFilename as NSString).lastPathComponent
        let ext = (name as NSString).pathExtension.lowercased()
        guard unlocked, !quitting, browser.url == document, exportTypes.contains(ext),
              let type = UTType(filenameExtension: ext, conformingTo: .data) else { return nil }
        let panel = NSSavePanel()
        panel.nameFieldStringValue = name
        panel.allowedContentTypes = [type]
        guard await accepted(panel), unlocked, let target = panel.url,
              target.pathExtension.lowercased() == ext else { return nil }
        // WKDownload requires a new path. Never truncate the user's existing file on failure.
        let files = FileManager.default
        do {
            let dir = try files.url(for: .itemReplacementDirectory, in: .userDomainMask,
                                    appropriateFor: target, create: true)
            let file = dir.appendingPathComponent("export." + ext)
            exports[ObjectIdentifier(download)] = (file, target, files.fileExists(atPath: target.path))
            window.title = "WS Nexus · 正在导出"
            return file
        } catch {
            window.title = "WS Nexus · 保存失败，请更换目录"
            return nil
        }
    }

    func downloadDidFinish(_ download: WKDownload) {
        guard let job = exports.removeValue(forKey: ObjectIdentifier(download)) else { return }
        let files = FileManager.default
        defer { try? files.removeItem(at: job.file.deletingLastPathComponent()) }
        do {
            if job.replace {
                _ = try files.replaceItemAt(job.target, withItemAt: job.file)
            } else {
                try files.moveItem(at: job.file, to: job.target)
            }
            window.title = "WS Nexus · 已导出"
        } catch {
            window.title = "WS Nexus · 导出失败，请重试"
        }
    }

    func download(_ download: WKDownload, didFailWithError error: Error, resumeData: Data?) {
        if let job = exports.removeValue(forKey: ObjectIdentifier(download)) {
            try? FileManager.default.removeItem(at: job.file.deletingLastPathComponent())
            window.title = "WS Nexus · 导出中断，请重试"
        }
    }

    private func fail() {
        guard !failed, !quitting else { return }
        failed = true
        cancelPicker()
        clearWindows()
        stopRecording()
        revealWindow()
        let alert = NSAlert()
        alert.messageText = "本地工作区连接中断"
        alert.informativeText = "请检查桌面程序和 .NET 运行环境，重启后核对最后一次操作。"
        alert.addButton(withTitle: "退出")
        alert.beginSheetModal(for: window) { _ in NSApp.terminate(nil) }
    }

    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        ready = true
        activatePending()
    }
    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) { fail() }
    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        if !ready && (error as NSError).code != NSURLErrorCancelled { fail() }
    }
    func applicationShouldTerminateAfterLastWindowClosed(_ sender: NSApplication) -> Bool { true }
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        guard browser != nil else { return .terminateNow }
        guard !quitting else { return .terminateLater }
        quitting = true
        cancelPicker()
        clearWindows()
        stopRecording()
        // The marker travels on the same queue as draft writes, unlike the evaluation callback.
        browser.evaluateJavaScript("""
            window.dispatchEvent(new Event('nexus-lock'));
            window.webkit.messageHandlers.nexus.postMessage('nexus-drafts-queued');
            """) { [weak self] _, error in
            if error != nil { self?.finishQuit() }
        }
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { [weak self] in self?.finishQuit() }
        return .terminateLater
    }

    private func finishQuit() {
        guard !draining else { return }
        draining = true
        browser.configuration.userContentController.removeScriptMessageHandler(forName: "nexus")
        browser.configuration.userContentController.removeScriptMessageHandler(forName: "inputIntent", contentWorld: inputWorld)
        bridge.finish {
            for job in self.exports.values {
                try? FileManager.default.removeItem(at: job.file.deletingLastPathComponent())
            }
            NSApp.reply(toApplicationShouldTerminate: true)
        }
    }
}

MainActor.assumeIsolated {
    let application = NSApplication.shared
    let desktop = Desktop()
    application.delegate = desktop
    application.setActivationPolicy(.regular)
    withExtendedLifetime(desktop) { application.run() }
}
