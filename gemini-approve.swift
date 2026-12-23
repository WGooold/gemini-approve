import Foundation
import AppKit
import ApplicationServices
import CoreServices

private enum Mode: String { case observe, watch, dump }
private enum Windowless: String, Decodable { case off, hide }

private struct AutoContinueConfig: Decodable {
    var enabled: Bool?
    var checkOnComplete: Bool?
    var minRunSeconds: Double?
    var adaptiveMinRun: Bool?
    var maxMinRunSeconds: Double?
    var adaptiveRatio: Double?
    var adaptiveMinSamples: Int?
    var adaptiveWindow: Int?
    var message: String?
    var matchPhrases: [String]?
    var sendButtonLabels: [String]?
    var stopButtonLabels: [String]?
    var cooldown: Double?
    var maxConsecutive: Int?
    var delay: [Double]?
}

private struct PersistedContinueStats: Codable {
    var samples: [Double]
    var updatedAt: String
}

private struct Config: Decodable {
    var intervalMs: Int?
    var maxDepth: Int?
    var allowLabels: [String]?
    var denyLabels: [String]?
    var preferLabels: [String]?
    var rejectLabels: [String]?
    var attentionMarkers: [String]?
    var pressDelay: [Double]?
    var followDelay: [Double]?
    var follow: Bool?
    var switchBack: Bool?
    var followCooldown: Double?
    var followIdleBackoff: Double?
    var windowlessRecovery: Windowless?
    var autoContinue: AutoContinueConfig?
}

private struct UsageError: LocalizedError {
    let message: String
    var errorDescription: String? { message }
    init(_ message: String) { self.message = message }
}

private struct Options {
    var machine = MachineOptions()
    var policy = LabelPolicy()
    var mode = Mode.observe
    var windowless = Windowless.hide
    var intervalMs = 3000
    var depth = 40
    var pressDelay = [0.4, 1.2]
    var followDelay = [0.4, 1.2]
    var continueDelay = [1.0, 2.0]
    var filter: String?
    var all = false
    var verbose = false
    var statsURL: URL = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent(".local/share/gemini-approve/continue-stats.json")

    mutating func load(_ config: Config) {
        intervalMs = config.intervalMs ?? intervalMs
        depth = config.maxDepth ?? depth
        policy.allow = config.allowLabels ?? policy.allow
        // Global deny rules always apply; config can add more, not remove them.
        policy.deny += config.denyLabels ?? []
        policy.prefer = config.preferLabels ?? policy.prefer
        policy.reject = config.rejectLabels ?? policy.reject
        policy.attention = config.attentionMarkers ?? policy.attention
        pressDelay = config.pressDelay ?? pressDelay
        followDelay = config.followDelay ?? followDelay
        machine.follow = config.follow ?? machine.follow
        machine.switchBack = config.switchBack ?? machine.switchBack
        machine.followCooldown = config.followCooldown ?? machine.followCooldown
        machine.followIdleBackoff = config.followIdleBackoff ?? machine.followIdleBackoff
        windowless = config.windowlessRecovery ?? windowless
        if let ac = config.autoContinue {
            let enabled = ac.enabled ?? policy.autoContinue.enabled
            policy.autoContinue.enabled = enabled
            machine.autoContinue = enabled
            if let checkOnComplete = ac.checkOnComplete { machine.checkOnComplete = checkOnComplete }
            if let minRunSeconds = ac.minRunSeconds { machine.continueMinRunSeconds = minRunSeconds }
            if let adaptiveMinRun = ac.adaptiveMinRun { machine.continueAdaptiveMinRun = adaptiveMinRun }
            if let maxMinRunSeconds = ac.maxMinRunSeconds { machine.continueMaxMinRunSeconds = maxMinRunSeconds }
            if let adaptiveRatio = ac.adaptiveRatio { machine.continueAdaptiveRatio = adaptiveRatio }
            if let adaptiveMinSamples = ac.adaptiveMinSamples { machine.continueAdaptiveMinSamples = adaptiveMinSamples }
            if let adaptiveWindow = ac.adaptiveWindow { machine.continueAdaptiveWindow = adaptiveWindow }
            if let message = ac.message {
                policy.autoContinue.message = message
                machine.continueMessage = message
            }
            if let phrases = ac.matchPhrases { policy.autoContinue.matchPhrases = phrases }
            if let sendLabels = ac.sendButtonLabels { policy.autoContinue.sendButtonLabels = sendLabels }
            if let stopLabels = ac.stopButtonLabels { policy.autoContinue.stopButtonLabels = stopLabels }
            if let cooldown = ac.cooldown { machine.continueCooldown = cooldown }
            if let maxConsecutive = ac.maxConsecutive { machine.continueMaxConsecutive = maxConsecutive }
            if let delay = ac.delay { continueDelay = delay }
        }
    }

