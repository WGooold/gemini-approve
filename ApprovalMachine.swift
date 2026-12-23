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

struct ContinuePrompt: Hashable {
    let scope: Scope
    let body: [String]
}

struct ContinueIntent: Equatable {
    let prompt: ContinuePrompt
    let message: String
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
    var inProgress: Bool = false
}

struct WindowView {
    let id: Int
    let selection: String?
    let complete: Bool
    let composerEmpty: Bool   // False also means unknown or focused.
    let rows: [RowView]
    var cards: [CardView]
    let viewport: [Double]?   // nil = cannot safely interpret a disappearing card.
    var isGenerating: Bool = false
    var continuePrompt: ContinuePrompt? = nil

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

struct ContinueTimingStats: Equatable {
    var samples: [Double] = []
    var windowSize: Int = 20
    var minSamples: Int = 5
    var ratio: Double = 0.5
    var floorSeconds: Double = 300
    var ceilingSeconds: Double = 900

    var effectiveMinRunSeconds: Double {
        let floor = max(0, floorSeconds)
        guard samples.count >= minSamples, !samples.isEmpty else { return floor }
        let sorted = samples.sorted()
        let mid = sorted.count / 2
        let median = sorted.count.isMultiple(of: 2)
            ? (sorted[mid - 1] + sorted[mid]) / 2.0
            : sorted[mid]
        let ceiling = max(floor, ceilingSeconds)
        return min(max(median * ratio, floor), ceiling)
    }

    mutating func record(_ duration: Double) {
        guard duration.isFinite, duration > 0 else { return }
        samples.append(duration)
        if samples.count > max(1, windowSize) {
            samples.removeFirst(samples.count - max(1, windowSize))
        }
    }
}

struct MachineOptions {
    var follow = true
    var switchBack = true
    var dryRun = false
    var once = false
    var followCooldown: Double = 120
    var followIdleBackoff: Double = 600
    var autoContinue = false
    var checkOnComplete = true
    var continueMinRunSeconds: Double = 300
    var continueAdaptiveMinRun = true
    var continueMaxMinRunSeconds: Double = 900
    var continueAdaptiveRatio: Double = 0.5
    var continueAdaptiveMinSamples = 5
    var continueAdaptiveWindow = 20
    var continueMessage = "继续"
    var continueCooldown: Double = 20
    var continueMaxConsecutive = 10
}

struct Navigation: Equatable {
    let from: Scope
    let to: String
    let returning: Bool
    var completionCheck: Bool = false
}

enum Action: Equatable {
    case press(Approval)
    case navigate(Navigation)
    case sendContinue(ContinueIntent)
}

enum DispatchFailure: Equatable {
    case stale
    case rejected
}

struct Delay {
    let press: Double
    let navigation: Double
    var sendContinue: Double = 1.2
}

struct StepTiming {
    enum Stage: String {
        case switchRequest = "发现徽标→切换复核"
        case arrival = "切换请求→选中目标"
        case cardReady = "选中目标→首张可按卡片"
        case pressRequest = "发现卡片→按压复核"
        case continueRequest = "发现步数上限→自动继续复核"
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
    var recordedContinueRun: Double? = nil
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
        var isCompletionCheck = false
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
    }

    private struct ContinuePlan {
        let intent: ContinueIntent
        let trip: Trip?
        let discoveredAt: Double
        let due: Double
    }

    private struct ContinueAttempt {
        let plan: ContinuePlan
        let deadline: Double
        var confirmedSince: Double?
    }

    private enum State {
        case idle
        case pressScheduled(PressPlan)
        case verifyingPress(PressAttempt)
        case continueScheduled(ContinuePlan)
        case verifyingContinue(ContinueAttempt)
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
    private static let refreshBudget = 15.0
    private static let verificationBudget = 12.0
    private static let consecutiveResetWindow = 600.0
    // A second complete observation is still required even with zero user delay.
    private static let recheckGap = 0.12
    private static let activePoll = 0.15

