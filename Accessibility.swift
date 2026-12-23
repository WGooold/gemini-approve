import Foundation
import AppKit
import ApplicationServices

/// 单次节点读取超过这个秒数就打印出来，用于定位卡住 AX 的元素。
var slowThreshold = 0.0
/// 打印派生动作被拒的具体原因（--verbose 时开）。
var dispatchTrace = false

private func staleReason(_ why: String) -> AXDispatch {
    if dispatchTrace { print("  [stale] \(why)") }
    return .stale
}

let geminiBundleID = "com.google.GeminiMacOS"
func geminiApps() -> [NSRunningApplication] {
    NSRunningApplication.runningApplications(withBundleIdentifier: geminiBundleID).filter { !$0.isTerminated }
}

func readAX(_ element: AXUIElement, _ name: String) -> (AXError, CFTypeRef?) {
    var value: CFTypeRef?
    let status = AXUIElementCopyAttributeValue(element, name as CFString, &value)
    return (status, value)
}

private func axElement(_ value: CFTypeRef?) -> AXUIElement? {
    guard let value, CFGetTypeID(value) == AXUIElementGetTypeID() else { return nil }
    return (value as! AXUIElement)
}

private func frame(_ position: CFTypeRef?, _ size: CFTypeRef?) -> CGRect? {
    guard let position, let size, CFGetTypeID(position) == AXValueGetTypeID(), CFGetTypeID(size) == AXValueGetTypeID() else { return nil }
    var origin = CGPoint.zero
    var extent = CGSize.zero
    guard AXValueGetValue(position as! AXValue, .cgPoint, &origin), AXValueGetValue(size as! AXValue, .cgSize, &extent),
          origin.x.isFinite, origin.y.isFinite, extent.width.isFinite, extent.height.isFinite,
          extent.width > 0, extent.height > 0 else { return nil }
    return CGRect(origin: origin, size: extent)
}

/// 重读时只要求"这张卡里还有同名允许按钮"，不再要求正文逐字一致：
/// 卡片会因为流式输出而改写，逐字比对会把正常按压全部判成过期。
private func hasApprovalButton(_ node: InterfaceNode, label: String) -> Bool {
    if node.role == "AXButton", node.id == "tab_stop_" + label { return true }
    return node.children.contains { hasApprovalButton($0, label: label) }
}

private let axAttributes = ["AXRole", "AXIdentifier", "AXTitle", "AXDescription", "AXValue", "AXChildren",
                            "AXSelected", "AXEnabled", "AXFocused", "AXPosition", "AXSize", "AXVerticalScrollBar",
                            "AXHorizontalScrollBar"]

private struct AXNodeRead {
    let values: [CFTypeRef]
    let problems: [String]
    var reliable: Bool { problems.isEmpty }
    subscript(index: Int) -> CFTypeRef? {
        guard values.indices.contains(index) else { return nil }
        let value = values[index]
        return CFGetTypeID(value) == AXValueGetTypeID() && AXValueGetType(value as! AXValue) == .axError ? nil : value
    }

    init(_ element: AXUIElement) {
        var result: CFArray?
        let status = AXUIElementCopyMultipleAttributeValues(element, axAttributes as CFArray, [], &result)
        values = result as? [CFTypeRef] ?? []
        if status != .success || values.count != axAttributes.count {
            problems = ["batch:\(status.rawValue)"]
        } else {
            let role = values[0] as? String ?? "unknown"
            problems = values.enumerated().compactMap { index, value in
                guard CFGetTypeID(value) == AXValueGetTypeID(), AXValueGetType(value as! AXValue) == .axError else { return nil }
                var raw: AXError = .failure
                guard AXValueGetValue(value as! AXValue, .axError, &raw) else { return "invalid-ax-error" }
                if raw == .noValue || raw == .attributeUnsupported || raw == .notImplemented { return nil }
                // Gemini reports generic failure (not "unsupported") for these
                // two optional text-area fields. AXValue still supplies the text.
                if raw == .failure, role == "AXTextArea", index == 1 || index == 3 { return nil }
                // AXIdentifier 只是元数据：读不到等于"这个元素没有 id"，不影响结构判断。
                // Gemini 会对某些 AXGroup 返回 kAXErrorFailure(-25200)，若当成结构损坏，
                // 整个窗口会被判为不可读，确认卡永远不会被按。
                if index == 1 { return nil }
                return "\(role).\(axAttributes[index]):\(raw.rawValue)"
            }
        }
    }

