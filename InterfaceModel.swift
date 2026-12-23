import Foundation

struct LabelPolicy {
    var allow = ["允许", "允许一次", "在此对话中允许", "允许在此对话中使用", "始终允许", "Allow", "Allow once", "Allow for this chat", "Always allow"]
    var deny = ["拒绝", "不允许", "取消", "删除", "移除", "卸载", "重置", "Deny", "Don't allow", "Cancel", "Delete", "Remove", "Reset", "Uninstall"]
    var prefer = ["在此对话中允许", "允许在此对话中使用", "Allow for this chat", "始终允许", "Always allow", "允许一次", "Allow once", "允许", "Allow"]
    var reject = ["拒绝", "不允许", "Deny", "Don't allow"]
    var attention = ["需要注意", "Needs attention"]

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

    func needsAttention(_ text: [String]) -> Bool {
        text.contains { s in
            attention.contains { marker in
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
        var rows: [(RowView, key: Int, proof: Int?, rowKey: Int?, outlineKey: Int?)] = []
        var controls: [Control] = []
        var composers: [InterfaceNode] = []
        func inspect(_ node: InterfaceNode, ancestry: [InterfaceNode]) {
            nodes[node.key] = node
            let row = ancestry.last { $0.role == "AXRow" }
            if node.role == "AXButton", node.id.hasPrefix(sidebarPrefix), node.id.count > sidebarPrefix.count {
                let proof = node.selected ? node.key : (row?.selected == true ? row?.key : nil)
                let outline = ancestry.last { $0.role == "AXOutline" }
                rows.append((RowView(id: node.id, attention: policy.needsAttention(node.text), actionable: node.actionable),
                             node.key, proof, row?.key, outline?.key))
                return
            }
            if node.role == "AXTextArea", row == nil { composers.append(node) }
            if node.role == "AXButton", node.id.hasPrefix("tab_stop_"), row != nil,
               ancestry.contains(where: { $0.role == "AXScrollArea" }),
               !ancestry.contains(where: { ["AXOutline", "AXSheet", "AXDialog"].contains($0.role) }) {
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
        var result: [CardView] = []
        var bindings: [CardID: ApprovalBinding] = [:]
        var anchors: [Int] = []
        var uncertainControls = false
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
        }
        return InterpretedWindow(view: WindowView(id: window, selection: current?.0.id, complete: complete && !uncertainControls,
                                                  composerEmpty: composerEmpty, rows: uniqueRows.map { $0.0 },
                                                  cards: result, viewport: viewport),
                                 selectionKey: current?.key, selectionProofKey: current?.proof,
                                 selectionRowKey: current?.rowKey, selectionOutlineKey: current?.outlineKey,
                                 composerKey: composer?.key,
                                 rowKeys: Dictionary(uniqueKeysWithValues: uniqueRows.map { ($0.0.id, $0.key) }),
                                 approvalKeys: bindings, anchors: anchors)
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
