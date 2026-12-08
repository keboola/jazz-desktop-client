import Foundation

/// Keeps a withdrawal in force on this computer until the controller has applied it. From the
/// click on, a verdict that still allows recording is stale: it was produced before the
/// withdrawal, for example by a refresh that was already running. Such a verdict is turned into
/// "withdrawn". The first verdict that does not allow recording ends the wait.
public struct WithdrawalGuard: Equatable, Sendable {
    public private(set) var isPending = false

    public init() {}

    /// The person chose "Withdraw consent".
    public mutating func request() { isPending = true }

    public mutating func apply(_ verdict: ConsentVerdict) -> ConsentVerdict {
        guard isPending else { return verdict }
        if !verdict.mayRecord {
            isPending = false
            return verdict
        }
        var stale = verdict
        stale.status = .withdrawn
        stale.mayRecord = false
        stale.prompt = .none
        stale.notice = .none
        stale.canWithdraw = false
        stale.canGiveConsent = false
        stale.offeredText = nil
        stale.noticeText = nil
        return stale
    }
}
