// gemini-approve — 自动按下 Gemini 桌面版（Task mode / 内联确认卡片）中固定文案的“允许”按钮。
//
// 背景：Gemini.app（com.google.GeminiMacOS，代号 Janus）把工具调用交给
// SandboxService（/usr/bin/sandbox-exec + SBPL 配置文件）执行，命令级授权
// 走服务端下发的 tool_consent 卡片（InlineConfirmationCardView），本地没有
// “全部自动批准”的开关；可用项只有 允许一次 / 允许在此对话中使用 / 始终允许
// 这类按钮。本工具不修改 App，只在该卡片出现时按文案点按钮。
//
// 用法：
//   gemini-approve dump [--filter 允许] [--all]     # 打印 AX 树，看看卡片长什么样
//   gemini-approve watch [--dry-run] [--once]       # 轮询并按下允许按钮
//   gemini-approve watch --labels 允许在此对话中使用,允许一次
//
// 安全边界：只按 allowLabels 里完全匹配的按钮；denyLabels 一旦命中就跳过；
// 只处理窗口可见区域内的按钮；同一按钮冷却 cooldownSeconds 秒。
// 需要给调用本程序的终端 / Agent 授予“辅助功能”权限。

import Foundation
import AppKit
import ApplicationServices

// MARK: - 参数

struct Options {
    var mode = "observe"
    var dryRun = false
    var once = false
    var filter: String? = nil
    var showAll = false
    var intervalMs = 700
    var allowLabels: [String] = []
    var denyLabels: [String] = []
    var preferLabels: [String] = []
    var maxDepth = 40
    var verbose = false
    var follow = true
    var switchBack = true
    var followCooldown = 120.0
    var followIdleBackoff = 600.0
    var attentionMarkers: [String] = []
    var composerHints: [String] = []
    var windowlessRecovery = "hide"
    var pressDelay: [Double] = [0.5, 2.2]
    var followDelay: [Double] = [0.4, 1.2]
}

let defaultAttentionMarkers = ["需要注意", "Needs attention"]
let defaultComposerHints = ["接下来做什么？", "Describe a task", "Assign a task", "What's next?", "Ask Gemini"]

let defaultAllow = [
    "允许", "允许一次", "允许在此对话中使用", "始终允许",
    "Allow", "Allow once", "Allow for this chat", "Always allow",
]
let defaultDeny = [
    "拒绝", "不允许", "取消", "删除", "移除", "卸载", "重置",
    "Deny", "Don't allow", "Cancel", "Delete", "Remove", "Reset", "Uninstall",
]
let defaultPrefer = [
    "允许在此对话中使用", "Allow for this chat", "始终允许", "Always allow",
    "允许一次", "Allow once", "允许", "Allow",
]

func executableDirectory() -> String {
    var buf = [CChar](repeating: 0, count: 4096)
    var size = UInt32(buf.count)
    if _NSGetExecutablePath(&buf, &size) == 0 {
        return URL(fileURLWithPath: String(cString: buf)).deletingLastPathComponent().path
    }
    return Bundle.main.bundlePath
}

func configPath() -> String {
    // 只允许可执行文件同级与内部盘路径：launchd 起的进程读外置盘会被 TCC
    // 的「可移除宗卷」挡住并挂死，因此运行期配置一律用内部盘副本。
    let candidates = [
        executableDirectory() + "/config.json",
        NSHomeDirectory() + "/.local/share/gemini-approve/config.json",
    ]
    for path in candidates where FileManager.default.fileExists(atPath: path) { return path }
    return candidates[0]
}

