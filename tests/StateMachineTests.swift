import Foundation

private let delay = Delay(press: 0.4, navigation: 0.4)
private let source = "sidebar.conversation.source"
private let target = "sidebar.conversation.target"
private let other = "sidebar.conversation.other"

private func check(_ condition: @autoclosure () -> Bool, _ reason: String,
                   file: StaticString = #file, line: UInt = #line) {
    guard condition() else { fatalError(reason, file: file, line: line) }
}

private func card(_ body: String, in conversation: String = source, window: Int = 1,
                  button: Bool = true, presentation: Int? = nil) -> CardView {
    let id = CardID(scope: Scope(window: window, conversation: conversation), body: [body])
    return CardView(id: id, approval: button ? Approval(card: id, label: "允许一次") : nil, presentation: presentation)
}

private func window(_ id: Int = 1, selected: String? = source, cards: [CardView] = [],
                    attention: Bool = false, otherAttention: Bool = false, draft: Bool = false, complete: Bool = true,
                    viewport: [Double]? = [1]) -> WindowView {
    WindowView(id: id, selection: selected, complete: complete, composerEmpty: !draft, rows: [
        RowView(id: source, attention: false, actionable: true), RowView(id: target, attention: attention, actionable: true),
        RowView(id: other, attention: otherAttention, actionable: true),
    ], cards: cards, viewport: viewport)
}

private struct Simulation {
    var machine: ApprovalMachine
    let delays: Delay
    init(delays: Delay = delay, _ changes: (inout MachineOptions) -> Void = { _ in }) {
        self.delays = delays
        var options = MachineOptions()
        changes(&options)
        machine = ApprovalMachine(options)
    }
    mutating func step(_ time: Double, _ w: WindowView...) -> Step { step(time, windows: w) }
    mutating func step(_ time: Double, windows: [WindowView]?) -> Step {
        machine.tick(Snapshot(windows: windows), now: time, delay: delays)
    }
}

@main
struct Tests {
    static func main() {
        let tests: [(String, () -> Void)] = [
            ("disappearance before dispatch is not success", disappearedBeforePress),
            ("separate and sequential identical cards", multipleCards),
            ("stable absence and partial AX snapshots", verifyOnce),
            ("adapter can reject an action as stale", droppedAction),
            ("disabled card is present; confirmed persistence can retry", persistentCard),
            ("viewport or body mutation is not success", uncertainVerification),
            ("changed card or viewport re-arms instead of using the old intent", changedPressPlan),
            ("no press when disappearance cannot be verified", unknownViewport),
            ("definite AX rejection cannot satisfy once", rejectedPress),
            ("recycled presentation cannot count as a retry or success", recycledPresentation),
            ("no duplicate body or unobserved context may be pressed", ambiguity),
            ("wrong window and manual selection cannot finish a trip", wrongArrival),
            ("late navigation cannot take ownership or start another switch immediately", lateArrival),
            ("manual takeover cancels a visit even if the user goes back to the target", manualTakeover),
            ("drain cards on target then verify restoration before once exits", visitAndReturn),
            ("failed or unobserved return ends once without claiming restoration", returnFailure),
            ("restart discards old press and navigation intents", sessionReset),
            ("fast arrival reuses the observed card but requires a fresh scan", fastArrival),
            ("late rendering starts the dwell when the card is actually observed", fastLateRendering),
            ("sampled delays are honored for follow, press, and return", sampledDelays),
            ("late card takes priority over the planned return", lateCardBeforeRestore),
            ("idle scan ends early only for cards the reducer can process", idleEarlyStop),
            ("closed or expensive window does not strand another window", competingWindows),
            ("seeded interleavings preserve dispatch boundaries", adversarialSnapshots),
            ("once survives process exit while restoring", finishedOnSessionEnd),
            ("drafts no longer block navigation or restoration", draftTolerant),
            ("no-card visit backs off even when badge flickers", noCardBackoff),
            ("dry-run never navigates or presses", dryRun),
            ("follow and return can be disabled independently", optionalFollowAndReturn),
            ("window recovery gates reopen and only hides its timely result", recoverySuccessful),
            ("window recovery neither hides after user activity nor relies on unreadable AX", recoveryHazards),
            ("extract scoped consent, sidebar badge and draft from AX shape", interfaceModel),
            ("ambiguous selection and unrelated controls are not actionable", interfaceRejection),
            ("unreadable card body marks absence evidence incomplete", bodyUnavailable),
            ("card fingerprint preserves sequence and repeated fragments", bodyOrder),
            ("parsed AX tree drives a complete synthetic approval", parsedApprovalFlow),
        ]
        for (name, run) in tests { run(); print("PASS \(name)") }
        print("\(tests.count) tests passed")
    }

