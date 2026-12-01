import Foundation

enum WindowInventory {
    case unreadable, empty, present

    init(_ snapshot: Snapshot) {
        if let windows = snapshot.windows { self = windows.isEmpty ? .empty : .present }
        else { self = .unreadable }
    }
}

enum RecoveryAction: Equatable { case reopen, hide }

struct RecoveryStep {
    var action: RecoveryAction? = nil
    var becameWindowless = false
}

/// Window recovery belongs to one running process. A failed inventory read is
/// never an empty inventory, and an unrelated late window is never auto-hidden.
struct WindowRecovery {
    private struct Reopen {
        let at: Double
        var mayHide: Bool
    }

    private var emptySince: Double?
    private var reportedEmpty = false
    private var pending: Reopen?
    private var retryAt: Double = 0

    mutating func tick(_ inventory: WindowInventory, now: Double, foreground: Bool, enabled: Bool) -> RecoveryStep {
        if foreground || !enabled { pending?.mayHide = false }
        if let attempt = pending, now >= attempt.at + 8 { pending = nil }
        switch inventory {
        case .unreadable:
            emptySince = nil
            // The next visible window may have been opened manually while blind.
            pending?.mayHide = false
            return RecoveryStep()
        case .present:
            let shouldHide = pending?.mayHide == true && enabled && !foreground
            emptySince = nil
            pending = nil
            reportedEmpty = false
            return RecoveryStep(action: shouldHide ? .hide : nil)
        case .empty:
            let first = !reportedEmpty
            reportedEmpty = true
            let start = emptySince ?? now
            emptySince = start
            guard enabled, !foreground, now >= retryAt, now - start >= 4 else {
                return RecoveryStep(becameWindowless: first)
            }
            retryAt = now + 30
            pending = Reopen(at: now, mayHide: true)
            return RecoveryStep(action: .reopen, becameWindowless: first)
        }
    }

    mutating func reopenNotSent() { pending = nil }
}