func loadConfig(_ opts: inout Options) {
    let path = configPath()
    guard let data = FileManager.default.contents(atPath: path),
          let obj = try? JSONSerialization.jsonObject(with: data) as? [String: Any] else { return }
    if let v = obj["intervalMs"] as? Int { opts.intervalMs = v }
    if let v = obj["allowLabels"] as? [String], !v.isEmpty { opts.allowLabels = v }
    if let v = obj["denyLabels"] as? [String], !v.isEmpty { opts.denyLabels = v }
    if let v = obj["preferLabels"] as? [String], !v.isEmpty { opts.preferLabels = v }
    if let v = obj["maxDepth"] as? Int { opts.maxDepth = v }
    if let v = obj["follow"] as? Bool { opts.follow = v }
    if let v = obj["switchBack"] as? Bool { opts.switchBack = v }
    if let v = obj["followCooldown"] as? Double { opts.followCooldown = v }
    if let v = obj["followIdleBackoff"] as? Double { opts.followIdleBackoff = v }
    if let v = obj["attentionMarkers"] as? [String], !v.isEmpty { opts.attentionMarkers = v }
    if let v = obj["composerHints"] as? [String], !v.isEmpty { opts.composerHints = v }
    if let v = obj["windowlessRecovery"] as? String { opts.windowlessRecovery = v }
    if let v = obj["pressDelay"] as? [Double], v.count == 2 { opts.pressDelay = v }
    if let v = obj["followDelay"] as? [Double], v.count == 2 { opts.followDelay = v }
}

// MARK: - AX 基础

func axCopy(_ el: AXUIElement, _ attr: String) -> CFTypeRef? {
    var value: CFTypeRef?
    let err = AXUIElementCopyAttributeValue(el, attr as CFString, &value)
    return err == .success ? value : nil
}

func axString(_ el: AXUIElement, _ attr: String) -> String? {
    guard let s = axCopy(el, attr) as? String else { return nil }
    let t = s.trimmingCharacters(in: .whitespacesAndNewlines)
    return t.isEmpty ? nil : t
}

func axChildren(_ el: AXUIElement) -> [AXUIElement] {
    (axCopy(el, kAXChildrenAttribute as String) as? [AXUIElement]) ?? []
}

func axRole(_ el: AXUIElement) -> String { axString(el, kAXRoleAttribute as String) ?? "" }

func axFrame(_ el: AXUIElement) -> CGRect? {
    guard let pv = axCopy(el, kAXPositionAttribute as String),
          let sv = axCopy(el, kAXSizeAttribute as String) else { return nil }
    var p = CGPoint.zero
    var s = CGSize.zero
    AXValueGetValue(pv as! AXValue, .cgPoint, &p)
    AXValueGetValue(sv as! AXValue, .cgSize, &s)
    return CGRect(origin: p, size: s)
}

func walk(_ el: AXUIElement, depth: Int, maxDepth: Int, _ visit: (AXUIElement, Int) -> Bool) {
    if depth > maxDepth { return }
    if !visit(el, depth) { return }
    for child in axChildren(el) {
        walk(child, depth: depth + 1, maxDepth: maxDepth, visit)
    }
}

// 按钮文案常常不在 AXTitle，而在子节点 AXStaticText 里。
func label(of el: AXUIElement) -> String {
    // 确认卡的按钮 id 形如 tab_stop_允许 / tab_stop_拒绝，最稳的信号
    if let ident = axString(el, kAXIdentifierAttribute as String), ident.hasPrefix("tab_stop_") {
        let base = String(ident.dropFirst("tab_stop_".count))
        if !base.isEmpty { return base }
    }
    for attr in [kAXTitleAttribute as String, kAXDescriptionAttribute as String,
                 kAXHelpAttribute as String, kAXPlaceholderValueAttribute as String] {
        if let s = axString(el, attr) { return s }
    }
    var found: String? = nil
    walk(el, depth: 0, maxDepth: 3) { node, d in
        if found != nil { return false }
        if d > 0, axRole(node) == (kAXStaticTextRole as String),
           let v = axString(node, kAXValueAttribute as String) {
            found = v
            return false
        }
        return true
    }
    return found ?? ""
}

func normalize(_ s: String) -> String {
    var t = s
    for sep in ["，键盘快捷键", ", keyboard shortcut", "（键盘快捷键", " (keyboard shortcut"] {
        if let r = t.range(of: sep) { t = String(t[..<r.lowerBound]) }
    }
    return t.replacingOccurrences(of: "“", with: "\"")
        .replacingOccurrences(of: "”", with: "\"")
        .replacingOccurrences(of: "\u{00a0}", with: " ")
        .trimmingCharacters(in: .whitespacesAndNewlines)
}