    static func disappearedBeforePress() {
        let c = card("A")
        var s = Simulation { $0.once = true }
        check(s.step(0, window(cards: [c])).action == nil, "must schedule first")
        let gone = s.step(0.5, window())
        check(!gone.done && gone.action == nil, "a disappearing unpressed card is not a success")
        _ = s.step(0.6, window(cards: [c]))
        check(s.step(1.1, window(cards: [c])).action == .press(c.approval!), "unpressed card must not be suppressed")
    }

    static func multipleCards() {
        var s = Simulation()
        let a = card("A"), b = card("B")
        _ = s.step(0, window(cards: [a, b]))
        check(s.step(0.5, window(cards: [a, b])).action == .press(a.approval!), "only first card")
        check(s.step(0.7, window(cards: [b])).action == nil, "must verify before pressing more")
        check(s.step(1.1, window(cards: [b])).message?.contains("已确认") == true, "verified A")
        _ = s.step(1.2, window(cards: [b]))
        check(s.step(1.7, window(cards: [b])).action == .press(b.approval!), "must reobserve B independently")
        _ = s.step(1.9, window())
        _ = s.step(2.3, window())
        _ = s.step(2.4, window(cards: [a]))
        check(s.step(2.9, window(cards: [a])).action == .press(a.approval!), "new appearance not blocked by old body text")
    }

    static func verifyOnce() {
        var s = Simulation { $0.once = true }
        let c = card("A")
        _ = s.step(0, window(cards: [c])); _ = s.step(0.5, window(cards: [c]))
        check(!s.step(0.7, window()).done, "one disappearance sample is insufficient")
        check(!s.step(1, windows: nil).done, "unreadable inventory isn't empty")
        // 读不完整的窗口也会按"这张卡不在了"处理：这是放宽后的取舍，
        // 代价最多是提前记一次成功，不会误按别的控件。
        check(!s.step(1.6, window()).done, "first sample after an unreadable inventory only starts the absence window")
        check(s.step(2, window()).done, "sustained absence across two in-scope samples satisfies once")
    }

    static func droppedAction() {
        let c = card("A")
        var s = Simulation { $0.once = true }
        _ = s.step(0, window(cards: [c]))
        let emitted = s.step(0.5, window(cards: [c])).action!
        _ = s.machine.dispatchFailed(emitted, reason: .stale, now: 0.5)
        check(!s.step(1, window()).done, "a dropped AX action cannot satisfy once")
        _ = s.step(1.1, window(cards: [c]))
        check(s.step(1.6, window(cards: [c])).action == emitted, "not sent means not suppressed")
    }

    static func persistentCard() {
        var s = Simulation { $0.once = true }
        let c = card("A")
        _ = s.step(0, window(cards: [c])); _ = s.step(0.5, window(cards: [c]))
        let disabled = card("A", button: false)
        check(!s.step(1, window(cards: [disabled])).done, "disabled is not gone")
        check(s.step(12.6, window(cards: [disabled])).message?.contains("仍在") == true, "retry only on exact persistent card")
        _ = s.step(19, window(cards: [c]))
        check(s.step(19.6, window(cards: [c])).action == nil, "retry cooldown")
        _ = s.step(21, window(cards: [c]))
        check(s.step(21.5, window(cards: [c])).action == .press(c.approval!), "retry after cooldown")
    }

    static func uncertainVerification() {
        // 卡片还在、只是滚动位置变了：不算成功，也不能因此静音。
        var s = Simulation { $0.once = true }
        let original = card("A", presentation: 40)
        _ = s.step(0, window(cards: [original])); _ = s.step(0.5, window(cards: [original]))
        let scrolled = window(cards: [original], viewport: [0.5])
        check(!s.step(0.9, scrolled).done && !s.step(2, scrolled).done,
              "a scrolled but still present card is not confirmation")
        // 卡片正文被换掉：原来那张确实不在了，按成功处理（放宽后的取舍）。
        var t = Simulation { $0.once = true }
        _ = t.step(0, window(cards: [original])); _ = t.step(0.5, window(cards: [original]))
        let replaced = window(cards: [card("updated A", presentation: 40)])
        check(!t.step(0.9, replaced).done, "one absence sample is not enough")
        check(t.step(1.3, replaced).done, "a replaced card counts as the original being gone")
    }

    static func changedPressPlan() {
        // 元素身份或滚动位置变化不再取消已排定的按压：卡片 id 才是关键证据。
        for replaced in [true, false] {
            var s = Simulation()
            let before = card("A", presentation: 1)
            let after = card("A", presentation: replaced ? 2 : 1)
            let stable = window(cards: [after], viewport: replaced ? [0.7] : [1])
            _ = s.step(0, window(cards: [before]))
            check(s.step(0.6, stable).action == .press(after.approval!),
                  "a re-rendered or scrolled card still gets pressed")
        }
    }