    mutating func parse(_ args: [String]) throws {
        var i = 0
        func value(_ argument: String) throws -> String {
            guard args.indices.contains(i + 1), !args[i + 1].hasPrefix("--") else { throw UsageError("\(argument) 缺少值") }
            i += 1
            return args[i]
        }
        while i < args.count {
            let arg = args[i]
            if let mode = Mode(rawValue: arg) { self.mode = mode }
            else {
                switch arg {
                case "--dry-run": machine.dryRun = true
                case "--once": machine.once = true
                case "--no-follow": machine.follow = false
                case "--no-switch-back": machine.switchBack = false
                case "--auto-continue":
                    machine.autoContinue = true
                    policy.autoContinue.enabled = true
                case "--no-auto-continue":
                    machine.autoContinue = false
                    policy.autoContinue.enabled = false
                case "--continue-message":
                    let msg = try value(arg)
                    machine.continueMessage = msg
                    policy.autoContinue.message = msg
                case "--all": all = true
                case "--verbose": verbose = true
                case "--filter": filter = try value(arg)
                case "--labels": policy.allow = try value(arg).components(separatedBy: ",")
                case "--deny": policy.deny += try value(arg).components(separatedBy: ",")
                case "--follow-cooldown":
                    guard let n = Double(try value(arg)) else { throw UsageError("\(arg) 需要秒数") }
                    machine.followCooldown = n
                case "--slow":
                    i += 1
                    slowThreshold = Double(args[i]) ?? 0.2
                case "--interval-ms", "--depth":
                    guard let n = Int(try value(arg)) else { throw UsageError("\(arg) 需要整数") }
                    if arg == "--depth" { depth = n } else { intervalMs = n }
                default: throw UsageError("未知参数：\(arg)")
                }
            }
            i += 1
        }
        guard (100...60_000).contains(intervalMs), (1...80).contains(depth) else {
            throw UsageError("intervalMs 必须在 100…60000，maxDepth 必须在 1…80")
        }
        for (name, range) in [("pressDelay", pressDelay), ("followDelay", followDelay), ("autoContinue.delay", continueDelay)] {
            guard range.count == 2, (0...30).contains(range[0]), (range[0]...30).contains(range[1]) else {
                throw UsageError("\(name) 必须是两个递增的 0…30 秒数值")
            }
        }
        for n in [machine.followCooldown, machine.followIdleBackoff, machine.continueCooldown, machine.continueMinRunSeconds, machine.continueMaxMinRunSeconds] where !(0...86_400).contains(n) {
            throw UsageError("冷却和退避必须在 0…86400 秒")
        }
        guard machine.continueMaxMinRunSeconds >= machine.continueMinRunSeconds else {
            throw UsageError("autoContinue.maxMinRunSeconds 不能小于 minRunSeconds")
        }
        guard (0.1...1.0).contains(machine.continueAdaptiveRatio) else {
            throw UsageError("autoContinue.adaptiveRatio 必须在 0.1…1.0")
        }
        guard (1...100).contains(machine.continueAdaptiveMinSamples), (1...200).contains(machine.continueAdaptiveWindow) else {
            throw UsageError("autoContinue 自适应样本数/窗口大小超出有效范围")
        }
        guard (1...100).contains(machine.continueMaxConsecutive) else {
            throw UsageError("autoContinue.maxConsecutive 必须在 1…100")
        }
        machine.continueMessage = machine.continueMessage.trimmingCharacters(in: .whitespacesAndNewlines)
        policy.autoContinue.message = machine.continueMessage
        if machine.autoContinue, machine.continueMessage.isEmpty {
            throw UsageError("autoContinue.message 不能为空")
        }
        func labels(_ values: [String]) -> [String] {
            values.map(LabelPolicy.label).filter { !$0.isEmpty }
        }
        policy.allow = labels(policy.allow)
        policy.prefer = labels(policy.prefer)
        policy.deny = labels(policy.deny)
        policy.reject = labels(policy.reject)
        policy.attention = labels(policy.attention)
        policy.autoContinue.matchPhrases = policy.autoContinue.matchPhrases
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
            .filter { !$0.isEmpty }
        policy.autoContinue.sendButtonLabels = policy.autoContinue.sendButtonLabels
            .map(AutoContinuePolicy.buttonLabel)
            .filter { !$0.isEmpty }
        policy.autoContinue.stopButtonLabels = policy.autoContinue.stopButtonLabels
            .map(AutoContinuePolicy.buttonLabel)
            .filter { !$0.isEmpty }
    }