    var role: String { self[0] as? String ?? "" }
    var identifier: String { self[1] as? String ?? "" }
    var text: [String] { [self[2], self[3]].compactMap { $0 as? String } }
    var value: String? { self[4] as? String }
    var children: [AXUIElement] { self[5] as? [AXUIElement] ?? [] }
    var selected: Bool { self[6] as? Bool == true }
    var enabled: Bool { self[7] as? Bool == true }
    var focused: Bool { self[8] as? Bool == true }
    var rect: CGRect? { frame(self[9], self[10]) }
}

private struct TreeReader {
    private struct ViewportPart {
        let rect: CGRect?
        let bars: [CFTypeRef]
    }

    var elements: [AXUIElement] = []
    var clips: [Int: [AXUIElement]] = [:]
    var issues = Set<String>()
    var reliable: Bool { issues.isEmpty }
    private var viewportParts: [Int: ViewportPart] = [:]
    let maxDepth: Int
    let deadline: Double
    var includeDecorations = false
    var measureViewport = false

    private mutating func withinBudget(_ depth: Int) -> Bool {
        if depth > maxDepth { issues.insert("tree-depth-limit"); return false }
        if elements.count >= 2500 { issues.insert("tree-node-limit"); return false }
        if uptime() >= deadline { issues.insert("tree-time-limit"); return false }
        return true
    }

    mutating func read(_ element: AXUIElement, depth: Int = 0, clip: CGRect? = nil,
                       clippingAncestors: [AXUIElement] = [], inTranscript: Bool = false) -> InterfaceNode? {
        guard withinBudget(depth) else { return nil }
        let started = uptime()
        let info = AXNodeRead(element)
        let spent = uptime() - started
        if slowThreshold > 0, spent > slowThreshold {
            print("  [slow] \(String(format: "%.2f", spent))s depth=\(depth) role=\(info.role) id=\(info.identifier) problems=\(info.problems)")
        }
        issues.formUnion(info.problems)
        if info.role.isEmpty { issues.insert("role-missing") }
        let key = elements.count
        elements.append(element)
        if info.role == "AXButton" { clips[key] = clippingAncestors }
        let rect = info.rect
        let visible = rect.map { box in clip.map { $0.intersects(box) } ?? false } ?? false
        var node = InterfaceNode(key: key, role: info.role, id: info.identifier, text: info.text,
                                 value: info.value, selected: info.selected,
                                 actionable: visible && info.enabled, focused: info.focused)
        let clipsChildren = info.role == "AXWindow" || info.role == "AXScrollArea"
        let nextClip = clipsChildren ? rect.map { bounds in clip.map { $0.intersection(bounds) } ?? bounds } : clip
        let nextAncestors = clipsChildren ? clippingAncestors + [element] : clippingAncestors
        if measureViewport && clipsChildren {
            viewportParts[key] = ViewportPart(rect: rect, bars: [info[11], info[12]].compactMap { $0 })
        }
        // The model doesn't consume descendants of identified action buttons or
        // sidebar buttons. A diagnostic dump can still request the raw tree.
        if !includeDecorations && info.role == "AXButton",
           info.identifier.hasPrefix("tab_stop_") || info.identifier.hasPrefix(InterfaceModel.sidebarPrefix) { return node }
        // 判断这一层是不是"会话正文"：滚动区且子节点里没有边栏大纲。
        let isSidebar = info.role == "AXScrollArea" && info.children.contains { readAX($0, "AXRole").1 as? String == "AXOutline" }
        let entersTranscript = !inTranscript && info.role == "AXScrollArea" && !isSidebar
        let transcript = inTranscript || entersTranscript
        // 会话记录只会往后追加，最新一轮（确认卡在这里）在子节点末尾。Gemini 对每个
        // 消息组要 0.2~0.5 秒，正序读常常在到达它之前就超时，所以正文一律倒序：
        // 先读最新内容，读到带确认按钮的那一枝就停下，不再读更老的消息。
        let ordered = transcript ? Array(info.children.reversed()) : info.children
        for child in ordered {
            guard withinBudget(depth + 1) else { break }
            if let result = read(child, depth: depth + 1, clip: nextClip, clippingAncestors: nextAncestors,
                                 inTranscript: transcript) {
                node.children.append(result)
                // 只在"消息"这一层停止：卡片所在的那一轮要整条读完，
                // 否则会漏掉同组的拒绝按钮，整张卡就判定不出可批准项。
                if entersTranscript, result.hasApproval { break }
            }
        }
        return node
    }