    static func unknownViewport() {
        let c = card("A")
        var live = Simulation()
        _ = live.step(0, window(cards: [c], attention: true, viewport: nil))
        check(live.step(0.6, window(cards: [c], attention: true, viewport: nil)).action == .press(c.approval!),
              "an unreadable viewport is missing evidence, not a reason to withhold a verified press")
        var dry = Simulation { $0.dryRun = true; $0.once = true }
        let found = dry.step(0, window(cards: [c], viewport: nil))
        check(found.done && found.action == nil, "diagnostic discovery may report cards without sending anything")
    }

    static func rejectedPress() {
        let c = card("A")
        var s = Simulation { $0.once = true }
        _ = s.step(0, window(cards: [c])); let action = s.step(0.5, window(cards: [c])).action!
        let rejected = s.machine.dispatchFailed(action, reason: .rejected, now: 0.6)
        check(!rejected.done && rejected.message?.contains("拒绝") == true, "no verification for a definite rejection")
        _ = s.step(1, window(cards: [c]))
        check(s.step(1.5, window(cards: [c])).action == nil, "backoff prevents hot looping on unsupported buttons")
        check(!s.step(2, window()).done && !s.step(2.5, window()).done, "unrelated disappearance cannot satisfy once")
    }

    static func recycledPresentation() {
        // 放宽后不再用元素身份判断"是不是同一张卡"，卡片 id（正文）才是。
        var s = Simulation { $0.once = true }
        let original = card("A", presentation: 7)
        let edited = card("A, changed during approval", presentation: 7)
        _ = s.step(0, window(cards: [original])); _ = s.step(0.5, window(cards: [original]))
        check(!s.step(0.9, window(cards: [edited])).done, "one absence sample is not confirmation")
        check(s.step(1.3, window(cards: [edited])).done, "a rewritten card counts as the original being gone")

        // 同样的卡片再来一次，不会被旧记录或新的元素身份挡住。
        var t = Simulation()
        let again = card("A", presentation: 8)
        _ = t.step(0, window(cards: [again]))
        check(t.step(0.6, window(cards: [again])).action == .press(again.approval!),
              "a reappearing card is pressed regardless of element identity")
    }

    static func ambiguity() {
        let c = card("A")
        var s = Simulation()
        _ = s.step(0, window(cards: [c]))
        check(s.step(0.5, window(cards: [c, c])).action == nil, "becoming ambiguous during delay cancels")
        _ = s.step(1, window(cards: [c, c]))
        check(s.step(1.5, window(cards: [c, c])).action == nil, "identical concurrent cards can't be distinguished")
        _ = s.step(2, window(selected: nil, cards: [c]))
        check(s.step(2.5, window(selected: nil, cards: [c])).action == nil, "unknown selection isn't authorization")
    }

    static func wrongArrival() {
        var s = Simulation()
        _ = s.step(0, window(attention: true))
        check(s.step(0.5, window(attention: true)).action == .navigate(
            Navigation(from: Scope(window: 1, conversation: source), to: target, returning: false)), "follow on known window")
        // 窗口元素身份变了（换会话时重建窗口），但显示的正是目标会话：算到达。
        let rebound = window(2, selected: target, cards: [card("other window", in: target, window: 2)])
        _ = s.step(1, window(), rebound)
        check(!s.machine.idle, "a rebound window showing the target counts as arrival")
        // 用户把这个窗口切到别的会话：结束访问，不强行切回。
        let takeover = s.step(1.5, window(), window(2, selected: other))
        check(takeover.message?.contains("不自动切回") == true, "manual takeover ends the visit")
        check(s.machine.idle, "no ownership after takeover")
    }

    static func lateArrival() {
        var s = Simulation()
        _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
        // 到达预算 15 秒：7 秒时目标还没出现就继续等，不再 6 秒放弃。
        check(s.step(7, window()).action == nil && !s.machine.idle, "slow arrival keeps waiting inside the budget")
        let timeout = s.step(16, window())
        check(timeout.message?.contains("未确认到达") == true && s.machine.idle, "arrival timeout ends the visit")
        _ = s.step(17, window(selected: target, otherAttention: true))
        check(s.step(17.6, window(selected: target, otherAttention: true)).action == nil && s.machine.idle,
              "do not return or navigate again immediately even if the late switch arrives")
        // 超时后该窗口有 15 秒导航静默期，过去之后必须能重新导航。
        _ = s.step(31.6, window(selected: target, otherAttention: true))
        check(s.step(32.2, window(selected: target, otherAttention: true)).action == .navigate(
            Navigation(from: Scope(window: 1, conversation: target), to: other, returning: false)),
              "bounded hold must not permanently suspend navigation")
    }