    var interval: Double { Double(intervalMs) / 1000 }
    var delay: Delay { Delay(press: Double.random(in: pressDelay[0]...pressDelay[1]),
                              navigation: Double.random(in: followDelay[0]...followDelay[1]),
                              sendContinue: Double.random(in: continueDelay[0]...continueDelay[1])) }
}

private final class Runner {
    private let options: Options
    private var machine: ApprovalMachine
    private var session: AccessibilitySession?
    private var timer: Timer?
    private var wakeAt = Double.infinity
    private var lastStatus = ""
    private var recovery = WindowRecovery()
    private var lastSnapshotSummary: String?
    private let timestamp: DateFormatter = {
        let f = DateFormatter()
        f.dateFormat = "HH:mm:ss.SSS"
        return f
    }()

    init(_ options: Options) {
        self.options = options
        let loaded = Self.loadContinueStats(from: options.statsURL)
        machine = ApprovalMachine(options.machine, initialTimingSamples: loaded)
    }

    private static func loadContinueStats(from url: URL) -> [Double] {
        guard let data = try? Data(contentsOf: url), let stats = try? JSONDecoder().decode(PersistedContinueStats.self, from: data) else { return [] }
        return stats.samples.filter { $0.isFinite && $0 > 0 }
    }

    private func saveContinueStats() {
        let payload = PersistedContinueStats(
            samples: machine.continueTimingSamples,
            updatedAt: ISO8601DateFormatter().string(from: Date())
        )
        do {
            let dir = options.statsURL.deletingLastPathComponent()
            try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
            let encoder = JSONEncoder()
            encoder.outputFormatting = [.prettyPrinted, .sortedKeys]
            let data = try encoder.encode(payload)
            try data.write(to: options.statsURL, options: .atomic)
        } catch {
            log("保存自动继续统计失败：\(error.localizedDescription)")
        }
    }

    func run() {
        // 看门狗：计时器因为任何原因丢了（Timer 未生效、被 invalidate、状态机提前 return），
        // 15 秒内也要重新跑一轮，避免进程安静地停在那里什么也不做。
        Timer.scheduledTimer(withTimeInterval: 15, repeats: true) { [weak self] _ in
            guard let self else { return }
            if self.timer?.isValid != true {
                self.wakeAt = .infinity
                self.update()
            }
        }
        arm(after: 0.001)
        CFRunLoopRun()
        session?.stop()
    }

    private func log(_ message: String) { print("[\(timestamp.string(from: Date()))] \(message)") }

