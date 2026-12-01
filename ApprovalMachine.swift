import Foundation

// The reducer owns decisions, not AX handles, the clock, or timers. A snapshot either
// describes one exact window/conversation or provides no evidence about its cards.
struct Scope: Hashable {
    let window: Int
    let conversation: String
}

struct CardID: Hashable {
    let scope: Scope
    let body: [String]
}

struct Approval: Equatable {
    let card: CardID
    let label: String
}

struct CardView {
    let id: CardID
    let approval: Approval?   // Absence of an actionable button is not absence of the card.
    var presentation: Int? = nil // AX container identity, useful only as evidence of continuity.
}

struct RowView {
    let id: String
    let attention: Bool
    let actionable: Bool
}

struct WindowView {
    let id: Int
    let selection: String?
    let complete: Bool
    let composerEmpty: Bool   // False also means unknown or focused.
    let rows: [RowView]
    var cards: [CardView]
    let viewport: [Double]?   // nil = cannot safely interpret a disappearing card.

    var scope: Scope? { selection.map { Scope(window: id, conversation: $0) } }
    func row(_ id: String) -> RowView? { rows.first { $0.id == id } }
}

struct Snapshot {
    // nil means no authoritative window inventory; [] means the process really has no windows.
    let windows: [WindowView]?

    func window(_ id: Int) -> WindowView? { windows?.first { $0.id == id } }
    func lost(_ scope: Scope) -> Bool {
        guard let windows else { return false }
        guard let window = windows.first(where: { $0.id == scope.window }) else { return true }
        return window.selection.map { $0 != scope.conversation } ?? false
    }
}

struct MachineOptions {
    var follow = true
    var switchBack = true
    var dryRun = false
    var once = false
    var followCooldown: Double = 120
    var followIdleBackoff: Double = 600
}

struct Navigation: Equatable {
    let from: Scope
    let to: String
    let returning: Bool
}

enum Action: Equatable {
    case press(Approval)
    case navigate(Navigation)
}

enum DispatchFailure: Equatable {
    case stale
    case rejected
}

struct Delay {
    let press: Double
    let navigation: Double
}

struct StepTiming {
    enum Stage: String {
        case switchRequest = "发现徽标→切换复核"
        case arrival = "切换请求→选中目标"
        case cardReady = "选中目标→首张可按卡片"
        case pressRequest = "发现卡片→按压复核"
    }

    let stage: Stage
    let startedAt: Double
}

struct Step {
    var action: Action? = nil
    var message: String? = nil
    var done = false
    var rescan = false
    var timings: [StepTiming] = []
}

struct ApprovalMachine {
    private struct Trip {
        let origin: Scope
        let target: Scope
        let discoveredAt: Double
        var switchRequestedAt: Double? = nil
        var arrivedAt: Double? = nil
        var end: Double = 0
        var quietUntil: Double = 0
        var sawCard = false
        var stopAfterReturn = false
    }

    private struct PressPlan {
        let approval: Approval
        let presentation: Int?
        let viewport: [Double]?
        let trip: Trip?
        let discoveredAt: Double
        let due: Double
    }

    private struct PressAttempt {
        let plan: PressPlan
        let deadline: Double
        var absentSince: Double?
        var continuous = true
        // Keep mutations seen on earlier ticks, even if they vanish by the timeout.
        var related = Set<CardID>()
    }

    private enum State {
        case idle
        case pressScheduled(PressPlan)
        case verifyingPress(PressAttempt)
        case followScheduled(Trip, due: Double, deadline: Double)
        case awaitingArrival(Trip, deadline: Double)
        case visiting(Trip)
        case returnScheduled(Trip, due: Double, deadline: Double)
        case verifyingReturn(Trip, deadline: Double)
        case finished
    }

    private enum Suppression {
        case retry(at: Double)
        case untilGone(absentSince: Double?)
    }

    // The macOS adapter can spend up to five seconds reading a large tree. An
    // action still needs room for two complete observations, not just timer ticks.
    private static let refreshBudget = 6.0
    private static let verificationBudget = 12.0
    // A second complete observation is still required even with zero user delay.
    private static let recheckGap = 0.12
    private static let activePoll = 0.15

    private let options: MachineOptions
    private var state: State = .idle
    private var suppressed: [CardID: Suppression] = [:]
    private var followAfter: [Scope: Double] = [:]
    private var navigationQuietUntil: [Int: Double] = [:]

