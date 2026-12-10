import AppKit

// Menu-bar (accessory) agent — no Dock icon, no main window. Top-level code runs on the
// main thread at launch, so we adopt the main actor to construct the AppKit objects.
MainActor.assumeIsolated {
    // One Jazz per user session: a second start (LaunchAgent, installer, Finder) brings the running
    // instance forward and exits before it opens the spool, so two instances never capture.
    let me = NSRunningApplication.current.processIdentifier
    if let bundleId = Bundle.main.bundleIdentifier,
        let running = NSRunningApplication.runningApplications(withBundleIdentifier: bundleId)
            .first(where: { $0.processIdentifier != me })
    {
        running.activate()
        exit(0)
    }
    let app = NSApplication.shared
    let delegate = AppDelegate()
    app.delegate = delegate
    app.setActivationPolicy(.accessory)
    app.run()
}