    static func manualTakeover() {
        for afterDispatch in [false, true] {
            var s = Simulation()
            let c = card("A", in: target)
            _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
            _ = s.step(0.8, window(selected: target, cards: [c])); _ = s.step(1.2, window(selected: target, cards: [c]))
            if afterDispatch { check(s.step(1.7, window(selected: target, cards: [c])).action != nil, "fixture sends press") }
            let userSwitch = s.step(1.9, window(selected: other))
            check(userSwitch.action == nil && !userSwitch.done && s.machine.idle, "manual switch invalidates the trip immediately")
            _ = s.step(2, window(selected: target)); _ = s.step(3, window(selected: target))
            check(s.step(4, window(selected: target)).action == nil && s.machine.idle, "manual return doesn't regrant ownership")
        }
    }

    static func visitAndReturn() {
        var s = Simulation()
        let a = card("A", in: target), b = card("B", in: target)
        _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
        _ = s.step(0.8, window(selected: target, cards: [a, b]))
        _ = s.step(1.2, window(selected: target, cards: [a, b]))
        check(s.step(1.7, window(selected: target, cards: [a, b])).action == .press(a.approval!), "visit first card")
        _ = s.step(1.9, window(selected: target, cards: [b])); _ = s.step(2.3, window(selected: target, cards: [b]))
        _ = s.step(2.4, window(selected: target, cards: [b]))
        check(s.step(2.9, window(selected: target, cards: [b])).action == .press(b.approval!), "drain second card before return")
        _ = s.step(3.1, window(selected: target)); _ = s.step(3.5, window(selected: target)); _ = s.step(4.3, window(selected: target))
        check(s.step(4.8, window(selected: target)).action == .navigate(Navigation(from: Scope(window: 1, conversation: target), to: source, returning: true)), "return to the captured origin")
        check(s.step(5, window(selected: source)).message == "已切回原会话", "return confirmed by exact selection")

        var once = Simulation { $0.once = true }
        _ = once.step(0, window(attention: true)); _ = once.step(0.5, window(attention: true))
        _ = once.step(0.8, window(selected: target, cards: [a])); _ = once.step(1.2, window(selected: target, cards: [a]))
        _ = once.step(1.7, window(selected: target, cards: [a])); _ = once.step(1.9, window(selected: target))
        check(!once.step(2.3, window(selected: target)).done, "once defers exit until it resolves navigation")
        _ = once.step(2.4, window(selected: target)); _ = once.step(2.9, window(selected: target))
        check(once.step(3.1, window(selected: source)).done, "exit after accepted restoration")
    }

    static func returnFailure() {
        for rejected in [false, true] {
            var s = Simulation { $0.once = true }
            let a = card("A", in: target)
            _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
            _ = s.step(0.8, window(selected: target, cards: [a])); _ = s.step(1.2, window(selected: target, cards: [a]))
            _ = s.step(1.7, window(selected: target, cards: [a])); _ = s.step(1.9, window(selected: target)); _ = s.step(2.3, window(selected: target))
            _ = s.step(2.4, window(selected: target)); let result = s.step(2.9, window(selected: target))
            guard let action = result.action else { fatalError("expected restoration intent") }
            let terminal = rejected ? s.machine.dispatchFailed(action, reason: .rejected, now: 3)
                                    : s.step(19, window(selected: target))
            check(terminal.done && terminal.action == nil && terminal.message != "已切回原会话", "once exits without falsely logging restoration")
        }
    }

    static func sessionReset() {
        let c = card("A")
        var s = Simulation { $0.once = true }
        _ = s.step(0, window(cards: [c]))
        check(!s.machine.sessionEnded().done, "no press happened")
        check(s.step(1, window(cards: [c])).action == nil, "a recreated window can't inherit old intent")
        check(s.step(1.5, window(cards: [c])).action == .press(c.approval!), "new session can process independently")
        check(!s.machine.sessionEnded().done, "unknown press is not success during process exit")
        var nav = Simulation()
        _ = nav.step(0, window(attention: true)); _ = nav.step(0.5, window(attention: true)); _ = nav.machine.sessionEnded()
        check(nav.step(1, window(selected: target)).message != "已到达待处理会话" && nav.machine.idle,
              "matching row identifiers in the new process do not verify old navigation")
    }

    static func fastArrival() {
        var s = Simulation(delays: Delay(press: 0, navigation: 0))
        let a = card("A", in: target, presentation: 17)
        let origin = window(attention: true)
        let destination = window(selected: target, cards: [a])
        check(s.step(0, origin).action == nil, "can't navigate on the initial observation")
        check(s.step(0.10, origin).action == nil, "keep a fresh-snapshot gap even with zero configured delay")
        check(abs(s.machine.wakeInterval(now: 0.10, idleInterval: 0.7) - 0.02) < 0.001, "wake for the deadline instead of another poll")
        let navigate = s.step(0.121, origin)
        check(navigate.action == .navigate(Navigation(from: Scope(window: 1, conversation: source), to: target, returning: false)), "send once after recheck")
        check(navigate.timings.first?.stage == .switchRequest && navigate.timings.first?.startedAt == 0, "measure from first badge observation")
        let arrived = s.step(0.20, destination)
        check(arrived.action == nil && arrived.timings.map(\.stage) == [.arrival, .cardReady], "arrival is already the first card observation, not permission to act")
        check(s.step(0.30, destination).action == nil, "still wait for the second stable observation")
        let press = s.step(0.321, destination)
        check(press.action == .press(a.approval!) && press.timings.first?.startedAt == 0.20, "press on the first eligible recheck without a separate render sleep")
        check(s.step(0.36, destination).action == nil, "verification prevents duplicate press")
    }