    init(_ options: MachineOptions) { self.options = options }

    var idle: Bool {
        if case .idle = state { return true }
        return false
    }

    func wakeInterval(now: Double, idleInterval: Double) -> Double {
        let active = min(Self.activePoll, idleInterval)
        switch state {
        case .idle, .finished: return idleInterval
        case .pressScheduled(let plan):
            return scheduledWake(due: plan.due, now: now, active: active)
        case .followScheduled(_, let due, _), .returnScheduled(_, let due, _):
            return scheduledWake(due: due, now: now, active: active)
        default: return active
        }
    }

    private func scheduledWake(due: Double, now: Double, active: Double) -> Double {
        // Aim at the scheduled instant instead of adding another poll period.
        // A failed recheck retains ordinary active polling, not a busy loop.
        let remaining = due - now
        return remaining > 0 ? max(0.015, min(active, remaining)) : active
    }

    var activeWindowID: Int? {
        switch state {
        case .pressScheduled(let plan): return plan.approval.card.scope.window
        case .verifyingPress(let attempt): return attempt.plan.approval.card.scope.window
        case .followScheduled(let trip, _, _), .awaitingArrival(let trip, _), .visiting(let trip),
             .returnScheduled(let trip, _, _), .verifyingReturn(let trip, _): return trip.origin.window
        case .idle, .finished: return nil
        }
    }

    // Idle scanning can stop at the first eligible card in traversal order.
    // Other window ids must still be returned as unobserved, not closed.
    func hasReadyApproval(in window: WindowView, now: Double) -> Bool {
        idle && window.complete && window.scope != nil && nextCard(window, now: now) != nil
    }

    // A verified --once survives loss of the AX session while restoring the view.
    // There is no longer a valid window to restore, so nothing further is sent.
    mutating func sessionEnded() -> Step {
        switch state {
        case .visiting(let trip), .returnScheduled(let trip, _, _), .verifyingReturn(let trip, _):
            if trip.stopAfterReturn { return finish(trip, message: "Gemini 会话已结束，不再尝试切回") }
        case .finished: return Step(done: true)
        default: break
        }
        self = ApprovalMachine(options)
        return Step()
    }

