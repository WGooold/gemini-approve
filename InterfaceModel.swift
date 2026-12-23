import Foundation

struct AutoContinuePolicy {
    var enabled = false
    var message = "继续"
    var matchPhrases = [
        "步骤上限", "步数上限", "步骤限制", "步数限制",
        "单轮步骤", "单轮步数", "单轮工具步数", "单轮工具调用步数",
        "工具调用步数上限", "调用步数上限", "单步上限",
        "操作次数上限", "调用次数上限", "轮次上限",
        "步骤过多", "步数过多",
        "步数即将触顶", "步骤即将触顶", "步数触顶", "步骤触顶",
        "步数已达", "步骤已达", "达到最大步数", "达到最大步骤",
        "回复“继续”", "回复「继续」", "回复 \"继续\"", "回复'继续'", "回复继续",
        "回一句“继续”", "回一句「继续」", "回一句 \"继续\"", "回一句'继续'", "回一句继续",
        "发送“继续”", "发送「继续」", "发送 \"继续\"", "发送'继续'", "发送继续",
        "输入“继续”", "输入「继续」", "输入 \"继续\"", "输入'继续'", "输入继续",
        "step limit", "maximum number of steps", "max steps", "too many steps",
        "turn limit", "iteration limit",
        "reply \"continue\"", "reply 'continue'",
        "say \"continue\"", "say 'continue'",
        "type \"continue\"", "type 'continue'",
        "send \"continue\"", "send 'continue'"
    ]
    var sendButtonLabels = ["发送", "发送消息", "提交", "Send", "Send message", "Submit"]
    var stopButtonLabels = ["停止回答", "停止生成", "Stop response", "Stop generating"]

    private static let explicitReplyContinueRegex = try! NSRegularExpression(
        pattern: #"(?:请|直接|只需)(?:再)?(?:回复|回一句|发送|输入)(?:一句)?[\s"'“”「」『』`*]*(@[A-Za-z0-9_\-\.\u4e00-\u9fff ]{1,48}?[\s"'“”「」『』`*]+)?继续(?:即可|就行|以继续|["'”」』`*\s，,。！!：:]|$)"#,
        options: [.caseInsensitive]
    )

    private static let explicitReplyContinueEnRegex = try! NSRegularExpression(
        pattern: #"\b(?:please\s+)(?:reply|say|type|send)(?:\s+with)?[\s"'`*]+(@[A-Za-z0-9_\-\. ]{1,48}?[\s"'`*]+)?continue\b"#,
        options: [.caseInsensitive]
    )

    private static let nonReplyQuotedLiteralRegex = try! NSRegularExpression(
        pattern: #"(?<!(?:回复|回一句|发送|输入|reply|say|type|send)[\s一句]{0,4})(?:"[^"\r\n]{1,36}"|“[^”\r\n]{1,36}”)"#,
        options: [.caseInsensitive]
    )

    private static let metaFeatureMentionRegex = try! NSRegularExpression(
        pattern: #"(?:步数|步骤|单轮)(?:上限|限制|触顶)(?:监测|检测|自动|功能|逻辑|规则|配置|词表|匹配|移植|代码|问题)"#,
        options: []
    )

    private static func replaceRegex(_ regex: NSRegularExpression, in text: String, with replacement: String) -> String {
        let range = NSRange(text.startIndex..<text.endIndex, in: text)
        return regex.stringByReplacingMatches(in: text, options: [], range: range, withTemplate: replacement)
    }

    private static func matchesRegex(_ regex: NSRegularExpression, in text: String) -> Bool {
        let range = NSRange(text.startIndex..<text.endIndex, in: text)
        return regex.firstMatch(in: text, options: [], range: range) != nil
    }