// MARK: - Gemini 进程

func geminiApps() -> [NSRunningApplication] {
    NSRunningApplication.runningApplications(withBundleIdentifier: "com.google.GeminiMacOS")
}

struct Candidate {
    let el: AXUIElement
    let label: String
    let window: String
    let hash: Int
    /// 卡片级签名：窗口 + 按钮文案 + 祖先容器/标题的文字。
    /// 用它做冷却键，重排版后同一张卡签名不变，避免重复按；
    /// 不同卡片（命令/说明不同）签名不同，可以连续处理。
    let signature: String
}

func cardSignature(_ el: AXUIElement, window: String, label: String) -> String {
    var parts: [String] = [window, label]
    var node: AXUIElement? = el
    for _ in 0..<5 {
        guard let current = node,
              let raw = axCopy(current, kAXParentAttribute as String) else { break }
        let parent = raw as! AXUIElement
        node = parent
        if let desc = axString(parent, kAXDescriptionAttribute as String) {
            parts.append(String(desc.prefix(80)))
        }
        walk(parent, depth: 0, maxDepth: 2) { child, _ in
            if axRole(child) == (kAXHeadingRole as String),
               let title = axString(child, kAXDescriptionAttribute as String)
                ?? axString(child, kAXTitleAttribute as String) {
                parts.append(String(title.prefix(40)))
                return false
            }
            return true
        }
    }
    return parts.joined(separator: "|")
}

func collectCandidates(_ opts: Options, verbose: Bool) -> [Candidate] {
    var result: [Candidate] = []
    for app in geminiApps() {
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows {
            let winTitle = axString(win, kAXTitleAttribute as String) ?? ""
            guard let winFrame = axFrame(win) else { continue }
            walk(win, depth: 0, maxDepth: opts.maxDepth) { node, _ in
                let role = axRole(node)
                guard role == (kAXButtonRole as String) || role == (kAXCheckBoxRole as String) else { return true }
                let text = normalize(label(of: node))
                guard !text.isEmpty else { return true }
                if opts.denyLabels.contains(where: { text == $0 || text.contains($0) }) {
                    if verbose { print("  [deny-skip] \(text)") }
                    return true
                }
                guard let wanted = opts.allowLabels.first(where: { text == $0 }) else { return true }
                if let f = axFrame(node) {
                    // 只处理窗口可见区域内的按钮，避免命中已滚出屏幕的历史卡片
                    if !winFrame.insetBy(dx: -1, dy: -1).intersects(f) { return true }
                }
                if let enabled = axCopy(node, kAXEnabledAttribute as String) as? Bool, enabled == false { return true }
                result.append(Candidate(el: node, label: wanted, window: winTitle,
                                        hash: Int(bitPattern: CFHash(node)),
                                        signature: cardSignature(node, window: winTitle, label: wanted)))
                return true
            }
        }
    }
    return result
}

func preferredOrder(_ opts: Options, _ cands: [Candidate]) -> [Candidate] {
    let order = opts.preferLabels.isEmpty ? opts.allowLabels : opts.preferLabels
    return cands.sorted { a, b in
        let ia = order.firstIndex(of: a.label) ?? Int.max
        let ib = order.firstIndex(of: b.label) ?? Int.max
        return ia < ib
    }
}

func press(_ el: AXUIElement) -> Bool {
    // 注意：SwiftUI 按钮常常返回 kAXErrorCannotComplete 但动作其实已生效，
    // 所以返回值只能当参考，是否成功要靠调用方复查界面状态。
    AXUIElementPerformAction(el, kAXPressAction as CFString) == .success
}

func waitForWindow(_ title: String, timeout: Double = 1.2) -> Bool {
    let deadline = Date().addingTimeInterval(timeout)
    repeat {
        if windowTitles().contains(title) { return true }
        usleep(80_000)
    } while Date() < deadline
    return false
}

func jitter(_ range: [Double]) -> Double {
    guard range.count == 2, range[1] > 0 else { return 0 }
    let lo = max(0, min(range[0], range[1]))
    let hi = max(range[0], range[1])
    return Double.random(in: lo...hi)
}