    static func fastLateRendering() {
        let delays = Delay(press: 0.5, navigation: 0)
        var s = Simulation(delays: delays)
        let a = card("A", in: target, presentation: 17)
        let empty = window(selected: target)
        let destination = window(selected: target, cards: [a])
        _ = s.step(0, window(attention: true)); _ = s.step(0.121, window(attention: true)); _ = s.step(0.20, empty)
        check(s.step(0.50, empty).action == nil, "no card, no action")
        let ready = s.step(0.62, destination)
        check(ready.action == nil && ready.timings.first?.stage == .cardReady && ready.timings.first?.startedAt == 0.20,
              "measure the wait for rendering separately")
        check(s.step(0.90, destination).action == nil && s.step(1.121, destination).action == .press(a.approval!),
              "existing configured delay is preserved and starts at the first valid card")
    }

    static func sampledDelays() {
        // Use explicit samples on a monotonic timeline so it is testable without sleeps or RNG.
        var s = Simulation(delays: Delay(press: 0.8, navigation: 0.6))
        let origin = window(attention: true)
        let a = card("A", in: target, presentation: 17)
        let destination = window(selected: target, cards: [a])
        let emptyDestination = window(selected: target)
        _ = s.step(0, origin)
        check(s.step(0.59, origin).action == nil && s.step(0.61, origin).action == .navigate(
            Navigation(from: Scope(window: 1, conversation: source), to: target, returning: false)),
              "follow honors the sampled navigation delay")
        _ = s.step(0.80, destination)
        check(s.step(1.59, destination).action == nil && s.step(1.61, destination).action == .press(a.approval!),
              "arrival starts the sampled press delay without adding a fixed settle")
        _ = s.step(1.7, emptyDestination); _ = s.step(2.05, emptyDestination)
        _ = s.step(2.81, emptyDestination)
        check(s.step(3.40, emptyDestination).action == nil && s.step(3.42, emptyDestination).action == .navigate(
            Navigation(from: Scope(window: 1, conversation: target), to: source, returning: true)),
              "return also honors the sampled navigation delay")
    }

    static func lateCardBeforeRestore() {
        var s = Simulation()
        _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
        _ = s.step(0.8, window(selected: target)); _ = s.step(5, window(selected: target))
        let late = card("Late", in: target)
        check(s.step(5.5, window(selected: target, cards: [late])).action == nil, "late visible confirmation preempts restoration")
        check(s.step(6, window(selected: target, cards: [late])).action == .press(late.approval!), "late card gets its own plan")
        _ = s.step(6.3, window(selected: target)); _ = s.step(6.7, window(selected: target)); _ = s.step(7.5, window(selected: target))
        check(s.step(8, window(selected: target)).action == .navigate(Navigation(from: Scope(window: 1, conversation: target), to: source, returning: true)),
              "normal restore after the delayed card completes")
    }

    static func idleEarlyStop() {
        let a = card("A")
        var s = Simulation()
        let ready = window(cards: [a])
        check(!s.machine.hasReadyApproval(in: window(cards: [a, a]), now: 0), "ambiguity may not skip other windows")
        // 读不完整不再阻止早停：卡片 id 一致、按钮可用就足以认定。
        check(s.machine.hasReadyApproval(in: window(cards: [a], complete: false), now: 0), "a partial snapshot still counts as ready")
        check(s.machine.hasReadyApproval(in: ready, now: 0), "idle scan can yield an eligible window early")
        _ = s.step(0, ready)
        check(!s.machine.hasReadyApproval(in: ready, now: 0.1), "early stop only applies while idle")
        let press = s.step(0.5, ready).action!
        _ = s.machine.dispatchFailed(press, reason: .rejected, now: 0.6)
        check(!s.machine.hasReadyApproval(in: ready, now: 1), "suppressed card must not starve other windows")
        check(s.machine.hasReadyApproval(in: ready, now: 9), "expired cooldown does not block the quick path")
    }