    func viewport(of tree: InterfaceNode) -> [Double]? {
        var values: [Double] = []
        func append(_ node: InterfaceNode) -> Bool {
            // Use roles from the captured tree instead of a second round of AX
            // calls for every direct child of each scroll area.
            if node.role == "AXRow" { return true }
            if node.role == "AXScrollArea", node.children.contains(where: { $0.role == "AXOutline" }) { return true }
            if let part = viewportParts[node.key] {
                guard let rect = part.rect else { return false }
                values += [rect.minX, rect.minY, rect.width, rect.height]
                for raw in part.bars {
                    guard uptime() < deadline, let bar = axElement(raw), let number = readAX(bar, "AXValue").1 as? NSNumber,
                          number.doubleValue.isFinite else { return false }
                    values.append((number.doubleValue * 10_000).rounded() / 10_000)
                }
            }
            return node.children.allSatisfy(append)
        }
        return reliable && append(tree) && !values.isEmpty ? values : nil
    }

}

private struct CapturedWindow {
    let interpreted: InterpretedWindow
    let elements: [AXUIElement]
    let clips: [Int: [AXUIElement]]

    func selectionIs(_ scope: Scope) -> Bool {
        guard interpreted.view.scope == scope, let key = interpreted.selectionKey,
              let proof = interpreted.selectionProofKey else { return false }
        guard readAX(elements[key], "AXIdentifier").1 as? String == scope.conversation else { return false }
        if let outline = interpreted.selectionOutlineKey, let row = interpreted.selectionRowKey {
            let (status, value) = readAX(elements[outline], "AXSelectedRows")
            switch status {
            case .success:
                guard let selected = value as? [AXUIElement], selected.count == 1 else { return false }
                return CFEqual(selected[0], elements[row])
            case .attributeUnsupported, .notImplemented: break
            default: return false
            }
        }
        return readAX(elements[proof], "AXSelected").1 as? Bool == true
    }

    func composerIsEmpty() -> Bool {
        guard let key = interpreted.composerKey else { return false }
        let info = AXNodeRead(elements[key])
        return info.reliable && info.role == "AXTextArea" && info.value == "" && !info.focused
    }

    func actionable(_ key: Int, info: AXNodeRead) -> Bool {
        guard info.reliable, info.role == "AXButton", info.enabled, let button = info.rect,
              let parents = clips[key], !parents.isEmpty else { return false }
        var visible = button
        for parent in parents {
            guard let bounds = frame(readAX(parent, "AXPosition").1, readAX(parent, "AXSize").1) else { return false }
            visible = visible.intersection(bounds)
            if visible.isEmpty { return false }
        }
        return true
    }
}