    private func status(_ message: String) {
        guard lastStatus != message else { return }
        lastStatus = message
        log(message)
    }

    /// 最近一次快照的耗时。AX 读得越慢，轮询就得越稀疏——否则会把
    /// 对方拖到每次读 5 秒超时，形成"越读越慢"的正反馈。
    private var lastScanSeconds: Double = 0
    private var lastSummaryAt: Double = 0

    private func arm(after delay: Double) {
        let wait = max(0.001, delay)
        let requested = uptime() + wait
        // 已经有一个更早的计时器就让它跑；否则一律重新排。
        if let timer, timer.isValid, requested >= wakeAt - 0.001 { return }
        timer?.invalidate()
        wakeAt = requested
        timer = Timer.scheduledTimer(withTimeInterval: wait, repeats: false) { [weak self] _ in
            guard let self else { return }
            self.wakeAt = .infinity
            self.update()
        }
    }

    @discardableResult
    private func discardSession() -> Bool {
        session?.stop()
        session = nil
        recovery = WindowRecovery()
        lastSnapshotSummary = nil
        let step = machine.sessionEnded()
        if let message = step.message { log(message) }
        if step.done { CFRunLoopStop(CFRunLoopGetCurrent()) }
        return step.done
    }

    private func update() {
        guard AXIsProcessTrusted() else {
            guard !discardSession() else { return }
            status("未获辅助功能权限，等待授权")
            arm(after: 5)
            return
        }
        let apps = geminiApps()
        guard apps.count == 1, let app = apps.first else {
            guard !discardSession() else { return }
            status(apps.isEmpty ? "等待 Gemini 启动" : "发现多个 Gemini 进程，暂停操作")
            arm(after: 2)
            return
        }
        if session?.application.isTerminated == true || session?.application.processIdentifier != app.processIdentifier
            || session?.application.launchDate != app.launchDate {
            guard !discardSession() else { return }
            let new = AccessibilitySession(application: app, policy: options.policy, depth: options.depth)
            session = new
            if options.mode == .observe {
                new.onChange = { [weak self, weak new] in new?.invalidateObservation(); self?.arm(after: 0.06) }
                new.observe()
            }
            let sampleInfo = machine.continueTimingSamples.isEmpty ? "" : "(\(machine.continueTimingSamples.count)样本)"
            status("\(options.mode.rawValue) 启动 pid=\(app.processIdentifier) AXObserver=\(new.observing) dry-run=\(options.machine.dryRun) auto-continue=\(options.machine.autoContinue) min-run=\(Int(machine.effectiveMinRunSeconds))s\(sampleInfo)")
            if options.verbose { dispatchTrace = true; log("时序配置：intervalMs=\(options.intervalMs) pressDelay=\(options.pressDelay) followDelay=\(options.followDelay) continueDelay=\(options.continueDelay)") }
        }
        guard let session else { return }
        let scanStartedAt = uptime()
        let snapshot = session.snapshot(activeWindowID: machine.activeWindowID) { [machine] view in
            machine.hasReadyApproval(in: view, now: uptime())
        }
        let now = uptime()
        let scanMs = Int((now - scanStartedAt) * 1_000)
        if options.verbose {
            let summary = snapshot.windows.map { windows in
                "窗口=\(windows.count) 完整=\(windows.filter(\.complete).count) 选中会话=\(windows.compactMap(\.scope).count)"
                    + " 空闲输入框=\(windows.filter(\.composerEmpty).count) 确认卡=\(windows.reduce(0) { $0 + $1.cards.count })"
                    + " 自动继续候选=\(windows.filter { $0.continuePrompt != nil }.count)"
            } ?? "窗口列表不可读"
            let summaryWithIssues = session.readIssues.isEmpty ? summary : "\(summary) 诊断=\(session.readIssues.sorted().joined(separator: ","))"
            // 变化时立刻打；长时间不变也每 30 秒打一次，便于判断"是真的没事做"还是"卡住了"。
            if summaryWithIssues != lastSnapshotSummary || now - lastSummaryAt > 30 {
                log("AX 快照：\(summaryWithIssues) 读取=\(scanMs)ms")
                lastSnapshotSummary = summaryWithIssues
                lastSummaryAt = now
            }
        }
        var step = machine.tick(snapshot, now: now, delay: options.delay)
        if let message = step.message { log(message) }
        if let recorded = step.recordedContinueRun {
            saveContinueStats()
            log("已记录单轮上限耗时 \(Int(recorded))s（样本=\(machine.continueTimingSamples.count)，当前切屏阈值=\(Int(machine.effectiveMinRunSeconds))s）")
        }
        if options.verbose {
            for timing in step.timings {
                let elapsed = Int((now - timing.startedAt) * 1_000)
                log("耗时：\(timing.stage.rawValue)=\(elapsed)ms（本轮 AX=\(scanMs)ms）")
            }
        }
        if let action = step.action {
            let failure: DispatchFailure?
            let dispatchStartedAt = uptime()
            switch session.perform(action) {
            case .attempted(let result):
                if options.verbose { log("AXPress 请求结果：\(result.rawValue)，等待界面证据") }
                failure = nil
            case .rejected(let result):
                if options.verbose { log("AXPress 未执行：\(result.rawValue)") }
                failure = .rejected
            case .stale: failure = .stale
            }
            if options.verbose {
                log("耗时：AX 动作预检与调用=\(Int((uptime() - dispatchStartedAt) * 1_000))ms")
            }
            if let failure {
                step = machine.dispatchFailed(action, reason: failure, now: uptime())
                if let message = step.message { log(message) }
            }
        }
        if step.done { CFRunLoopStop(CFRunLoopGetCurrent()); return }
        if machine.idle { updateWindowless(snapshot, session: session, now: now) }
        lastScanSeconds = max(0, now - scanStartedAt)
        // Polling and AX notifications only request observations; neither can
        // start an independent action stream or block this run loop with sleeps.
        let adaptiveIdle = max(options.interval, lastScanSeconds * 3)
        arm(after: step.rescan ? 0.06 : machine.wakeInterval(now: uptime(), idleInterval: adaptiveIdle))
    }

