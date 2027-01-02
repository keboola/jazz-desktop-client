import Foundation
import JazzCaptureCore

/// One pass of the background update loop. When the device policy turns automatic updates
/// off, the pass asks nothing, downloads nothing and installs nothing.
final class AutomaticUpdateCheck {
    private let autoUpdateAllowed: () -> Bool
    private let check: () async -> UpdateCheck.AvailableRelease?
    private let announceAndApply: (UpdateCheck.AvailableRelease) async -> Void

    init(
        autoUpdateAllowed: @escaping () -> Bool,
        check: @escaping () async -> UpdateCheck.AvailableRelease?,
        announceAndApply: @escaping (UpdateCheck.AvailableRelease) async -> Void
    ) {
        self.autoUpdateAllowed = autoUpdateAllowed
        self.check = check
        self.announceAndApply = announceAndApply
    }

    func run() async {
        if !autoUpdateAllowed() { return }
        guard let release = await check() else { return }
        if !autoUpdateAllowed() { return }
        await announceAndApply(release)
    }
}