    mutating func tick(_ snapshot: Snapshot, now: Double, delay: Delay) -> Step {
        maintain(snapshot, now: now)
        switch state {
        case .idle:
            guard let windows = snapshot.windows else { return Step() }
            let readable = windows.filter { $0.complete && $0.scope != nil }
            for window in readable {
                guard let card = nextCard(window, now: now) else { continue }
                if options.dryRun {
                    suppressed[card.card] = .untilGone(absentSince: nil)
                    if options.once { state = .finished }
                    return Step(message: "dry-run：发现可按的确认卡「\(card.label)」", done: options.once)
                }
                if schedulePress(card, in: window, trip: nil, now: now, delay: delay) { return Step() }
            }
            guard options.follow, !options.dryRun else { return Step() }
            for window in readable where now >= (navigationQuietUntil[window.id] ?? 0) {
                guard let origin = window.scope, window.cards.isEmpty,
                      window.row(origin.conversation)?.actionable == true else { continue }
                if let row = window.rows.first(where: { row in
                    let target = Scope(window: window.id, conversation: row.id)
                    return target != origin && row.actionable && row.attention
                        && now >= (followAfter[target] ?? 0)
                }) {
                    let target = Scope(window: window.id, conversation: row.id)
                    let due = now + max(Self.recheckGap, delay.navigation)
                    let trip = Trip(origin: origin, target: target, discoveredAt: now)
                    state = .followScheduled(trip, due: due, deadline: due + Self.refreshBudget)
                    return Step()
                }
            }
            return Step()

        case let .pressScheduled(plan):
            let scope = plan.approval.card.scope
            if snapshot.lost(scope) {
                if let trip = plan.trip { return finish(trip, message: "会话已变化，不自动切回") }
                return reset()
            }
            if now >= plan.due + Self.refreshBudget { return resume(plan.trip, now: now) }
            guard let window = snapshot.window(scope.window), window.scope == scope, window.complete else { return Step() }
            let matches = window.cards.filter { $0.id == plan.approval.card }
            let sameViewport = plan.viewport == nil || window.viewport == plan.viewport
            guard matches.count == 1, matches[0].approval == plan.approval,
                  matches[0].presentation == plan.presentation, sameViewport else {
                return resume(plan.trip, now: now)
            }
            guard now >= plan.due else { return Step() }
            state = .verifyingPress(PressAttempt(plan: plan, deadline: now + Self.verificationBudget))
            return Step(action: .press(plan.approval), timings: [StepTiming(stage: .pressRequest, startedAt: plan.discoveredAt)])

        case .verifyingPress(var attempt):
            let plan = attempt.plan
            let card = plan.approval.card
            if snapshot.lost(card.scope) {
                suppressUncertain(attempt)
                if let trip = plan.trip { return finish(trip, message: "按压未确认：会话或窗口已变化，不自动切回") }
                return reset("按压未确认：会话或窗口已变化")
            }
            let window = snapshot.window(card.scope.window)
            let readable = window?.scope == card.scope && window?.complete == true
            let cards = readable ? window?.cards ?? [] : []
            let exact = cards.filter { $0.id == card }
            let matchingPresentation = exact.count == 1 && exact[0].presentation == plan.presentation
            if let token = plan.presentation {
                attempt.related.formUnion(cards.filter { $0.presentation == token && $0.id != card }.map(\.id))
            }
            let sameViewport = plan.viewport == nil || window?.viewport == plan.viewport
            // Scrolling, a recycled element, or a second identical card may all
            // make a still-pending confirmation look like it went away.
            if readable, !sameViewport || !attempt.related.isEmpty || (!exact.isEmpty && !matchingPresentation) {
                attempt.continuous = false
            }
            if now <= attempt.deadline, readable, sameViewport, attempt.continuous, exact.isEmpty {
                if let since = attempt.absentSince, now - since >= 0.30 {
                    return resume(plan.trip, now: now, completed: true, message: "已确认卡片消失「\(plan.approval.label)」")
                }
                attempt.absentSince = attempt.absentSince ?? now
                state = .verifyingPress(attempt)
                return Step()
            }
            if now >= attempt.deadline {
                if matchingPresentation, attempt.continuous, sameViewport {
                    suppressed[card] = .retry(at: now + 8)
                    return resume(plan.trip, now: now, message: "按压未确认：卡片仍在，退避后才重试")
                }
                suppressUncertain(attempt)
                return resume(plan.trip, now: now, message: "按压未确认：无法判定卡片是否消失")
            }
            attempt.absentSince = nil
            state = .verifyingPress(attempt)
            return Step()

        case .followScheduled(var trip, let due, let deadline):
            if snapshot.lost(trip.origin) || now >= deadline { return reset() }
            guard let w = snapshot.window(trip.origin.window), w.complete, w.scope == trip.origin else { return Step() }
            guard w.cards.isEmpty, w.row(trip.origin.conversation)?.actionable == true,
                  let row = w.row(trip.target.conversation), row.attention, row.actionable else { return reset() }
            guard now >= due else { return Step() }
            followAfter[trip.target] = now + options.followCooldown
            trip.switchRequestedAt = now
            state = .awaitingArrival(trip, deadline: now + Self.refreshBudget)
            return Step(action: .navigate(Navigation(from: trip.origin, to: trip.target.conversation, returning: false)),
                        message: "尝试切到待处理会话", timings: [StepTiming(stage: .switchRequest, startedAt: trip.discoveredAt)])

        case let .awaitingArrival(trip, deadline):
            if let w = snapshot.window(trip.target.window), w.complete, w.scope == trip.target, now <= deadline {
                var visit = trip
                visit.arrivedAt = now
                visit.quietUntil = now + 4
                visit.end = now + 20
                state = .visiting(visit)
                // If Gemini already exposed the card on arrival, this is the
                // first observation. Dispatch still needs an unchanged second one.
                var timings = trip.switchRequestedAt.map { [StepTiming(stage: .arrival, startedAt: $0)] } ?? []
                if let candidate = nextCard(w, now: now) {
                    visit.sawCard = true
                    let arrival = takeArrivalTiming(&visit)
                    if schedulePress(candidate, in: w, trip: visit, now: now, delay: delay) {
                        timings += arrival
                    }
                }
                return Step(message: "已到达待处理会话", timings: timings)
            }
            if now >= deadline || (snapshot.lost(trip.origin) && snapshot.lost(trip.target)) {
                deferNavigation(in: trip.origin.window, now: now)
                return reset("未确认到达目标，结束本次切换")
            }
            return Step()

        case .visiting(var trip):
            if snapshot.lost(trip.target) { return finish(trip, message: "会话已变化，不自动切回") }
            if let window = snapshot.window(trip.target.window), window.complete, window.scope == trip.target {
                if !window.cards.isEmpty { trip.sawCard = true; state = .visiting(trip) }
                if !trip.stopAfterReturn, now < trip.end, let card = nextCard(window, now: now) {
                    let timings = takeArrivalTiming(&trip)
                    if schedulePress(card, in: window, trip: trip, now: now, delay: delay) { return Step(timings: timings) }
                }
            }
            guard trip.stopAfterReturn || now >= min(trip.quietUntil, trip.end) else { return Step() }
            let retry = trip.sawCard ? options.followCooldown : max(options.followCooldown, options.followIdleBackoff)
            followAfter[trip.target] = now + retry
            let message = trip.sawCard ? nil : "目标未发现确认卡，延长自动切换退避"
            guard options.switchBack else { return finish(trip, message: message) }
            let due = now + max(Self.recheckGap, delay.navigation)
            state = .returnScheduled(trip, due: due, deadline: due + Self.refreshBudget)
            return Step(message: message)

        case let .returnScheduled(trip, due, deadline):
            if snapshot.lost(trip.target) || now >= deadline { return finish(trip, message: "未自动切回：原访问信息已变化或不可读") }
            guard let w = snapshot.window(trip.target.window), w.complete, w.scope == trip.target else { return Step() }
            guard w.row(trip.origin.conversation)?.actionable == true else {
                return finish(trip, message: "未自动切回：输入框正在使用或原会话不可用")
            }
            // A late card belongs to the same visit. Don't leave before processing it.
            if !trip.stopAfterReturn, now < trip.end, let card = nextCard(w, now: now) {
                var extended = trip
                extended.sawCard = true
                let timings = takeArrivalTiming(&extended)
                if schedulePress(card, in: w, trip: extended, now: now, delay: delay) { return Step(timings: timings) }
            }
            guard now >= due else { return Step() }
            state = .verifyingReturn(trip, deadline: now + Self.refreshBudget)
            return Step(action: .navigate(Navigation(from: trip.target, to: trip.origin.conversation, returning: true)))

        case let .verifyingReturn(trip, deadline):
            if let w = snapshot.window(trip.origin.window), w.complete, w.scope == trip.origin, now <= deadline {
                return finish(trip, message: "已切回原会话")
            }
            if now >= deadline || (snapshot.lost(trip.origin) && snapshot.lost(trip.target)) {
                deferNavigation(in: trip.origin.window, now: now)
                return finish(trip, message: "未确认切回原会话")
            }
            return Step()

        case .finished: return Step(done: true)
        }
    }