    private func updateWindowless(_ snapshot: Snapshot, session: AccessibilitySession, now: Double) {
        let app = session.application
        guard !app.isTerminated else { return }
        let step = recovery.tick(WindowInventory(snapshot), now: now, foreground: app.isActive,
                                 enabled: options.windowless == .hide && !options.machine.dryRun)
        if step.becameWindowless { log("Gemini 没有窗口，等待窗口恢复") }
        guard let action = step.action else { return }
        let (status, raw) = readAX(session.root, "AXWindows")
        let freshWindows = status == .success ? raw as? [AXUIElement] : nil
        let safe = !app.isActive && !app.isTerminated && AXIsProcessTrusted()
        switch action {
        case .reopen:
            if !safe || freshWindows?.isEmpty != true || !reopen(app) { recovery.reopenNotSent() }
        case .hide:
            if safe, freshWindows?.isEmpty == false, app.hide() { log("窗口已恢复并隐藏") }
        }
    }

    private func reopen(_ app: NSRunningApplication) -> Bool {
        guard !app.isTerminated, !app.isActive else { return false }
        if reopenViaAppleEvent(app) { return true }
        return reopenViaLaunchServices(app)
    }

    private func reopenViaAppleEvent(_ app: NSRunningApplication) -> Bool {
        let target = NSAppleEventDescriptor(processIdentifier: app.processIdentifier)
        // Target this running PID, not the app bundle: a ⌘Q race must not relaunch Gemini.
        // Never prompt for Automation permission inside a LaunchAgent; fall through instead.
        guard AEDeterminePermissionToAutomateTarget(target.aeDesc, AEEventClass(kCoreEventClass),
                                                    AEEventID(kAEReopenApplication), false) == noErr else {
            return false
        }
        let event = NSAppleEventDescriptor(eventClass: AEEventClass(kCoreEventClass), eventID: AEEventID(kAEReopenApplication),
                                           targetDescriptor: target, returnID: Int16(kAutoGenerateReturnID),
                                           transactionID: Int32(kAnyTransactionID))
        event.setParam(NSAppleEventDescriptor(boolean: false), forKeyword: AEKeyword(kAEApplicationActivationExpected))
        guard !app.isTerminated, !app.isActive else { return false }
        do {
            _ = try event.sendEvent(options: [.noReply, .neverInteract], timeout: 1)
            return true
        } catch {
            return false
        }
    }