func uptime() -> Double { ProcessInfo.processInfo.systemUptime }

enum AXDispatch {
    case stale
    case rejected(AXError)
    case attempted(AXError)
}

final class AccessibilitySession {
    let application: NSRunningApplication
    let root: AXUIElement
    private let policy: LabelPolicy
    private let depth: Int
    private var windows: [(id: Int, el: AXUIElement)] = []
    private var nextID = 1
    private var scanOrder = WindowScanOrder()
    private var captures: [Int: CapturedWindow] = [:]
    /// 空闲时复用上一次完整观察：这里一次快照要 5 秒（Gemini 对消息组
    /// 每问一次 AXChildren 要 0.2~0.5 秒），每 3 秒重读一次等于把 AX 拖死。
    /// 任何 AX 通知都会作废缓存，所以界面真的变了会立刻重读。
    private var cachedObservation: (at: Double, views: [WindowView], captures: [Int: CapturedWindow], issues: Set<String>)?
    private var lastFullObservation: Double = 0
    func invalidateObservation() { cachedObservation = nil }
    private var presentations: [(id: Int, window: Int, el: AXUIElement, seen: Double)] = []
    private var nextPresentation = 1
    private var observer: AXObserver?
    var onChange: (() -> Void)?
    var observing: Bool { observer != nil }
    private(set) var readIssues = Set<String>()

    init(application: NSRunningApplication, policy: LabelPolicy, depth: Int) {
        self.application = application
        self.policy = policy
        self.depth = depth
        root = AXUIElementCreateApplication(application.processIdentifier)
        AXUIElementSetMessagingTimeout(root, 1.0)
    }