    // Only a sent (possibly uncertain) AX action can enter verification. A stale
    // preflight or a definite provider rejection isn't a disappearing-card event.
    mutating func dispatchFailed(_ action: Action, reason: DispatchFailure, now: Double) -> Step {
        switch (state, action) {
        case let (.verifyingPress(attempt), .press(given)) where attempt.plan.approval == given:
            let plan = attempt.plan
            if reason == .rejected {
                suppressed[given.card] = .retry(at: now + 8)
                return resume(plan.trip, now: now, message: "按压被辅助功能接口拒绝，退避后再检查")
            }
            // A stale dispatch could reflect a manual switch that came and went
            // between snapshots. Do not restore a view we no longer own.
            if let trip = plan.trip { return finish(trip, message: "已取消按压及切回：界面在发出动作前变化") }
            return reset("已取消按压：界面在发出动作前变化")
        case let (.awaitingArrival(trip, _), .navigate(n)) where n.from == trip.origin && n.to == trip.target.conversation && !n.returning:
            return reset(reason == .rejected ? "切换被辅助功能接口拒绝" : "已取消切换：界面在发出动作前变化")
        case let (.verifyingReturn(trip, _), .navigate(n)) where n.from == trip.target && n.to == trip.origin.conversation && n.returning:
            return finish(trip, message: reason == .rejected ? "切回被辅助功能接口拒绝" : "已取消切回：界面在发出动作前变化")
        default: return Step()
        }
    }