func stamp() -> String {
    let f = DateFormatter()
    f.dateFormat = "HH:mm:ss.SSS"
    return f.string(from: Date())
}

// MARK: - 模式

func runDump(_ opts: Options) {
    for app in geminiApps() {
        print("== \(app.localizedName ?? "Gemini") pid=\(app.processIdentifier)")
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows {
            print("-- window: \(axString(win, kAXTitleAttribute as String) ?? "")")
            walk(win, depth: 0, maxDepth: opts.maxDepth) { node, depth in
                let role = axRole(node)
                let title = axString(node, kAXTitleAttribute as String) ?? ""
                let desc = axString(node, kAXDescriptionAttribute as String) ?? ""
                let ident = axString(node, kAXIdentifierAttribute as String) ?? ""
                let value = axString(node, kAXValueAttribute as String) ?? ""
                let text = [title, desc, ident, value].joined(separator: " ")
                let isInteresting = opts.allowLabels.contains(where: { text.contains($0) })
                    || opts.denyLabels.contains(where: { text.contains($0) })
                if !opts.showAll {
                    if opts.filter == nil && !isInteresting { return true }
                    if let f = opts.filter, !text.contains(f) { return true }
                }
                let pad = String(repeating: "  ", count: min(depth, 40))
                print("\(pad)\(role) title=\(title.isEmpty ? "-" : title) desc=\(desc.isEmpty ? "-" : desc) id=\(ident.isEmpty ? "-" : ident) val=\(value.prefix(60))\(isInteresting ? "  <== 候选" : "")")
                return true
            }
        }
    }
}

func runWatch(_ opts: Options) {
    if !AXIsProcessTrusted() {
        FileHandle.standardError.write("需要辅助功能权限：系统设置 > 隐私与安全性 > 辅助功能，为运行本程序的终端 / Agent 打开。\n".data(using: .utf8)!)
        exit(2)
    }
    print("[\(stamp())] watch 启动（纯轮询，无事件订阅）allow=\(opts.allowLabels) dry-run=\(opts.dryRun)")
    let coord = Coordinator(opts)
    while true {
        coord.scanAndPress(trigger: "poll")
        coord.handleAttention()
        usleep(useconds_t(max(opts.intervalMs, 100) * 1000))
    }
}

// MARK: - 侧边栏“需要注意”信号（卡片在没打开的会话里时）

struct SidebarRow {
    let el: AXUIElement
    let id: String
    let text: String
    let needsAttention: Bool
    let isCurrent: Bool
}

func windowTitles() -> [String] {
    var titles: [String] = []
    for app in geminiApps() {
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows {
            if let t = axString(win, kAXTitleAttribute as String), !t.isEmpty { titles.append(t) }
        }
    }
    return titles
}

func collectSidebarRows(_ opts: Options, windowTitle: String) -> [SidebarRow] {
    var rows: [SidebarRow] = []
    for app in geminiApps() {
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows {
            let winTitle = axString(win, kAXTitleAttribute as String) ?? ""
            let winCurrent = winTitle.replacingOccurrences(of: "Gemini - ", with: "")
            walk(win, depth: 0, maxDepth: opts.maxDepth) { node, _ in
                guard axRole(node) == (kAXButtonRole as String) else { return true }
                let ident = axString(node, kAXIdentifierAttribute as String) ?? ""
                guard ident.hasPrefix("sidebar.") else { return true }
                let text = [axString(node, kAXDescriptionAttribute as String) ?? "",
                            axString(node, kAXTitleAttribute as String) ?? "",
                            axString(node, kAXValueAttribute as String) ?? ""].joined(separator: " ")
                let needs = opts.attentionMarkers.contains { text.contains($0) }
                let current = !winCurrent.isEmpty && text.contains(winCurrent)
                rows.append(SidebarRow(el: node, id: ident, text: text, needsAttention: needs, isCurrent: current))
                return true
            }
        }
    }
    return rows
}