    private let options: MachineOptions
    private var state: State = .idle
    private var suppressed: [CardID: Suppression] = [:]
    private var suppressedContinues: [ContinuePrompt: Suppression] = [:]
    private var continueAfter: [Scope: Double] = [:]
    private var consecutiveContinues: [Scope: (count: Int, lastAt: Double)] = [:]
    private var followAfter: [Scope: Double] = [:]
    private var runningSince: [Scope: Double] = [:]
    private var lastRunDuration: [Scope: (duration: Double, endedAt: Double)] = [:]
    private var pendingCompletionChecks: [Scope] = []
    private var timingStats: ContinueTimingStats
    /// 连续"切过去没看到卡"的次数：用来给等待中的会话逐级放慢复查，
    /// 既不 10 分钟才看一次（真卡片会被晾着），也不每秒去抢视角。
    private var emptyVisits: [Scope: Int] = [:]
    private var navigationQuietUntil: [Int: Double] = [:]

    init(_ options: MachineOptions, initialTimingSamples: [Double] = []) {
        self.options = options
        var stats = ContinueTimingStats(
            samples: [],
            windowSize: options.continueAdaptiveWindow,
            minSamples: options.continueAdaptiveMinSamples,
            ratio: options.continueAdaptiveRatio,
            floorSeconds: options.continueMinRunSeconds,
            ceilingSeconds: options.continueMaxMinRunSeconds
        )
        for sample in initialTimingSamples { stats.record(sample) }
        self.timingStats = stats
    }

    var continueTimingSamples: [Double] { timingStats.samples }
    var effectiveMinRunSeconds: Double {
        options.continueAdaptiveMinRun ? timingStats.effectiveMinRunSeconds : options.continueMinRunSeconds
    }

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
        case .continueScheduled(let plan):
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

    /// 按会话找窗口：SwiftUI 换会话时可能重建窗口元素，身份会变，
    /// 但"哪个窗口显示着这个会话"始终是可观察的事实。
    private func windowShowing(_ conversation: String, _ snapshot: Snapshot) -> WindowView? {
        snapshot.windows?.first { $0.selection == conversation }
    }

    var activeWindowID: Int? {
        switch state {
        case .pressScheduled(let plan): return plan.approval.card.scope.window
        case .verifyingPress(let attempt): return attempt.plan.approval.card.scope.window
        case .continueScheduled(let plan): return plan.intent.prompt.scope.window
        case .verifyingContinue(let attempt): return attempt.plan.intent.prompt.scope.window
        case .followScheduled(let trip, _, _), .awaitingArrival(let trip, _), .visiting(let trip),
             .returnScheduled(let trip, _, _), .verifyingReturn(let trip, _): return trip.origin.window
        case .idle, .finished: return nil
        }
    }

    // Idle scanning can stop at the first eligible card in traversal order.
    // Other window ids must still be returned as unobserved, not closed.
    func hasReadyApproval(in window: WindowView, now: Double) -> Bool {
        idle && window.scope != nil && (nextCard(window, now: now) != nil || nextContinue(window, now: now) != nil)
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
        let samples = timingStats.samples
        self = ApprovalMachine(options, initialTimingSamples: samples)
        return Step()
    }