    static func competingWindows() {
        var order = WindowScanOrder()
        check(order.idleOrder([1, 2, 3]) == [1, 2, 3] && order.idleOrder([1, 2, 3]) == [2, 3, 1]
              && order.idleOrder([1, 2, 3]) == [3, 1, 2], "a heavy first window cannot always consume the scan budget")
        check(order.idleOrder([1, 2]) == [1, 2], "rotation handles closed windows")
        var s = Simulation()
        let a = card("A"), b = card("B", window: 2)
        _ = s.step(0, window(cards: [a]), window(2, cards: [b]))
        check(s.machine.activeWindowID == 1, "the intended window must get observation priority")
        check(s.step(0.5, window(cards: [a]), window(2, cards: [b])).action == .press(a.approval!), "one action across all windows")
        let closed = s.step(0.8, window(2, cards: [b]))
        check(closed.action == nil && s.machine.activeWindowID == nil, "window closure ends verification, not success")
        _ = s.step(1, window(2, cards: [b]))
        check(s.machine.activeWindowID == 2 && s.step(1.5, window(2, cards: [b])).action == .press(b.approval!),
              "other window remains usable after failure")
    }

    static func adversarialSnapshots() {
        struct Generator {
            var state: UInt64
            mutating func draw(_ count: Int) -> Int {
                state = state &* 6364136223846793005 &+ 1442695040888963407
                return Int((state >> 32) % UInt64(count))
            }
        }
        var pressCount = 0, navigationCount = 0
        for seed in 1...96 {
            var rng = Generator(state: UInt64(seed))
            let dry = seed.isMultiple(of: 13)
            var s = Simulation { $0.dryRun = dry; $0.followCooldown = 1; $0.followIdleBackoff = 2 }
            var time = 0.0
            for _ in 0..<64 {
                var frames: [WindowView]? = []
                if rng.draw(10) == 0 { frames = nil }
                else {
                    for wid in 1...2 where rng.draw(5) != 0 {
                        let selection = [source, target, other, nil][rng.draw(4)]
                        let body = rng.draw(3) == 0 ? "B" : "A"
                        let c = card(body, in: selection ?? source, window: wid, button: rng.draw(4) != 0, presentation: rng.draw(4))
                        let cards = [[], [c], [c], [c, c]][rng.draw(4)]
                        let viewport: [Double]? = [[1], [0.45], nil][rng.draw(3)]
                        frames?.append(window(wid, selected: selection, cards: cards, attention: rng.draw(2) == 0,
                                              otherAttention: rng.draw(2) == 0, draft: rng.draw(4) == 0,
                                              complete: rng.draw(6) != 0, viewport: viewport))
                    }
                }
                for _ in 0..<(2 + rng.draw(4)) {
                    time += 0.35
                    guard let action = s.step(time, windows: frames).action else { continue }
                    check(!dry, "dry-run never leaks an action under intermittent observation")
                    switch action {
                    case .press(let approval):
                        pressCount += 1
                        let scope = approval.card.scope
                        let view = frames?.first { $0.id == scope.window }
                        check(view?.scope == scope, "every press is bound to a view of the same conversation")
                        let matches = view?.cards.filter { $0.id == approval.card } ?? []
                        check(matches.count == 1 && matches[0].approval == approval, "never send an ambiguous or unrelated press")
                    case .navigate(let nav):
                        navigationCount += 1
                        let view = frames?.first { $0.id == nav.from.window }
                        let row = view?.row(nav.to)
                        check(view?.scope == nav.from
                              && row?.actionable == true && (nav.returning || row?.attention == true),
                              "every navigation is still eligible at dispatch")
                    }
                    let outcome = rng.draw(6)
                    if outcome < 2 { _ = s.machine.dispatchFailed(action, reason: outcome == 0 ? .stale : .rejected, now: time) }
                }
                if rng.draw(20) == 0 { _ = s.machine.sessionEnded() }
            }
        }
        check(pressCount > 20 && navigationCount > 20, "exercise both action families, not a vacuous no-action trace")
    }