func composerHasDraft(_ opts: Options) -> Bool {
    var draft = false
    for app in geminiApps() where !draft {
        let axApp = AXUIElementCreateApplication(app.processIdentifier)
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows where !draft {
            walk(win, depth: 0, maxDepth: opts.maxDepth) { node, _ in
                guard axRole(node) == (kAXTextAreaRole as String) else { return true }
                let hint = axString(node, kAXDescriptionAttribute as String)
                    ?? axString(node, kAXPlaceholderValueAttribute as String) ?? ""
                guard opts.composerHints.contains(where: { hint.contains($0) }) else { return true }
                if let value = axString(node, kAXValueAttribute as String), !value.isEmpty {
                    draft = true
                    return false
                }
                return true
            }
        }
    }
    return draft
}

// MARK: - 事件驱动（AXObserver）

final class Coordinator {
    let opts: Options
    var observer: AXObserver?
    var pressed: [String: Date] = [:]
    var failed: [String: Date] = [:]
    var pending = false
    var registered: Set<String> = []

    init(_ opts: Options) { self.opts = opts }

    func schedule(_ reason: String) {
        if opts.verbose { print("[\(stamp())] notify \(reason)") }
        if pending { return }
        pending = true
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.06) { [weak self] in
            guard let self else { return }
            self.pending = false
            self.scanAndPress(trigger: reason)
            if self.opts.verbose { print("[\(stamp())] scan done, no match") }
        }
    }

    /// 最近一次为该会话动手的时间（冷却用）
    var followed: [String: Date] = [:]
    /// 切过去却发现没有可按的按钮（比如它在等你打字）：退避一段时间，别反复抢视角
    var idleUntil: [String: Date] = [:]

    func handleAttention() {
        guard opts.follow else { return }
        for title in windowTitles() {
            let rows = collectSidebarRows(opts, windowTitle: title)
            let now = Date()
            // 只清理很久以前的记录，避免徽标抖动导致立刻重新武装
            followed = followed.filter { now.timeIntervalSince($0.value) < 1800 }
            idleUntil = idleUntil.filter { $0.value > now }
            guard let target = rows.first(where: { row in
                guard row.needsAttention, !row.isCurrent else { return false }
                if let t = followed[row.id], now.timeIntervalSince(t) < opts.followCooldown { return false }
                if idleUntil[row.id] != nil { return false }
                return true
            }) else { continue }
            if composerHasDraft(opts) {
                print("[\(stamp())] skip follow \(target.id)：输入框有草稿")
                followed[target.id] = Date()
                continue
            }
            print("[\(stamp())] follow → \(target.id)  \(String(target.text.prefix(40)))")
            if opts.dryRun {
                followed[target.id] = Date()
                continue
            }
            let origin = rows.first(where: { $0.isCurrent })
            let before = windowTitles().first ?? ""
            usleep(useconds_t(jitter(opts.followDelay) * 1_000_000))
            _ = press(target.el)
            var arrived = false
            for _ in 0..<12 {
                usleep(80_000)
                if (windowTitles().first ?? "") != before { arrived = true; break }
            }
            if opts.verbose { print("  跳转 arrived=\(arrived) 窗口=\(windowTitles().first ?? "-")") }
            guard arrived else {
                print("[\(stamp())] follow 跳转未生效，跳过 \(target.id)")
                followed[target.id] = Date()
                continue
            }
            let acted = scanAndPress(trigger: "follow")
            if opts.switchBack, let origin, origin.id != target.id {
                usleep(useconds_t(jitter(opts.followDelay) * 1_000_000))
                _ = press(origin.el)
                usleep(600_000)
                if opts.verbose { print("  切回后窗口=\(windowTitles().first ?? "-")") }
                print("[\(stamp())] 返回 \(origin.id)")
            }
            followed[target.id] = Date()
            if !acted {
                idleUntil[target.id] = Date().addingTimeInterval(opts.followIdleBackoff)
                print("[\(stamp())] \(target.id) 上没有可按的按钮（可能需要你输入），\(Int(opts.followIdleBackoff / 60)) 分钟内不再跳转")
            }
            return
        }
    }

    /// 每轮最多处理一张卡：按完立刻返回，由下一次事件/轮询接手下一张。
    /// 这样每张卡都是对着"按下那一刻"的界面判断的，不会拿着过期的元素句柄空按。
    @discardableResult
    func scanAndPress(trigger: String) -> Bool {
        let now = Date()
        let cands = preferredOrder(opts, collectCandidates(opts, verbose: false))
        guard let cand = cands.first(where: { candidate in
            if let t = pressed[candidate.signature], now.timeIntervalSince(t) < 60 { return false }
            if let t = failed[candidate.signature], now.timeIntervalSince(t) < 8 { return false }
            return true
        }) else { return false }

        if opts.dryRun {
            print("[\(stamp())] would press 「\(cand.label)」 trigger=\(trigger)（本轮仅此一张）")
            pressed[cand.signature] = now
            if opts.once { exit(0) }
            return true
        }

        let wait = jitter(opts.pressDelay)
        if opts.verbose { print("  [jitter] 等 \(String(format: "%.2f", wait))s 再按「\(cand.label)」") }
        usleep(useconds_t(wait * 1_000_000))

        // 延迟期间界面可能已经变了，先确认这张卡还在
        let fresh = preferredOrder(opts, collectCandidates(opts, verbose: false))
            .first { $0.signature == cand.signature }
        guard let target = fresh else {
            if opts.verbose { print("  卡片已消失，跳过") }
            pressed[cand.signature] = Date()
            return true
        }

        _ = press(target.el)
        usleep(400_000)
        let stillThere = collectCandidates(opts, verbose: false).contains { $0.signature == cand.signature }
        if stillThere {
            print("[\(stamp())] press 未生效（卡片仍在，8 秒后重试）「\(cand.label)」 trigger=\(trigger)")
            failed[cand.signature] = Date()
        } else {
            print("[\(stamp())] pressed 「\(cand.label)」 trigger=\(trigger)")
            pressed[cand.signature] = Date()
            if opts.once { exit(0) }
        }
        return true
    }
}