    private mutating func suppressUncertain(_ attempt: PressAttempt) {
        for id in attempt.related.union([attempt.plan.approval.card]) {
            suppressed[id] = .untilGone(absentSince: nil)
        }
    }

    private mutating func deferNavigation(in window: Int, now: Double) {
        // An AX command may arrive after timing out. Do not launch a second
        // navigation in the same window immediately or claim ownership of the late one.
        navigationQuietUntil[window] = now + Self.refreshBudget
    }

    private func nextCard(_ w: WindowView, now: Double) -> Approval? {
        let counts = Dictionary(grouping: w.cards, by: \.id)
        return w.cards.compactMap(\.approval).first { approval in
            guard counts[approval.card]?.count == 1 else { return false }
            switch suppressed[approval.card] {
            case .none: return true
            case .retry(let at): return now >= at
            case .untilGone: return false
            }
        }
    }

    private mutating func maintain(_ snapshot: Snapshot, now: Double) {
        guard let windows = snapshot.windows else { return }
        let open = Set(windows.map(\.id))
        navigationQuietUntil = navigationQuietUntil.filter { open.contains($0.key) && now < $0.value }
        followAfter = followAfter.filter { open.contains($0.key.window) && now < $0.value }
        for (card, suppression) in suppressed {
            guard open.contains(card.scope.window) else { suppressed.removeValue(forKey: card); continue }
            // 只看窗口是否完整、会话是否还是原来那个；viewport 变化不再妨碍清理，
            // 否则追加输出/滚动一次就会让同内容的卡片被永久静音。
            guard let w = snapshot.window(card.scope.window), w.complete, w.scope == card.scope else { continue }
            let present = w.cards.contains { $0.id == card }
            switch suppression {
            case .retry(let at):
                if !present || now >= at { suppressed.removeValue(forKey: card) }
            case .untilGone(let since):
                guard !present else {
                    if since != nil { suppressed[card] = .untilGone(absentSince: nil) }
                    continue
                }
                if let since, now - since >= 0.30 { suppressed.removeValue(forKey: card) }
                else { suppressed[card] = .untilGone(absentSince: since ?? now) }
            }
        }
    }

    private func takeArrivalTiming(_ trip: inout Trip) -> [StepTiming] {
        guard let arrivedAt = trip.arrivedAt else { return [] }
        trip.arrivedAt = nil
        return [StepTiming(stage: .cardReady, startedAt: arrivedAt)]
    }

    private mutating func schedulePress(_ approval: Approval, in window: WindowView, trip: Trip?, now: Double, delay: Delay) -> Bool {
        // viewport 只是"界面没动过"的旁证；读不到就不当证据，不再当成拒按的理由。
        guard let card = window.cards.first(where: { $0.approval == approval }) else { return false }
        state = .pressScheduled(PressPlan(approval: approval, presentation: card.presentation, viewport: window.viewport,
                                         trip: trip, discoveredAt: now, due: now + max(Self.recheckGap, delay.press)))
        return true
    }

    private mutating func resume(_ trip: Trip?, now: Double, completed: Bool = false, message: String? = nil) -> Step {
        if var visit = trip {
            visit.quietUntil = now + 0.75
            visit.stopAfterReturn = completed && options.once
            state = .visiting(visit)
            return Step(message: message, rescan: true)
        }
        if completed && options.once { state = .finished; return Step(message: message, done: true) }
        return reset(message)
    }

    private mutating func finish(_ trip: Trip, message: String?) -> Step {
        if trip.stopAfterReturn { state = .finished; return Step(message: message, done: true) }
        return reset(message)
    }

    private mutating func reset(_ message: String? = nil) -> Step {
        state = .idle
        return Step(message: message, rescan: true)
    }
}

/// Do not let the first window in the provider's list consume every idle scan.
/// During an operation, only its window needs a full tree; the window inventory
/// remains authoritative for closure even if other trees have not been sampled.
struct WindowScanOrder {
    private var lastFirst: Int?

    mutating func idleOrder(_ ids: [Int]) -> [Int] {
        guard !ids.isEmpty else { lastFirst = nil; return [] }
        let start = lastFirst.flatMap { ids.firstIndex(of: $0) }.map { ($0 + 1) % ids.count } ?? 0
        lastFirst = ids[start]
        return Array(ids[start...]) + ids[..<start]
    }
}