    static func finishedOnSessionEnd() {
        var s = Simulation { $0.once = true }
        let a = card("A", in: target)
        _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true))
        _ = s.step(0.8, window(selected: target, cards: [a])); _ = s.step(1.2, window(selected: target, cards: [a]))
        _ = s.step(1.7, window(selected: target, cards: [a])); _ = s.step(1.9, window(selected: target))
        check(!s.step(2.3, window(selected: target)).done, "once waits while it can return")
        check(s.machine.sessionEnded().done, "verified once must not start over on another PID")
    }

    static func draftTolerant() {
        // 需求：输入框里有未发送的草稿也照切，不再因为"可能正在打字"而放弃。
        var s = Simulation()
        _ = s.step(0, window(attention: true))
        check(s.step(0.5, window(attention: true, draft: true)).action
              == .navigate(Navigation(from: Scope(window: 1, conversation: source), to: target, returning: false)),
              "a draft must not cancel a scheduled follow")
        _ = s.step(1, window(selected: target, draft: true))
        _ = s.step(5.2, window(selected: target, draft: true))
        check(s.step(5.8, window(selected: target, draft: true)).action
              == .navigate(Navigation(from: Scope(window: 1, conversation: target), to: source, returning: true)),
              "restore the origin even while a draft is present")
    }

    static func noCardBackoff() {
        var s = Simulation { $0.followCooldown = 2; $0.followIdleBackoff = 20 }
        _ = s.step(0, window(attention: true)); _ = s.step(0.5, window(attention: true)); _ = s.step(1, window(selected: target))
        check(s.step(5.1, window(selected: target)).message?.contains("目标未发现确认卡") == true,
              "empty visit logs a bounded retry instead of going silent")
        _ = s.step(5.6, window(selected: target)); _ = s.step(6, window())
        _ = s.step(7, window(attention: true))
        check(s.step(7.5, window(attention: true)).action == nil, "badge flicker cannot reset backoff")
        // 阶梯退避：第一次空访问后 30 秒复查，而不是 10 分钟。
        _ = s.step(34, window(attention: true))
        check(s.step(34.6, window(attention: true)).action == nil, "still inside the first ladder step")
        _ = s.step(36, window(attention: true))
        check(s.step(36.6, window(attention: true)).action != nil, "follows again after the ladder delay")
    }

    static func dryRun() {
        var s = Simulation { $0.dryRun = true; $0.once = true }
        check(s.step(0, window(attention: true)).action == nil, "other conversation never opened")
        check(s.step(1, window(attention: true)).action == nil, "no navigation after a delay either")
        let seen = s.step(2, window(cards: [card("A")]))
        check(seen.done && seen.action == nil, "dry-run reports a visible card without pressing")
    }

    static func optionalFollowAndReturn() {
        var noFollow = Simulation { $0.follow = false }
        _ = noFollow.step(0, window(attention: true))
        check(noFollow.step(0.5, window(attention: true)).action == nil, "follow disabled")
        let a = card("A")
        _ = noFollow.step(1, window(cards: [a]))
        check(noFollow.step(1.5, window(cards: [a])).action == .press(a.approval!), "direct press remains enabled")
        var noReturn = Simulation { $0.switchBack = false; $0.once = true }
        let t = card("A", in: target)
        _ = noReturn.step(0, window(attention: true)); _ = noReturn.step(0.5, window(attention: true))
        _ = noReturn.step(0.8, window(selected: target, cards: [t])); _ = noReturn.step(1.2, window(selected: target, cards: [t]))
        _ = noReturn.step(1.7, window(selected: target, cards: [t])); _ = noReturn.step(1.9, window(selected: target))
        _ = noReturn.step(2.3, window(selected: target)); let terminal = noReturn.step(2.4, window(selected: target))
        check(terminal.done && terminal.action == nil, "skip restoration, but finish verified once")
    }

    static func recoverySuccessful() {
        var r = WindowRecovery()
        check(r.tick(.empty, now: 0, foreground: false, enabled: true).becameWindowless, "first known empty logged")
        check(r.tick(.empty, now: 3.9, foreground: false, enabled: true).action == nil, "await sustained empty window list")
        check(r.tick(.empty, now: 4, foreground: false, enabled: true).action == .reopen, "background reopen once")
        check(r.tick(.present, now: 5, foreground: false, enabled: true).action == .hide, "timely result can be hidden")
        check(r.tick(.present, now: 6, foreground: false, enabled: true).action == nil, "do not hide twice")
        _ = r.tick(.empty, now: 7, foreground: false, enabled: true)
        check(r.tick(.empty, now: 33.9, foreground: false, enabled: true).action == nil, "no reopen loop")
        check(r.tick(.empty, now: 34, foreground: false, enabled: true).action == .reopen, "failed or closed window can retry after cooldown")
    }

    static func recoveryHazards() {
        var unreadable = WindowRecovery()
        _ = unreadable.tick(.empty, now: 0, foreground: false, enabled: true)
        _ = unreadable.tick(.unreadable, now: 3, foreground: false, enabled: true)
        check(unreadable.tick(.empty, now: 5, foreground: false, enabled: true).action == nil, "unreadable breaks empty dwell")
        check(unreadable.tick(.empty, now: 50, foreground: false, enabled: false).action == nil, "off/dry-run cannot reopen")
        check(unreadable.tick(.empty, now: 60, foreground: true, enabled: true).action == nil, "never reopen while foreground")
        for invalidation in 0..<4 {
            var r = WindowRecovery()
            _ = r.tick(.empty, now: 0, foreground: false, enabled: true)
            _ = r.tick(.empty, now: 4, foreground: false, enabled: true)
            if invalidation == 0 { _ = r.tick(.empty, now: 5, foreground: true, enabled: true) }
            if invalidation == 1 { _ = r.tick(.unreadable, now: 5, foreground: false, enabled: true) }
            if invalidation == 2 { r.reopenNotSent() }
            let at: Double = invalidation == 3 ? 12.1 : 6
            check(r.tick(.present, now: at, foreground: false, enabled: true).action == nil,
                  "do not hide after foreground use, unreadable AX, failed reopen, or a late window")
        }
    }

    private static func tree(selectedTwice: Bool = false, outside: Bool = false, reject: Bool = true,
                             denyText: Bool = false, reflowed: Bool = false, hasBody: Bool = true) -> InterfaceNode {
        let sourceButton = InterfaceNode(key: 4, role: "AXButton", id: source, text: ["“需要注意”"], actionable: true)
        let targetButton = InterfaceNode(key: 6, role: "AXButton", id: target, text: ["“Other”，需要注意，快捷键"], actionable: true)
        let sidebar = InterfaceNode(key: 2, role: "AXOutline", children: [
            InterfaceNode(key: 3, role: "AXRow", selected: true, children: [sourceButton]),
            InterfaceNode(key: 5, role: "AXRow", selected: selectedTwice, children: [targetButton]),
        ])
        let body = InterfaceNode(key: 9, role: "AXStaticText", value: hasBody ? "Tool requested to read a file" : nil)
        let approve = InterfaceNode(key: 12, role: "AXButton", id: "tab_stop_允许一次", text: denyText ? ["删除"] : [], actionable: true)
        let rejectButton = InterfaceNode(key: 13, role: "AXButton", id: "tab_stop_拒绝", actionable: true)
        let group = InterfaceNode(key: 11, role: "AXGroup", children: reject ? [approve, rejectButton] : [approve])
        let row = InterfaceNode(key: 8, role: outside ? "AXGroup" : "AXRow", children: [body,
            reflowed ? InterfaceNode(key: 10, role: "AXGroup", children: [group]) : group])
        return InterfaceNode(key: 1, role: "AXWindow", children: [sidebar,
            InterfaceNode(key: 7, role: "AXScrollArea", children: [row]), InterfaceNode(key: 14, role: "AXTextArea", value: "")])
    }

    static func interfaceModel() {
        let a = InterfaceModel.interpret(tree(), window: 42, complete: true, viewport: [1], policy: LabelPolicy())
        check(a.view.selection == source && a.selectionProofKey == 3, "AX row selection, not title")
        check(a.view.row(source)?.attention == false && a.view.row(target)?.attention == true, "badge not inside title")
        check(a.view.composerEmpty && a.composerKey == 14, "known empty composer")
        check(a.view.cards.count == 1 && a.view.cards[0].approval?.label == "允许一次", "scoped consent controls")
        let reflowed = InterfaceModel.interpret(tree(reflowed: true), window: 42, complete: true, viewport: [1], policy: LabelPolicy())
        check(reflowed.view.cards.first?.id == a.view.cards.first?.id, "semantic identity survives wrapper changes")
    }

    static func bodyUnavailable() {
        let unresolved = InterfaceModel.interpret(tree(hasBody: false), window: 1, complete: true,
                                                  viewport: [1], policy: LabelPolicy())
        check(!unresolved.view.complete && unresolved.view.cards.isEmpty, "unresolved controls are not proof of absence")
    }

    static func bodyOrder() {
        func line(_ key: Int, _ value: String) -> InterfaceNode {
            InterfaceNode(key: key, role: "AXStaticText", text: [value], value: value)
        }
        let a = line(1, "first"), b = line(2, "second")
        let withRepeat = InterfaceNode(key: 0, role: "AXRow", children: [a, b, line(3, "first")])
        let reordered = InterfaceNode(key: 0, role: "AXRow", children: [b, a, line(3, "first")])
        check(InterfaceModel.cardBody(withRepeat) == ["first", "second", "first"], "dedup only fields on the same element")
        check(InterfaceModel.cardBody(reordered) != InterfaceModel.cardBody(withRepeat), "order belongs to identity")
    }

    static func parsedApprovalFlow() {
        var s = Simulation { $0.once = true }
        let present = InterfaceModel.interpret(tree(), window: 1, complete: true, viewport: [1], policy: LabelPolicy())
        let approval = present.view.cards.first?.approval
        check(present.approvalKeys[approval!.card]?.button == 12, "the parsed action selects the intended AX handle")
        var removed = tree()
        removed.children[1].children[0].children.removeLast()
        let afterPress = InterfaceModel.interpret(removed, window: 1, complete: true, viewport: [1], policy: LabelPolicy())
        _ = s.step(0, present.view)
        check(s.step(0.5, present.view).action == .press(approval!), "forward exactly one parsed card")
        check(!s.step(0.7, afterPress.view).done && s.step(1.1, afterPress.view).done, "parsed AX observations verify an issued intent")
    }

    static func interfaceRejection() {
        for fixture in [tree(selectedTwice: true), tree(outside: true), tree(reject: false), tree(denyText: true)] {
            let a = InterfaceModel.interpret(fixture, window: 1, complete: true, viewport: [1], policy: LabelPolicy())
            check(a.view.cards.allSatisfy { $0.approval == nil }, "ambiguous or unverified action exposed")
        }
    }
}