let axNotifications = [
    kAXCreatedNotification,
    kAXLayoutChangedNotification,
    kAXValueChangedNotification,
    kAXFocusedUIElementChangedNotification,
    kAXWindowCreatedNotification,
]

let observerCallback: AXObserverCallback = { _, _, notification, refcon in
    guard let refcon else { return }
    let coord = Unmanaged<Coordinator>.fromOpaque(refcon).takeUnretainedValue()
    coord.schedule(notification as String)
}

func register(_ obs: AXObserver, _ el: AXUIElement, _ coord: Coordinator) {
    let key = "\(CFHash(el))"
    if coord.registered.contains(key) { return }
    coord.registered.insert(key)
    let ctx = Unmanaged.passUnretained(coord).toOpaque()
    for n in axNotifications {
        AXObserverAddNotification(obs, el, n as CFString, ctx)
    }
}

// 卡片通常插在 transcript 深处，所以除了 app 和窗口，也订阅滚动区 / 分组节点。
func registerSubtree(_ obs: AXObserver, _ root: AXUIElement, _ coord: Coordinator, depth: Int, maxDepth: Int) {
    guard depth <= maxDepth else { return }
    let role = axRole(root)
    if depth <= 2 || role == (kAXScrollAreaRole as String) || role == (kAXGroupRole as String)
        || role == (kAXWindowRole as String) || role == (kAXSheetRole as String) {
        register(obs, root, coord)
    }
    for child in axChildren(root) {
        registerSubtree(obs, child, coord, depth: depth + 1, maxDepth: maxDepth)
    }
}

struct ObserveSession {
    let observer: AXObserver
    let coord: Coordinator
    let timers: [Timer]
    let pid: pid_t
}