    func observe() {
        var created: AXObserver?
        let status = AXObserverCreate(application.processIdentifier, { _, _, _, pointer in
            guard let pointer else { return }
            Unmanaged<AccessibilitySession>.fromOpaque(pointer).takeUnretainedValue().onChange?()
        }, &created)
        guard status == .success, let created else { return }
        observer = created
        subscribe(root, notifications: ["AXWindowCreated", "AXFocusedWindowChanged", "AXFocusedUIElementChanged", "AXLayoutChanged"])
        CFRunLoopAddSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(created), .defaultMode)
    }

    func stop() {
        if let observer { CFRunLoopRemoveSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(observer), .defaultMode) }
        observer = nil
        onChange = nil
    }

    private func subscribe(_ element: AXUIElement, notifications: [String]) {
        guard let observer else { return }
        for name in notifications {
            AXObserverAddNotification(observer, element, name as CFString, Unmanaged.passUnretained(self).toOpaque())
        }
    }

    private let windowNotifications = ["AXLayoutChanged", "AXValueChanged", "AXSelectedRowsChanged", "AXUIElementDestroyed"]

    func snapshot(activeWindowID: Int?, stopAfterCard: (WindowView) -> Bool = { _ in false }) -> Snapshot {
        // 通知可能每 100ms 来一次，而一次全量读要 5 秒。两秒内一律复用上次观察，
        // 否则读盘速度永远追不上通知速度，等于把 Gemini 的 AX 服务拖死。
        if activeWindowID == nil, let cached = cachedObservation,
           uptime() - lastFullObservation < 2.0 || uptime() - cached.at < 15 {
            captures = cached.captures
            readIssues = cached.issues
            return Snapshot(windows: cached.views)
        }
        captures.removeAll(keepingCapacity: true)
        readIssues.removeAll(keepingCapacity: true)
        let (status, raw) = readAX(root, "AXWindows")
        guard status == .success, let current = raw as? [AXUIElement] else { return Snapshot(windows: nil) }
        let previous = windows
        windows = []
        for element in current where !windows.contains(where: { CFEqual($0.el, element) }) {
            if let old = previous.first(where: { CFEqual($0.el, element) }) { windows.append(old) }
            else {
                windows.append((nextID, element))
                nextID += 1
                subscribe(element, notifications: windowNotifications)
            }
        }
        if let observer {
            for old in previous where !windows.contains(where: { $0.id == old.id }) {
                for name in windowNotifications { AXObserverRemoveNotification(observer, old.el, name as CFString) }
            }
        }
        let now = uptime()
        // 从最新消息往前读，3 秒足够覆盖卡片可能出现的最近几轮；读久了既占 AX 又容易和界面变化打架。
        let deadline = now + 3
        let open = Set(windows.map(\.id))
        presentations.removeAll { !open.contains($0.window) || now - $0.seen > 10 }
        let byID = Dictionary(uniqueKeysWithValues: windows.map { ($0.id, $0.el) })
        let ids = windows.map(\.id)
        let ordered = activeWindowID == nil ? scanOrder.idleOrder(ids) : ids
        var views: [WindowView] = []
        for (index, id) in ordered.enumerated() {
            guard let element = byID[id] else { continue }
            if let activeWindowID, activeWindowID != id {
                views.append(unobservedWindow(id))
                continue
            }
            var reader = TreeReader(maxDepth: depth, deadline: deadline, measureViewport: true)
            if let tree = reader.read(element) {
                readIssues.formUnion(reader.issues)
                let interpreted = InterfaceModel.interpret(tree, window: id, complete: reader.reliable,
                                                            viewport: reader.viewport(of: tree), policy: policy)
                let capture = CapturedWindow(interpreted: interpreted, elements: reader.elements, clips: reader.clips)
                var view = interpreted.view
                // The sidebar and transcript are read sequentially. Verify that
                // they still belong to the same selected row after reading the tree.
                if let scope = view.scope, view.complete, !capture.selectionIs(scope) {
                    readIssues.insert("selection-changed-during-scan")
                    views.append(unobservedWindow(id))
                    continue
                }
                captures[id] = capture
                for (index, key) in interpreted.anchors.enumerated() {
                    let el = reader.elements[key]
                    if let i = presentations.firstIndex(where: { $0.window == id && CFEqual($0.el, el) }) {
                        presentations[i].seen = now
                        view.cards[index].presentation = presentations[i].id
                    } else {
                        view.cards[index].presentation = nextPresentation
                        presentations.append((nextPresentation, id, el, now))
                        nextPresentation += 1
                    }
                }
                views.append(view)
                if activeWindowID == nil, stopAfterCard(view) {
                    // Do not make a confirmed candidate wait behind an unrelated
                    // large window before its second snapshot can be scheduled.
                    views.append(contentsOf: ordered.dropFirst(index + 1).map(unobservedWindow))
                    break
                }
            } else {
                readIssues.formUnion(reader.issues)
                views.append(unobservedWindow(id))
            }
        }
        lastFullObservation = uptime()
        if activeWindowID == nil { cachedObservation = (uptime(), views, captures, readIssues) }
        return Snapshot(windows: views)
    }

    private func unobservedWindow(_ id: Int) -> WindowView {
        WindowView(id: id, selection: nil, complete: false, composerEmpty: false,
                   rows: [], cards: [], viewport: nil)
    }

    func perform(_ action: Action) -> AXDispatch {
        let scope: Scope
        switch action {
        case .press(let a): scope = a.card.scope
        case .navigate(let n): scope = n.from
        case .sendContinue(let intent): scope = intent.prompt.scope
        }
        // complete 只表示"这棵树读得齐不齐"。它不该决定能不能按下：
        // Gemini 会稳定地对某些 AXGroup 报 AXChildren:-25200，若据此拒绝，
        // 确认卡永远不会被按。真正的证据是下面这份重新读取的卡片正文。
        guard AXIsProcessTrusted() else { return staleReason("未获授权") }
        guard !application.isTerminated else { return staleReason("应用已退出") }
        guard let window = captures[scope.window] else { return staleReason("没有窗口捕获") }
        guard window.selectionIs(scope) else { return staleReason("当前会话不是目标") }
        if case .sendContinue(let intent) = action {
            return performContinue(intent, in: window, scope: scope)
        }
        let key: Int
        switch action {
        case .press(let approval):
            guard let binding = window.interpreted.approvalKeys[approval.card] else { return staleReason("卡片没有绑定允许按钮") }
            key = binding.button
            var latest = TreeReader(maxDepth: 12, deadline: uptime() + 0.35)
            guard let body = latest.read(window.elements[binding.body]),
                  hasApprovalButton(body, label: approval.label),
                  latest.elements.contains(where: { CFEqual($0, window.elements[key]) }),
                  latest.elements.contains(where: { CFEqual($0, window.elements[binding.reject]) }),
                  let rejectID = readAX(window.elements[binding.reject], "AXIdentifier").1 as? String,
                  rejectID.hasPrefix("tab_stop_"), policy.reject.contains(LabelPolicy.label(String(rejectID.dropFirst("tab_stop_".count))))
            else { return staleReason("重读卡片校验失败") }
        case .navigate(let navigation):
            guard let found = window.interpreted.rowKeys[navigation.to] else { return staleReason("侧边栏没有目标会话") }
            key = found
        case .sendContinue:
            return .stale
        }
        let button = window.elements[key]
        let info = AXNodeRead(button)
        guard window.actionable(key, info: info) else { return staleReason("按钮不可用或不在可见区") }
        switch action {
        case .press(let approval):
            guard policy.approvalLabel(id: info.identifier, text: info.text) == approval.label else { return staleReason("按钮文案与计划不符") }
        case .navigate(let n):
            guard info.identifier == n.to,
                  n.returning || (n.completionCheck && !policy.isInProgress(info.text)) || policy.needsAttention(info.text) else {
                return staleReason(n.completionCheck ? "目标行已重新进入进行中" : "目标行不再需要注意")
            }
        case .sendContinue:
            return .stale
        }
        guard window.selectionIs(scope), !application.isTerminated, AXIsProcessTrusted() else { return staleReason("派生瞬间会话已变") }
        let status = AXUIElementPerformAction(button, kAXPressAction as CFString)
        switch status {
        case .actionUnsupported, .notImplemented, .illegalArgument, .invalidUIElement, .apiDisabled:
            return .rejected(status)
        default:
            // .cannotComplete and .failure may still have delivered the action.
            return .attempted(status)
        }
    }

    private func performContinue(_ intent: ContinueIntent, in window: CapturedWindow, scope: Scope) -> AXDispatch {
        guard let composerKey = window.interpreted.composerKey else { return staleReason("未找到输入框") }
        guard window.interpreted.stopButtonKey == nil else { return staleReason("会话正在生成中") }
        guard window.composerIsEmpty() else { return staleReason("输入框非空或正在输入") }
        guard let anchorKey = window.interpreted.continueAnchorKey else { return staleReason("未找到步数上限提示锚点") }
        var latest = TreeReader(maxDepth: 16, deadline: uptime() + 0.35)
        guard let latestRow = latest.read(window.elements[anchorKey]) else { return staleReason("重读提示消息失败") }
        let message = InterfaceModel.messageBody(latestRow)
        guard !message.assistant.isEmpty, policy.autoContinue.matchesContinuePrompt(message.assistant) else {
            return staleReason("提示消息已变化")
        }
        guard window.selectionIs(scope), !application.isTerminated, AXIsProcessTrusted() else {
            return staleReason("写入输入框前会话已变")
        }
        let composer = window.elements[composerKey]
        let setStatus = AXUIElementSetAttributeValue(composer, kAXValueAttribute as CFString, intent.message as CFTypeRef)
        guard setStatus == .success else {
            if dispatchTrace { print("  [continue] 写入输入框失败：\(setStatus.rawValue)") }
            return .rejected(setStatus)
        }
        // 等待 SwiftUI 同步绑定并启用发送按钮。
        Thread.sleep(forTimeInterval: 0.15)
        guard window.selectionIs(scope), !application.isTerminated, AXIsProcessTrusted() else {
            _ = AXUIElementSetAttributeValue(composer, kAXValueAttribute as CFString, "" as CFTypeRef)
            return staleReason("发送前会话已变")
        }
        guard let sendButton = findEnabledSendButton(in: window, composer: composer) else {
            _ = AXUIElementSetAttributeValue(composer, kAXValueAttribute as CFString, "" as CFTypeRef)
            if dispatchTrace { print("  [continue] 写入后未找到可用的发送按钮，已清空输入框") }
            return .rejected(.cannotComplete)
        }
        let status = AXUIElementPerformAction(sendButton, kAXPressAction as CFString)
        switch status {
        case .actionUnsupported, .notImplemented, .illegalArgument, .invalidUIElement, .apiDisabled:
            _ = AXUIElementSetAttributeValue(composer, kAXValueAttribute as CFString, "" as CFTypeRef)
            return .rejected(status)
        default:
            return .attempted(status)
        }
    }

    private func findEnabledSendButton(in window: CapturedWindow, composer: AXUIElement) -> AXUIElement? {
        if let sendKey = window.interpreted.sendButtonKey {
            let candidate = window.elements[sendKey]
            let info = AXNodeRead(candidate)
            if info.reliable, info.role == "AXButton", info.enabled,
               policy.autoContinue.isSendButton(id: info.identifier, text: info.text) {
                return candidate
            }
        }
        // 发送按钮在输入框为空时可能未挂载，写入文本后从输入框祖先组向上查找。
        var container: AXUIElement? = composer
        let deadline = uptime() + 0.35
        for _ in 0..<4 {
            guard uptime() < deadline, let current = container,
                  let parent = axElement(readAX(current, kAXParentAttribute).1) else { break }
            if let found = searchSendButton(in: parent, depth: 0, maxDepth: 6, deadline: deadline) {
                return found
            }
            container = parent
        }
        return nil
    }

    private func searchSendButton(in element: AXUIElement, depth: Int, maxDepth: Int, deadline: Double) -> AXUIElement? {
        guard depth <= maxDepth, uptime() < deadline else { return nil }
        let info = AXNodeRead(element)
        if ["AXOutline", "AXScrollArea", "AXSheet", "AXDialog"].contains(info.role) { return nil }
        if info.role == "AXButton", info.enabled,
           !policy.autoContinue.isStopButton(id: info.identifier, text: info.text),
           policy.autoContinue.isSendButton(id: info.identifier, text: info.text) {
            return element
        }
        for child in info.children {
            if let found = searchSendButton(in: child, depth: depth + 1, maxDepth: maxDepth, deadline: deadline) {
                return found
            }
        }
        return nil
    }

    func dump(filter: String?, all: Bool) {
        let (_, raw) = readAX(root, "AXWindows")
        for window in raw as? [AXUIElement] ?? [] {
            var reader = TreeReader(maxDepth: depth, deadline: uptime() + 5, includeDecorations: true)
            guard let tree = reader.read(window) else { continue }
            func printNode(_ node: InterfaceNode, depth: Int) {
                let text = ([node.id] + node.text + [node.value ?? ""]).joined(separator: " ")
                let interesting = filter.map { text.contains($0) } ?? (policy.allow + policy.deny).contains { text.contains($0) }
                if all || interesting {
                    print("\(String(repeating: "  ", count: depth))\(node.role) id=\(node.id) selected=\(node.selected) \(text.prefix(240))")
                }
                for child in node.children { printNode(child, depth: depth + 1) }
            }
            printNode(tree, depth: 0)
            if !reader.reliable { print("[辅助功能树未完整读取：\(reader.issues.sorted().joined(separator: ", "))]") }
        }
    }
}