    func matchesContinuePrompt(_ lines: [String]) -> Bool {
        guard enabled, !lines.isEmpty else { return false }
        let rawJoined = lines.joined(separator: "\n")
            .replacingOccurrences(of: "’", with: "'")
            .replacingOccurrences(of: "‘", with: "'")
            .replacingOccurrences(of: "\u{00a0}", with: " ")
        var sanitized = Self.replaceRegex(Self.nonReplyQuotedLiteralRegex, in: rawJoined, with: " ")
        sanitized = Self.replaceRegex(Self.metaFeatureMentionRegex, in: sanitized, with: " ")
        let spaceJoined = sanitized.replacingOccurrences(of: #"\s+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
        guard !spaceJoined.isEmpty else { return false }

        if matchPhrases.contains(where: { phrase in
            !phrase.isEmpty && (sanitized.localizedCaseInsensitiveContains(phrase) || spaceJoined.localizedCaseInsensitiveContains(phrase))
        }) {
            return true
        }
        return Self.matchesRegex(Self.explicitReplyContinueRegex, in: spaceJoined)
            || Self.matchesRegex(Self.explicitReplyContinueEnRegex, in: spaceJoined)
    }

    static func buttonLabel(_ value: String) -> String {
        var cleaned = LabelPolicy.label(value)
        for open in ["（", "("] {
            if let range = cleaned.range(of: open) {
                cleaned = String(cleaned[..<range.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines)
            }
        }
        return cleaned
    }

    func isSendButton(id: String, text: [String]) -> Bool {
        if ["send_button", "submit_button", "chat_input_send_button"].contains(id) { return true }
        return text.map(Self.buttonLabel).contains { sendButtonLabels.contains($0) }
    }

    func isStopButton(id: String, text: [String]) -> Bool {
        if id == "stop_button" { return true }
        return text.map(Self.buttonLabel).contains { stopButtonLabels.contains($0) }
    }
}

struct LabelPolicy {
    var allow = ["允许", "允许一次", "在此对话中允许", "允许在此对话中使用", "始终允许", "Allow", "Allow once", "Allow for this chat", "Always allow"]
    var deny = ["拒绝", "不允许", "取消", "删除", "移除", "卸载", "重置", "Deny", "Don't allow", "Cancel", "Delete", "Remove", "Reset", "Uninstall"]
    var prefer = ["在此对话中允许", "允许在此对话中使用", "Allow for this chat", "始终允许", "Always allow", "允许一次", "Allow once", "允许", "Allow"]
    var reject = ["拒绝", "不允许", "Deny", "Don't allow"]
    var attention = ["需要注意", "Needs attention"]
    var inProgress = ["进行中", "In progress"]
    var autoContinue = AutoContinuePolicy()

    static func label(_ value: String) -> String {
        var value = value
        for suffix in ["，键盘快捷键", ", keyboard shortcut", "（键盘快捷键", " (keyboard shortcut"] {
            if let range = value.range(of: suffix) { value = String(value[..<range.lowerBound]) }
        }
        return value.replacingOccurrences(of: "’", with: "'")
            .replacingOccurrences(of: "\u{00a0}", with: " ").trimmingCharacters(in: .whitespacesAndNewlines)
    }

    func approvalLabel(id: String, text: [String]) -> String? {
        guard id.hasPrefix("tab_stop_") else { return nil }
        let label = Self.label(String(id.dropFirst("tab_stop_".count)))
        guard allow.contains(label), !([label] + text.map(Self.label)).contains(where: { s in
            deny.contains { !($0.isEmpty) && s.localizedCaseInsensitiveContains($0) }
        }) else { return nil }
        return label
    }

    func hasSidebarMarker(_ text: [String], markers: [String]) -> Bool {
        text.contains { s in
            markers.contains { marker in
                // The state is appended to the AX description. A title containing
                // the same phrase must not count as a badge.
                let pairs: [(Character, Character)] = [("“", "”"), ("\"", "\""), ("「", "」")]
                guard let pair = pairs.first(where: { s.first == $0.0 }),
                      let close = s.dropFirst().lastIndex(of: pair.1) else { return false }
                let fields = s[s.index(after: close)...].components(separatedBy: CharacterSet(charactersIn: "\n,，。"))
                return fields.contains { $0.trimmingCharacters(in: .whitespacesAndNewlines) == marker }
            }
        }
    }

    func needsAttention(_ text: [String]) -> Bool {
        hasSidebarMarker(text, markers: attention)
    }

    func isInProgress(_ text: [String]) -> Bool {
        hasSidebarMarker(text, markers: inProgress)
    }
}

struct InterfaceNode {
    let key: Int
    var role: String
    var id = ""
    var text: [String] = []
    var value: String? = nil
    var selected = false
    var actionable = false
    var focused = false
    var children: [InterfaceNode] = []

    /// 这一枝里是否有"确认卡按钮"（tab_stop_* 且不是模型选择器）。
    /// 用于在会话正文里找到卡片后停止继续读更老的消息。
    var hasApproval: Bool {
        if role == "AXButton", id.hasPrefix("tab_stop_"), id != "tab_stop_model_selector" { return true }
        return children.contains(where: \.hasApproval)
    }
}

struct InterpretedWindow {
    let view: WindowView
    let selectionKey: Int?
    let selectionProofKey: Int?
    let selectionRowKey: Int?
    let selectionOutlineKey: Int?
    let composerKey: Int?
    let sendButtonKey: Int?
    let stopButtonKey: Int?
    let continueAnchorKey: Int?
    let rowKeys: [String: Int]
    let approvalKeys: [CardID: ApprovalBinding]
    let anchors: [Int]
}

struct ApprovalBinding {
    let button: Int
    let reject: Int
    let body: Int
}

enum InterfaceModel {
    static let sidebarPrefix = "sidebar.conversation."
    private static let boundaries: Set<String> = ["AXGroup", "AXCell", "AXRow"]

    struct Control {
        let key: Int
        let label: String
        let reject: Bool
        let actionable: Bool
        let ancestors: [Int] // innermost first, stops at the transcript row
    }

    static func interpret(_ root: InterfaceNode, window: Int, complete: Bool,
                          viewport: [Double]?, policy: LabelPolicy) -> InterpretedWindow {
        var nodes: [Int: InterfaceNode] = [:]
        var rows: [(RowView, key: Int, proof: Int?, rowKey: Int?, outlineKey: Int?, inProgress: Bool)] = []
        var controls: [Control] = []
        var composers: [InterfaceNode] = []
        var sendButtons: [InterfaceNode] = []
        var stopButtons: [InterfaceNode] = []
        var transcriptRows: [InterfaceNode] = []
        func inspect(_ node: InterfaceNode, ancestry: [InterfaceNode]) {
            nodes[node.key] = node
            let row = ancestry.last { $0.role == "AXRow" }
            let inModalOrSidebar = ancestry.contains(where: { ["AXOutline", "AXSheet", "AXDialog"].contains($0.role) })
            if node.role == "AXButton", node.id.hasPrefix(sidebarPrefix), node.id.count > sidebarPrefix.count {
                let proof = node.selected ? node.key : (row?.selected == true ? row?.key : nil)
                let outline = ancestry.last { $0.role == "AXOutline" }
                rows.append((RowView(id: node.id, attention: policy.needsAttention(node.text), actionable: node.actionable,
                                     inProgress: policy.isInProgress(node.text)),
                             node.key, proof, row?.key, outline?.key, policy.isInProgress(node.text)))
                return
            }
            if node.role == "AXRow", row == nil, !inModalOrSidebar,
               ancestry.contains(where: { $0.role == "AXScrollArea" }) {
                transcriptRows.append(node)
            }
            if node.role == "AXTextArea", row == nil, !inModalOrSidebar { composers.append(node) }
            if node.role == "AXButton", row == nil, !inModalOrSidebar {
                if policy.autoContinue.isStopButton(id: node.id, text: node.text) {
                    stopButtons.append(node)
                } else if policy.autoContinue.isSendButton(id: node.id, text: node.text) {
                    sendButtons.append(node)
                }
            }
            if node.role == "AXButton", node.id.hasPrefix("tab_stop_"), row != nil,
               ancestry.contains(where: { $0.role == "AXScrollArea" }),
               !inModalOrSidebar {
                let label = LabelPolicy.label(String(node.id.dropFirst("tab_stop_".count)))
                let isReject = policy.reject.contains(label)
                if isReject || policy.allow.contains(label) {
                    var containers: [Int] = []
                    for ancestor in ancestry.reversed() {
                        guard boundaries.contains(ancestor.role) else { break }
                        containers.append(ancestor.key)
                        if ancestor.role == "AXRow" || containers.count == 6 { break }
                    }
                    controls.append(Control(key: node.key, label: label, reject: isReject,
                                            actionable: !isReject && node.actionable && policy.approvalLabel(id: node.id, text: node.text) != nil,
                                            ancestors: containers))
                }
            }
            for child in node.children { inspect(child, ancestry: ancestry + [node]) }
        }
        inspect(root, ancestry: [])
        let counts = Dictionary(grouping: rows, by: { $0.0.id })
        let selected = rows.filter { $0.proof != nil }
        let current = selected.count == 1 && counts[selected[0].0.id]?.count == 1 ? selected[0] : nil
        let uniqueRows = rows.filter { counts[$0.0.id]?.count == 1 }
        let composer = composers.count == 1 ? composers[0] : nil
        let composerEmpty = composer?.focused == false && composer?.value == ""
        let sendButton = sendButtons.count == 1 ? sendButtons[0] : nil
        let stopButton = stopButtons.first
        let isGenerating = stopButton != nil || (current?.inProgress == true)
        var result: [CardView] = []
        var bindings: [CardID: ApprovalBinding] = [:]
        var anchors: [Int] = []
        var uncertainControls = false
        var continuePrompt: ContinuePrompt? = nil
        var continueAnchorKey: Int? = nil
        if let current {
            let scope = Scope(window: window, conversation: current.0.id)
            let grouped = Dictionary(grouping: controls.flatMap { c in c.ancestors.map { ($0, c) } }, by: { $0.0 })
                .mapValues { $0.map { $0.1 } }
            var claimed = Set<Int>()
            var bodies: [Int: [String]] = [:]
            func body(_ key: Int) -> [String] {
                if let known = bodies[key] { return known }
                guard let root = nodes[key] else { return [] }
                let semantic = cardBody(root)
                bodies[key] = semantic
                return semantic
            }
            func record(_ c: Control, container: Int, cluster: [Control], paired: Bool) {
                let keys = Set(cluster.map(\.key))
                var recorded = false
                defer { if !recorded { uncertainControls = true } }
                guard let start = c.ancestors.firstIndex(of: container) else { return }
                for key in c.ancestors.dropFirst(start) {
                    // Do not borrow content across two action clusters.
                    guard Set((grouped[key] ?? []).map(\.key)).isSubset(of: keys) else { return }
                    let text = body(key)
                    guard !text.isEmpty else { continue }
                    let id = CardID(scope: scope, body: text)
                    let choices = cluster.filter(\.actionable)
                    let preferred = (policy.prefer + policy.allow).lazy.compactMap { label in
                        choices.first { $0.label == label }
                    }.first
                    // 只要同一张卡里没有两个同名的允许按钮就不算歧义；
                    // 不再要求"必须恰好有一个拒绝按钮"——那会让没配拒绝文案的卡永远不被按。
                    let allowLabels = choices.map(\.label)
                    let unambiguous = Set(allowLabels).count == allowLabels.count
                    let button = paired && unambiguous ? preferred : nil
                    let approval = button.map { Approval(card: id, label: $0.label) }
                    result.append(CardView(id: id, approval: approval))
                    anchors.append(key)
                    recorded = true
                    if let button, let reject = cluster.first(where: \.reject) {
                        bindings[id] = ApprovalBinding(button: button.key, reject: reject.key, body: key)
                    }
                    return
                }
            }
            // Bind the nearest complete control cluster first; an isolated allow
            // button can track presence, but it cannot produce an approval action.
            let possible = grouped.keys.sorted { a, b in
                let lhs = grouped[a] ?? [], rhs = grouped[b] ?? []
                if lhs.count != rhs.count { return lhs.count < rhs.count }
                return a > b // keys are allocated in tree preorder, deepest first for a shared branch
            }
            for key in possible {
                // 仍然要求同一组里有一个拒绝控件：这是"这是张确认卡"而不是
                // "正文里随便一个允许按钮"的唯一结构证据。拒绝按钮的数量不再限制。
                guard let cluster = grouped[key], let c = cluster.first(where: { !$0.reject }),
                      cluster.contains(where: \.reject),
                      cluster.allSatisfy({ !claimed.contains($0.key) }) else { continue }
                claimed.formUnion(cluster.map(\.key))
                record(c, container: key, cluster: cluster, paired: true)
            }
            for control in controls where !claimed.contains(control.key) {
                if let key = control.ancestors.first { record(control, container: key, cluster: [control], paired: false) }
                else { uncertainControls = true }
            }

            // 检查会话正文最新一条非空消息是否提示单轮步数上限/需要回复继续。
            if policy.autoContinue.enabled, !isGenerating, composer != nil {
                for row in transcriptRows {
                    let message = messageBody(row)
                    guard !message.all.isEmpty else { continue }
                    if !message.assistant.isEmpty, policy.autoContinue.matchesContinuePrompt(message.assistant) {
                        continuePrompt = ContinuePrompt(scope: scope, body: message.assistant)
                        continueAnchorKey = row.key
                    }
                    break
                }
            }
        }
        return InterpretedWindow(view: WindowView(id: window, selection: current?.0.id, complete: complete && !uncertainControls,
                                                  composerEmpty: composerEmpty, rows: uniqueRows.map { $0.0 },
                                                  cards: result, viewport: viewport,
                                                  isGenerating: isGenerating, continuePrompt: continuePrompt),
                                 selectionKey: current?.key, selectionProofKey: current?.proof,
                                 selectionRowKey: current?.rowKey, selectionOutlineKey: current?.outlineKey,
                                 composerKey: composer?.key,
                                 sendButtonKey: sendButton?.key,
                                 stopButtonKey: stopButton?.key,
                                 continueAnchorKey: continueAnchorKey,
                                 rowKeys: Dictionary(uniqueKeysWithValues: uniqueRows.map { ($0.0.id, $0.key) }),
                                 approvalKeys: bindings, anchors: anchors)
    }

    static func messageBody(_ root: InterfaceNode) -> (assistant: [String], all: [String]) {
        var assistant: [String] = []
        var all: [String] = []
        var size = 0
        func gather(_ node: InterfaceNode, depth: Int) {
            guard size <= 32768, depth <= 18,
                  !node.id.hasPrefix("tab_stop_"),
                  !node.id.hasPrefix(sidebarPrefix),
                  node.role != "AXOutline" else { return }
            if ["AXStaticText", "AXHeading", "AXTextArea"].contains(node.role) {
                var fields = Set<String>()
                for raw in node.text + [node.value].compactMap({ $0 }) {
                    let text = raw.trimmingCharacters(in: .whitespacesAndNewlines)
                    if !text.isEmpty, fields.insert(text).inserted {
                        all.append(text)
                        if node.role != "AXHeading" { assistant.append(text) }
                        size += text.utf8.count
                    }
                }
            }
            for child in node.children { gather(child, depth: depth + 1) }
        }
        gather(root, depth: 0)
        return (assistant, all)
    }

    static func cardBody(_ root: InterfaceNode) -> [String] {
        var parts: [String] = []
        var size = 0
        var truncated = false
        func gather(_ node: InterfaceNode, depth: Int) {
            guard size <= 32768, !node.id.hasPrefix("tab_stop_"),
                  !node.id.hasPrefix(sidebarPrefix), node.role != "AXOutline" else { return }
            guard depth <= 9 else { truncated = true; return }
            if ["AXStaticText", "AXHeading", "AXTextArea"].contains(node.role) {
                // AX often mirrors a node's own text in multiple attributes.
                // Keep document order and repeated text from distinct nodes.
                var fields = Set<String>()
                for raw in node.text + [node.value].compactMap({ $0 }) {
                    let text = raw.trimmingCharacters(in: .whitespacesAndNewlines)
                    if !text.isEmpty, fields.insert(text).inserted {
                        parts.append(text)
                        size += text.utf8.count
                    }
                }
            }
            for child in node.children { gather(child, depth: depth + 1) }
        }
        gather(root, depth: 0)
        return size <= 32768 && !truncated ? parts : []
    }
}