    mutating func tick(_ snapshot: Snapshot, now: Double, delay: Delay) -> Step {
        maintain(snapshot, now: now)
        switch state {
        case .idle:
            guard let windows = snapshot.windows else { return Step() }
            let readable = windows.filter { $0.scope != nil }
            for window in readable {
                guard let card = nextCard(window, now: now) else { continue }
                if options.dryRun {
                    suppressed[card.card] = .untilGone(absentSince: nil)
                    if options.once { state = .finished }
                    return Step(message: "dry-run：发现可按的确认卡「\(card.label)」", done: options.once)
                }
                if schedulePress(card, in: window, trip: nil, now: now, delay: delay) { return Step() }
            }
            for window in readable {
                guard let intent = nextContinue(window, now: now) else { continue }
                if options.dryRun {
                    suppressedContinues[intent.prompt] = .untilGone(absentSince: nil)
                    if options.once { state = .finished }
                    return Step(message: "dry-run：发现步数上限提示，将自动发送「\(intent.message)」", done: options.once)
                }
                scheduleContinue(intent, trip: nil, now: now, delay: delay)
                return Step()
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
                if options.autoContinue, options.checkOnComplete,
                   let target = pendingCompletionChecks.first(where: { candidate in
                       candidate.window == window.id && candidate != origin
                           && window.row(candidate.conversation)?.actionable == true
                           && window.row(candidate.conversation)?.inProgress == false
                   }) {
                    let due = now + max(Self.recheckGap, delay.navigation)
                    let trip = Trip(origin: origin, target: target, discoveredAt: now, isCompletionCheck: true)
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
            guard let window = snapshot.window(scope.window), window.scope == scope else { return Step() }
            let matches = window.cards.filter { $0.id == plan.approval.card }
            guard matches.count == 1, matches[0].approval == plan.approval else {
                return resume(plan.trip, now: now)
            }
            guard now >= plan.due else { return Step() }
            state = .verifyingPress(PressAttempt(plan: plan, deadline: now + Self.verificationBudget))
            return Step(action: .press(plan.approval), timings: [StepTiming(stage: .pressRequest, startedAt: plan.discoveredAt)])

        case .verifyingPress(var attempt):
            let plan = attempt.plan
            let card = plan.approval.card
            if snapshot.lost(card.scope) {
                if let trip = plan.trip { return finish(trip, message: "按压未确认：会话或窗口已变化，不自动切回") }
                return reset("按压未确认：会话或窗口已变化")
            }
            let window = snapshot.window(card.scope.window)
            let readable = window?.scope == card.scope
            let present = readable && (window?.cards.contains { $0.id == card } ?? true)
            if now <= attempt.deadline, readable, !present {
                if let since = attempt.absentSince, now - since >= 0.30 {
                    return resume(plan.trip, now: now, completed: true, message: "已确认卡片消失「\(plan.approval.label)」")
                }
                attempt.absentSince = attempt.absentSince ?? now
                state = .verifyingPress(attempt)
                return Step()
            }
            if now >= attempt.deadline {
                if readable, present {
                    suppressed[card] = .retry(at: now + 8)
                    return resume(plan.trip, now: now, message: "按压未确认：卡片仍在，退避后才重试")
                }
                // 判定不了就不下结论，也不静音：下次观察再决定。
                return resume(plan.trip, now: now, message: "按压未确认：本次观察不足以判断卡片是否消失")
            }
            attempt.absentSince = nil
            state = .verifyingPress(attempt)
            return Step()

        case let .continueScheduled(plan):
            let scope = plan.intent.prompt.scope
            if snapshot.lost(scope) {
                if let trip = plan.trip { return finish(trip, message: "会话已变化，不自动切回") }
                return reset()
            }
            if now >= plan.due + Self.refreshBudget { return resume(plan.trip, now: now) }
            guard let window = snapshot.window(scope.window), window.scope == scope else { return Step() }
            guard window.cards.isEmpty, !window.isGenerating, window.composerEmpty,
                  window.continuePrompt == plan.intent.prompt else {
                return resume(plan.trip, now: now)
            }
            guard now >= plan.due else { return Step() }
            state = .verifyingContinue(ContinueAttempt(plan: plan, deadline: now + Self.verificationBudget))
            return Step(action: .sendContinue(plan.intent),
                        timings: [StepTiming(stage: .continueRequest, startedAt: plan.discoveredAt)])

        case .verifyingContinue(var attempt):
            let plan = attempt.plan
            let prompt = plan.intent.prompt
            let scope = prompt.scope
            if snapshot.lost(scope) {
                if let trip = plan.trip { return finish(trip, message: "自动继续未确认：会话或窗口已变化，不自动切回") }
                return reset("自动继续未确认：会话或窗口已变化")
            }
            let window = snapshot.window(scope.window)
            let readable = window?.scope == scope
            let progressed = readable && ((window?.isGenerating == true) || (window?.continuePrompt != prompt))
            if now <= attempt.deadline, progressed {
                if let since = attempt.confirmedSince, now - since >= 0.30 {
                    suppressedContinues[prompt] = .untilGone(absentSince: nil)
                    continueAfter[scope] = now + options.continueCooldown
                    let prev = consecutiveContinues[scope]
                    let nextCount = (prev.map { now - $0.lastAt <= Self.consecutiveResetWindow ? $0.count : 0 } ?? 0) + 1
                    consecutiveContinues[scope] = (nextCount, now)
                    var recorded: Double? = nil
                    if let last = lastRunDuration.removeValue(forKey: scope), now - last.endedAt <= 180 {
                        timingStats.record(last.duration)
                        recorded = last.duration
                    }
                    var step = resume(plan.trip, now: now, completed: true,
                                      message: "已自动发送「\(plan.intent.message)」（连续第 \(nextCount) 次）")
                    step.recordedContinueRun = recorded
                    return step
                }
                attempt.confirmedSince = attempt.confirmedSince ?? now
                state = .verifyingContinue(attempt)
                return Step()
            }
            if now >= attempt.deadline {
                let retryWait = max(8.0, options.continueCooldown)
                suppressedContinues[prompt] = .retry(at: now + retryWait)
                return resume(plan.trip, now: now, message: "自动继续未确认：界面未开始生成，\(Int(retryWait)) 秒后再检查")
            }
            attempt.confirmedSince = nil
            state = .verifyingContinue(attempt)
            return Step()

        case .followScheduled(var trip, let due, let deadline):
            if snapshot.lost(trip.origin) || now >= deadline { return reset() }
            guard let w = snapshot.window(trip.origin.window), w.scope == trip.origin else { return Step() }
            guard w.cards.isEmpty, w.row(trip.origin.conversation)?.actionable == true,
                  let row = w.row(trip.target.conversation), row.actionable,
                  (trip.isCompletionCheck ? !row.inProgress : row.attention) else {
                if trip.isCompletionCheck { pendingCompletionChecks.removeAll { $0 == trip.target } }
                return reset()
            }
            guard now >= due else { return Step() }
            if trip.isCompletionCheck {
                pendingCompletionChecks.removeAll { $0 == trip.target }
            } else {
                followAfter[trip.target] = now + options.followCooldown
            }
            trip.switchRequestedAt = now
            state = .awaitingArrival(trip, deadline: now + Self.refreshBudget)
            return Step(action: .navigate(Navigation(from: trip.origin, to: trip.target.conversation, returning: false, completionCheck: trip.isCompletionCheck)),
                        message: trip.isCompletionCheck ? "尝试切到刚结束的会话检查" : "尝试切到待处理会话",
                        timings: [StepTiming(stage: .switchRequest, startedAt: trip.discoveredAt)])

        case let .awaitingArrival(trip, deadline):
            if let w = windowShowing(trip.target.conversation, snapshot) ?? snapshot.window(trip.target.window).flatMap({ $0.scope == trip.target ? $0 : nil }),
               now <= deadline {
                var visit = trip
                visit.arrivedAt = now
                visit.quietUntil = now + (trip.isCompletionCheck ? 2 : 4)
                visit.end = now + 20
                state = .visiting(visit)
                // If Gemini already exposed the card on arrival, this is the
                // first observation. Dispatch still needs an unchanged second one.
                var timings = trip.switchRequestedAt.map { [StepTiming(stage: .arrival, startedAt: $0)] } ?? []
                if let candidate = nextCard(w, now: now) {
                    visit.sawCard = true
                    emptyVisits[trip.target] = 0
                    let arrival = takeArrivalTiming(&visit)
                    if schedulePress(candidate, in: w, trip: visit, now: now, delay: delay) {
                        timings += arrival
                    }
                } else if let intent = nextContinue(w, now: now) {
                    visit.sawCard = true
                    emptyVisits[trip.target] = 0
                    scheduleContinue(intent, trip: visit, now: now, delay: delay)
                }
                return Step(message: trip.isCompletionCheck ? "已到达刚结束的会话" : "已到达待处理会话", timings: timings)
            }
            if now >= deadline || (snapshot.lost(trip.origin) && snapshot.lost(trip.target)) {
                let observed: String
                if let w = snapshot.window(trip.target.window) {
                    let rows = w.rows.prefix(3).map { $0.id.replacingOccurrences(of: "sidebar.conversation.", with: "") }
                    observed = "选择=\(w.selection?.replacingOccurrences(of: "sidebar.conversation.", with: "") ?? "nil") 行=\(w.rows.count) 前几行=\(rows)"
                } else {
                    observed = "快照里没有窗口 \(trip.target.window)（现有 \(snapshot.windows?.map(\.id) ?? [])）"
                }
                followAfter[trip.target] = now + 20
                deferNavigation(in: trip.origin.window, now: now)
                return reset("未确认到达目标，结束本次切换（目标=\(trip.target.conversation.replacingOccurrences(of: "sidebar.conversation.", with: "")) \(observed)）")
            }
            return Step()

        case .visiting(var trip):
            if snapshot.lost(trip.target) { return finish(trip, message: "会话已变化，不自动切回") }
            if let window = snapshot.window(trip.target.window), window.scope == trip.target {
                if !window.cards.isEmpty { trip.sawCard = true; state = .visiting(trip) }
                if !trip.stopAfterReturn, now < trip.end, let card = nextCard(window, now: now) {
                    let timings = takeArrivalTiming(&trip)
                    if schedulePress(card, in: window, trip: trip, now: now, delay: delay) { return Step(timings: timings) }
                }
                if !trip.stopAfterReturn, now < trip.end, let intent = nextContinue(window, now: now) {
                    trip.sawCard = true
                    scheduleContinue(intent, trip: trip, now: now, delay: delay)
                    return Step()
                }
            }
            guard trip.stopAfterReturn || now >= min(trip.quietUntil, trip.end) else { return Step() }
            let message: String?
            if trip.isCompletionCheck {
                message = trip.sawCard ? nil : "刚结束的会话无需继续，准备切回"
            } else {
                let attempt = emptyVisits[trip.target, default: 0]
                let ladder = [30.0, 60.0, 120.0, max(120.0, options.followIdleBackoff)]
                let retry = trip.sawCard ? options.followCooldown : ladder[min(attempt, ladder.count - 1)]
                emptyVisits[trip.target] = trip.sawCard ? 0 : attempt + 1
                followAfter[trip.target] = now + retry
                message = trip.sawCard ? nil : "目标未发现确认卡，\(Int(retry)) 秒后再看"
            }
            guard options.switchBack else { return finish(trip, message: message) }
            let due = now + max(Self.recheckGap, delay.navigation)
            state = .returnScheduled(trip, due: due, deadline: due + Self.refreshBudget)
            return Step(message: message)

        case let .returnScheduled(trip, due, deadline):
            if snapshot.lost(trip.target) || now >= deadline { return finish(trip, message: "未自动切回：原访问信息已变化或不可读") }
            guard let w = snapshot.window(trip.target.window), w.scope == trip.target else { return Step() }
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
            if let w = snapshot.window(trip.origin.window), w.scope == trip.origin, now <= deadline {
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
        case let (.verifyingContinue(attempt), .sendContinue(given)) where attempt.plan.intent == given:
            let plan = attempt.plan
            if reason == .rejected {
                let retryWait = max(8.0, options.continueCooldown)
                suppressedContinues[given.prompt] = .retry(at: now + retryWait)
                return resume(plan.trip, now: now, message: "自动发送被辅助功能接口拒绝，退避后再检查")
            }
            if let trip = plan.trip { return finish(trip, message: "已取消自动继续及切回：界面在发出动作前变化") }
            return reset("已取消自动继续：界面在发出动作前变化")
        case let (.awaitingArrival(trip, _), .navigate(n)) where n.from == trip.origin && n.to == trip.target.conversation && !n.returning:
            return reset(reason == .rejected ? "切换被辅助功能接口拒绝" : "已取消切换：界面在发出动作前变化")
        case let (.verifyingReturn(trip, _), .navigate(n)) where n.from == trip.target && n.to == trip.origin.conversation && n.returning:
            return finish(trip, message: reason == .rejected ? "切回被辅助功能接口拒绝" : "已取消切回：界面在发出动作前变化")
        default: return Step()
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

    private func nextContinue(_ w: WindowView, now: Double) -> ContinueIntent? {
        guard options.autoContinue, !options.continueMessage.isEmpty,
              let scope = w.scope, w.cards.isEmpty, !w.isGenerating, w.composerEmpty,
              let prompt = w.continuePrompt, prompt.scope == scope else { return nil }
        guard now >= (continueAfter[scope] ?? 0) else { return nil }
        if let record = consecutiveContinues[scope], now - record.lastAt <= Self.consecutiveResetWindow,
           record.count >= options.continueMaxConsecutive { return nil }
        switch suppressedContinues[prompt] {
        case .none: break
        case .retry(let at): guard now >= at else { return nil }
        case .untilGone: return nil
        }
        return ContinueIntent(prompt: prompt, message: options.continueMessage)
    }

    private mutating func maintain(_ snapshot: Snapshot, now: Double) {
        guard let windows = snapshot.windows else { return }
        let open = Set(windows.map(\.id))
        navigationQuietUntil = navigationQuietUntil.filter { open.contains($0.key) && now < $0.value }
        followAfter = followAfter.filter { open.contains($0.key.window) && now < $0.value }
        runningSince = runningSince.filter { open.contains($0.key.window) }
        lastRunDuration = lastRunDuration.filter { open.contains($0.key.window) && now - $0.value.endedAt <= 180 }
        pendingCompletionChecks.removeAll { !open.contains($0.window) }
        for window in windows where window.scope != nil {
            for row in window.rows {
                let scope = Scope(window: window.id, conversation: row.id)
                let active = row.inProgress || (window.selection == row.id && window.isGenerating)
                if window.selection == row.id {
                    pendingCompletionChecks.removeAll { $0 == scope }
                }
                if active {
                    if runningSince[scope] == nil { runningSince[scope] = now }
                    pendingCompletionChecks.removeAll { $0 == scope }
                } else if let startedAt = runningSince.removeValue(forKey: scope) {
                    let elapsed = now - startedAt
                    if elapsed >= 10 {
                        lastRunDuration[scope] = (elapsed, now)
                    }
                    if options.autoContinue, options.checkOnComplete,
                       elapsed >= effectiveMinRunSeconds,
                       window.selection != row.id, !row.attention,
                       !pendingCompletionChecks.contains(scope) {
                        pendingCompletionChecks.append(scope)
                    }
                }
            }
        }
        continueAfter = continueAfter.filter { open.contains($0.key.window) && now < $0.value }
        consecutiveContinues = consecutiveContinues.filter {
            open.contains($0.key.window) && now - $0.value.lastAt <= Self.consecutiveResetWindow
        }
        if emptyVisits.count > 32 { emptyVisits = emptyVisits.filter { open.contains($0.key.window) } }
        for (card, suppression) in suppressed {
            guard open.contains(card.scope.window) else { suppressed.removeValue(forKey: card); continue }
            // 只看窗口是否完整、会话是否还是原来那个；viewport 变化不再妨碍清理，
            // 否则追加输出/滚动一次就会让同内容的卡片被永久静音。
            guard let w = snapshot.window(card.scope.window), w.scope == card.scope else { continue }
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
        for (prompt, suppression) in suppressedContinues {
            guard open.contains(prompt.scope.window) else { suppressedContinues.removeValue(forKey: prompt); continue }
            guard let w = snapshot.window(prompt.scope.window), w.scope == prompt.scope else { continue }
            let present = w.continuePrompt == prompt
            switch suppression {
            case .retry(let at):
                if !present || now >= at { suppressedContinues.removeValue(forKey: prompt) }
            case .untilGone(let since):
                guard !present else {
                    if since != nil { suppressedContinues[prompt] = .untilGone(absentSince: nil) }
                    continue
                }
                if let since, now - since >= 0.30 { suppressedContinues.removeValue(forKey: prompt) }
                else { suppressedContinues[prompt] = .untilGone(absentSince: since ?? now) }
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

    private mutating func scheduleContinue(_ intent: ContinueIntent, trip: Trip?, now: Double, delay: Delay) {
        state = .continueScheduled(ContinuePlan(intent: intent, trip: trip,
                                                discoveredAt: now, due: now + max(Self.recheckGap, delay.sendContinue)))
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