func makeSession(_ opts: Options, pid: pid_t) -> ObserveSession? {
    var obs: AXObserver?
    guard AXObserverCreate(pid, observerCallback, &obs) == .success, let observer = obs else { return nil }
    CFRunLoopAddSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(observer), .defaultMode)

    let coord = Coordinator(opts)
    coord.observer = observer
    let axApp = AXUIElementCreateApplication(pid)
    registerSubtree(observer, axApp, coord, depth: 0, maxDepth: 18)

    var timers: [Timer] = []
    // 实测：⌘H 隐藏时 AX 树完整（窗口仍在），最小化也完整；
    // 真正不可用的是「一个窗口都没有」（⌘W 关掉了），此时 AX 树只剩 app 自身。
    var windowlessSince: Date? = nil
    var lastRecovery = Date.distantPast
    var windowlessReported = false
    timers.append(Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { _ in
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        if !windows.isEmpty {
            if windowlessReported {
                print("[\(stamp())] Gemini 窗口已恢复，继续监听")
                windowlessReported = false
            }
            windowlessSince = nil
            return
        }
        // 无窗口：AX 树只剩 app 自身，什么都按不到。等 4 秒确认不是启动/切换瞬间。
        if windowlessSince == nil { windowlessSince = Date() }
        guard let since = windowlessSince, Date().timeIntervalSince(since) > 4 else { return }
        if !windowlessReported {
            print("[\(stamp())] Gemini 没有打开任何窗口（⌘W）：辅助功能树不可用")
            windowlessReported = true
        }
        guard opts.windowlessRecovery == "hide" else { return }
        guard Date().timeIntervalSince(lastRecovery) > 30 else { return }
        // 用户关窗但进程还在：替他重开一个窗口再隐藏，等价于"关窗=隐藏"，保留可用树
        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        task.arguments = ["-g", "-a", "Gemini"]
        try? task.run()
        task.waitUntilExit()
        usleep(1_500_000)
        let reopened = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        if reopened.isEmpty {
            print("[\(stamp())] 重开窗口失败，30 秒后重试")
            lastRecovery = Date()
            return
        }
        if let running = NSRunningApplication(processIdentifier: pid) {
            running.hide()
            print("[\(stamp())] 已恢复窗口并改为隐藏（想真正退出请用 ⌘Q）")
            lastRecovery = Date()
            windowlessReported = false
            windowlessSince = nil
        }
    })
    timers.append(Timer.scheduledTimer(withTimeInterval: 3.0, repeats: true) { _ in
        let windows = (axCopy(axApp, kAXWindowsAttribute as String) as? [AXUIElement]) ?? []
        for win in windows { registerSubtree(observer, win, coord, depth: 0, maxDepth: 18) }
        if opts.verbose { print("  [reg] 已订阅 \(coord.registered.count) 个节点") }
    })
    timers.append(Timer.scheduledTimer(withTimeInterval: 5.0, repeats: true) { _ in
        coord.scanAndPress(trigger: "poll")
    })
    timers.append(Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { _ in
        coord.handleAttention()
    })
    // 看门狗：Gemini 退出或换 pid 时结束本轮 runloop，由外层重建 observer
    timers.append(Timer.scheduledTimer(withTimeInterval: 2.0, repeats: true) { _ in
        let current = geminiApps().first?.processIdentifier
        if current != pid {
            print("[\(stamp())] Gemini 进程变化 pid \(pid) → \(current.map(String.init) ?? "已退出")")
            CFRunLoopStop(CFRunLoopGetCurrent())
        }
    })
    return ObserveSession(observer: observer, coord: coord, timers: timers, pid: pid)
}

func runObserve(_ opts: Options) {
    if !AXIsProcessTrusted() {
        print("[\(stamp())] 未获辅助功能权限，等待授权：系统设置 > 隐私与安全性 > 辅助功能 → 添加 \(executableDirectory())/gemini-approve")
        while !AXIsProcessTrusted() { usleep(5_000_000) }
        print("[\(stamp())] 已获授权，继续启动")
    }
    print("[\(stamp())] config=\(configPath())")

    var announced = false
    while true {
        var app = geminiApps().first
        while app == nil {
            if !announced {
                print("[\(stamp())] 等待 Gemini 启动（com.google.GeminiMacOS）…")
                announced = true
            }
            usleep(5_000_000)
            app = geminiApps().first
        }
        announced = false
        let pid = app!.processIdentifier
        guard let session = makeSession(opts, pid: pid) else {
            print("[\(stamp())] AXObserverCreate 失败，5 秒后重试")
            usleep(5_000_000)
            continue
        }
        print("[\(stamp())] observe 启动 pid=\(pid) 订阅=\(session.coord.registered.count) allow=\(opts.allowLabels) dry-run=\(opts.dryRun)")
        session.coord.scanAndPress(trigger: "start")
        CFRunLoopRun()
        // 本轮结束：清掉定时器和 observer，再按新 pid 重建
        session.timers.forEach { $0.invalidate() }
        CFRunLoopRemoveSource(CFRunLoopGetCurrent(), AXObserverGetRunLoopSource(session.observer), .defaultMode)
        usleep(500_000)
    }
}