    /// LaunchServices 这条路径不需要任何 TCC 授权，`-g` 也不会把 Gemini 唤到前台；
    /// 实测能恢复原窗口原会话。AppleEvent 被权限挡住时走这里。
    private func reopenViaLaunchServices(_ app: NSRunningApplication) -> Bool {
        guard !app.isTerminated, !app.isActive else { return false }
        let task = Process()
        task.executableURL = URL(fileURLWithPath: "/usr/bin/open")
        task.arguments = app.bundleIdentifier.map { ["-g", "-b", $0] } ?? ["-g", "-a", "Gemini"]
        do {
            try task.run()
            task.waitUntilExit()
        } catch {
            log("后台重开窗口请求未发出")
            return false
        }
        guard task.terminationStatus == 0 else {
            log("后台重开窗口请求未发出（open 退出码 \(task.terminationStatus)）")
            return false
        }
        return true
    }
}

@main
private enum Main {
    static let help = """
    gemini-approve [observe|watch|dump] [options]
      observe     默认；监听 AX 事件并轮询兜底
      watch       纯轮询，使用同一个状态机
      dump        只读打印 Gemini 的辅助功能树（--all / --filter 文字）
      --dry-run   只报告当前会话的候选，不按按钮、不切换会话、不自动发送
      --once      确认一次卡片消失或自动继续后退出；dry-run 为发现一次候选
      --no-follow / --no-switch-back
      --auto-continue / --no-auto-continue / --continue-message 文案
      --labels a,b / --deny a,b
      --interval-ms n / --depth n / --follow-cooldown n / --verbose
    """

    static func main() {
        setvbuf(stdout, nil, _IONBF, 0)
if let raw = ProcessInfo.processInfo.environment["GEMINI_APPROVE_SLOW"], let value = Double(raw) { slowThreshold = value }
        let args = Array(CommandLine.arguments.dropFirst())
        if args.contains("--help") || args.contains("-h") { print(help); return }
        do {
            var options = Options()
            let location = Bundle.main.executableURL?.deletingLastPathComponent()
            let paths = [location?.appendingPathComponent("config.json"),
                         FileManager.default.homeDirectoryForCurrentUser.appendingPathComponent(".local/share/gemini-approve/config.json")]
            if let url = paths.compactMap({ $0 }).first(where: { FileManager.default.fileExists(atPath: $0.path) }) {
                options.load(try JSONDecoder().decode(Config.self, from: Data(contentsOf: url)))
                options.statsURL = url.deletingLastPathComponent().appendingPathComponent("continue-stats.json")
                if options.mode != .dump && !args.contains("dump") { print("config=\(url.path)") }
            }
            try options.parse(args)
            let configured = options
            Thread.detachNewThread {
                if configured.mode == .dump {
                    guard AXIsProcessTrusted() else { fputs("需要辅助功能权限\n", stderr); exit(2) }
                    for app in geminiApps() {
                        print("== Gemini pid=\(app.processIdentifier)")
                        AccessibilitySession(application: app, policy: configured.policy, depth: configured.depth)
                            .dump(filter: configured.filter, all: configured.all)
                    }
                } else {
                    let runner = Runner(configured)
                    withExtendedLifetime(runner) { runner.run() }
                }
                exit(0)
            }
            dispatchMain()
        } catch {
            fputs("gemini-approve: \(error.localizedDescription)\n", stderr)
            exit(1)
        }
    }
}