// MARK: - 入口

if let logPath = ProcessInfo.processInfo.environment["GEMINI_APPROVE_LOG"], !logPath.isEmpty {
    _ = freopen(logPath, "a", stdout)
    _ = freopen(logPath, "a", stderr)
}
setvbuf(stdout, nil, _IONBF, 0)
var opts = Options()
loadConfig(&opts)
if opts.allowLabels.isEmpty { opts.allowLabels = defaultAllow }
if opts.denyLabels.isEmpty { opts.denyLabels = defaultDeny }
if opts.preferLabels.isEmpty { opts.preferLabels = defaultPrefer }
if opts.attentionMarkers.isEmpty { opts.attentionMarkers = defaultAttentionMarkers }
if opts.composerHints.isEmpty { opts.composerHints = defaultComposerHints }
let args = Array(CommandLine.arguments.dropFirst())
var i = 0
while i < args.count {
    let a = args[i]
    switch a {
    case "dump", "watch", "observe": opts.mode = a
    case "--dry-run": opts.dryRun = true
    case "--once": opts.once = true
    case "--all": opts.showAll = true
    case "--verbose": opts.verbose = true
    case "--no-follow": opts.follow = false
    case "--no-switch-back": opts.switchBack = false
    case "--follow-cooldown":
        i += 1
        if i < args.count, let v = Double(args[i]) { opts.followCooldown = v }
    case "--filter":
        i += 1
        if i < args.count { opts.filter = args[i] }
    case "--labels":
        i += 1
        if i < args.count { opts.allowLabels = args[i].split(separator: ",").map { normalize(String($0)) } }
    case "--deny":
        i += 1
        if i < args.count { opts.denyLabels = args[i].split(separator: ",").map { normalize(String($0)) } }
    case "--interval-ms":
        i += 1
        if i < args.count, let v = Int(args[i]) { opts.intervalMs = v }
    case "--depth":
        i += 1
        if i < args.count, let v = Int(args[i]) { opts.maxDepth = v }
    case "-h", "--help":
        print("""
        gemini-approve <observe|watch|dump> [options]
          dump        打印 Gemini 的辅助功能树（默认只显示疑似确认按钮）
            --all            打印整棵树
            --filter <文字>  只打印包含该文字的行
          observe     事件驱动（AXObserver）：卡片一出现就按，默认模式
          watch       轮询并按下许可按钮
            --dry-run        只打印将要按下的按钮
            --once           成功按下一次后退出
            --labels a,b    覆盖允许按钮文案
            --deny a,b      覆盖拒绝/跳过文案
            --interval-ms n 轮询间隔，默认 700
          --depth n   遍历深度上限（默认 40）
          --no-follow      关闭“切到需要注意的会话再按”的行为
          --no-switch-back 按完之后不切回原会话
          --follow-cooldown n 同一个会话的最小重试间隔秒数（默认 120）
        """)
        exit(0)
    default:
        FileHandle.standardError.write("未知参数：\(a)\n".data(using: .utf8)!)
        exit(1)
    }
    i += 1
}
opts.allowLabels = opts.allowLabels.map { normalize($0) }
opts.denyLabels = opts.denyLabels.map { normalize($0) }
opts.preferLabels = opts.preferLabels.map { normalize($0) }

if opts.mode == "dump" { runDump(opts) } else if opts.mode == "observe" { runObserve(opts) } else { runWatch(opts) }
