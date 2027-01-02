import AppKit
import Combine
import JazzCaptureCore
import SwiftUI

@MainActor
final class AppDelegate: NSObject, NSApplicationDelegate, NSWindowDelegate {
    private var statusItem: NSStatusItem!
    private let controller = CaptureController()
    private let connection = KeboolaConnection()
    private let labelPanel = LabelPanelController()
    /// Whether the end-state question is on screen; guards against a second one.
    private var endStatePromptOpen = false
    private let bdmWorkshop = BdmWorkshopController()
    private let coachPanel = CaptureCoachPanel()
    /// Drives the live BDM canvas in the main window during a workshop (set on workshop start,
    /// fed each closed segment via ``CaptureController/onSegmentReady``).
    private let bdmLiveBridge = BdmLiveBridge()
    private let updateClient = GitHubUpdateClient()
    private var availableRelease: UpdateCheck.AvailableRelease?
    private var automaticChecksAllowed = true
    private var updateApplyInFlight = false
    private var updateMenuTitle = ""
    /// Keeps the enrolled device credential alive; surfaces "reconnect this Mac" in the menu when
    /// only a re-enrollment can help (ADR 0005).
    private let tokenRenewer = DeviceTokenRenewer()
    private var settingsWindow: NSWindow?
    private var mainWindow: NSWindow?
    private var guidedExecutionWindow: NSPanel?
    private var guidedExecutionWorkspace: GuidedExecutionWorkspace?
    private var mainModel: SessionListModel?
    private var cancellable: AnyCancellable?
    private var connectionCancellable: AnyCancellable?
    private var archiveUploadCancellable: AnyCancellable?
    /// Ticks once a second to keep the menu-bar recording indicator's elapsed time live.
    private var recTimer: Timer?
    /// Slow re-poke for the update check on long-running instances (menu-bar apps run for
    /// weeks without a relaunch). The actual fetch is throttled to once a day by the
    /// persisted stamp — this timer only asks "is it due yet?".
    private var updateTimer: Timer?
    /// Prevent duplicate workshop starts while the short server capability handshake is in flight.
    private var bdmCapabilityCheckInFlight = false
    /// The person stopped a capture that the recording mode or capture at launch started. Kept
    /// for this run only: the next launch starts capture again.
    private var capturePausedByUser = false
    /// The recording mode last applied, to react to a change from the server or the profile.
    private var appliedRecordingMode: RecordingMode?
    /// Capture at launch starts session mode once per run, as on Windows. After that a session-mode
    /// capture starts only from the menu.
    private var captureAtLaunchUsed = false
    /// Repeats the pause reminder while ``PauseReminder/isDue`` holds; nil when none is due.
    private var pauseReminderTimer: Timer?
    private var pauseReminderWindow: NSWindow?

    func applicationDidFinishLaunching(_ notification: Notification) {
        _ = UiLanguageApply.bootstrap()
        // An LSUIElement (menu-bar) app has no main menu by default, so ⌘C/⌘V/⌘A never reach the
        // focused text field (e.g. the Keboola token field) — paste silently does nothing. Install a
        // minimal Edit menu so the standard editing shortcuts route through the responder chain.
        installEditMenu()
        statusItem = NSStatusBar.system.statusItem(withLength: NSStatusItem.variableLength)
        // Bracketed labeling: the panel reads capture state lazily; ⌥⌘L toggles a label
        // (start when none open, end the open one). The hotkey works system-wide from here on.
        labelPanel.isCapturing = { [weak self] in self?.controller.isCapturing ?? false }
        labelPanel.currentLabel = { [weak self] in self?.controller.currentLabel }
        // Guided capture: the session's declared process inventory (fetched from the Area
        // registry at Start) drives the panel's process picker; empty = Explore (free text).
        labelPanel.processInventory = { [weak self] in self?.controller.processInventory ?? [] }
        labelPanel.onSubmit = { [weak self] label, pickedProcess in
            guard let self else { return }
            self.controller.startLabel(
                name: label,
                userSelectedProcess: pickedProcess,
                recordNarration: self.resolveVoiceForLabel())
        }
        labelPanel.onEnd = { [weak self] in self?.endLabelAskingEndState() }
        labelPanel.registerHotKey()
        coachPanel.onAnswer = { [weak self] in self?.controller.answerCoach($0) }
        coachPanel.onSpokenAnswer = { [weak self] in self?.controller.answerCoachSpoken() }
        coachPanel.onDismiss = { [weak self] in self?.controller.dismissCoach() }
        coachPanel.onMute = { [weak self] in self?.controller.muteCoach() }
        coachPanel.onFinishAnyway = { [weak self] in self?.controller.finishCoachAnyway() }
        controller.onCoachPresentation = { [weak self] prompt, _ in
            guard let self else { return }
            if let prompt {
                self.coachPanel.show(
                    prompt: prompt,
                    spokenAvailable: self.controller.canAnswerCoachSpoken)
            } else {
                self.coachPanel.hide()
            }
        }
        // BDM workshop: the floating panel walks the user through the scripted interview, opening a
        // label segment per question (mic + screenshots) and closing it on Next. Wiring lives here
        // so the capture lifecycle keeps a single owner.
        bdmWorkshop.onStartCapture = { [weak self] in
            guard let self else { return false }
            return await self.controller.startBdmWorkshop()
        }
        bdmWorkshop.onAskQuestion = { [weak self] question in
            self?.controller.startLabel(name: question.text)
        }
        bdmWorkshop.onEndSegment = { [weak self] in self?.controller.endLabel() }
        bdmWorkshop.onStopCapture = { [weak self] in self?.controller.stop() }
        bdmWorkshop.onStarted = { [weak self] in
            guard let self, self.bdmWorkshop.adaptive else { return }
            let reviewAppURL = AgentSettings.shared.reviewAppURL.trimmingCharacters(
                in: .whitespacesAndNewlines)
            guard !reviewAppURL.isEmpty else { return }
            self.bdmLiveBridge.begin(sessionId: self.controller.currentSessionId)
            self.bdmLiveBridge.language = AgentSettings.shared.bdmLanguage
            self.openMain()
        }
        // Live BDM: once a workshop segment's narration audio has uploaded, push the segment (audio
        // + shown screenshots) to the embedded Data App so it runs a turn and the model grows live.
        controller.onSegmentReady = {
            [weak self] sessionId, labelId, label, audioFileId, screenshots in
            self?.bdmLiveBridge.push(
                sessionId: sessionId, labelId: labelId, label: label,
                audioFileId: audioFileId, screenshots: screenshots)
        }
        // Live BDM (the other half): once the Data App runs a turn it relays back the consultant's
        // next question (built from that answer), which the floating panel asks next — so the
        // workshop adapts to what the person says instead of walking the fixed script. The relay
        // also carries "done" (finish) and "fallback" (a failed turn -> drop to the script now).
        bdmLiveBridge.onNextQuestion = { [weak self] outcome in
            self?.bdmWorkshop.receiveAdaptiveQuestion(outcome)
        }
        rebuildMenu()
        // Re-render the menu whenever the capture state OR the Keboola connection changes (so
        // sender status / connection errors show live in the menu).
        cancellable = controller.objectWillChange.sink { [weak self] _ in
            DispatchQueue.main.async {
                self?.rebuildMenu()
                // The sessions sidebar refreshes on capture activity (debounced in the
                // model) — local listing only, no network polling.
                self?.mainModel?.noteCaptureActivity()
            }
        }
        connectionCancellable = connection.objectWillChange.sink { [weak self] _ in
            DispatchQueue.main.async { self?.rebuildMenu() }
        }
        archiveUploadCancellable = controller.archiveUploadManager.objectWillChange.sink {
            [weak self] _ in
            DispatchQueue.main.async {
                self?.rebuildMenu()
                self?.mainModel?.reload()
            }
        }
        // The moment onboarding stores a stream endpoint, wake the sender so any spool backlog
        // (first run, or events captured while offline) ships at once rather than waiting out
        // the reconnect backoff.
        connection.onEndpointStored = { [weak self] in
            self?.controller.nudgeSender()
            // A fresh connect can satisfy the continuous-capture preconditions — start now.
            self?.autoStartCaptureIfEnabled()
            // A newly imported enrollment clears any "reconnect this Mac" state and re-anchors the
            // renewal schedule on the credential that just arrived. `start` is idempotent, so this
            // also brings renewal back after a disconnect stood it down.
            self?.tokenRenewer.start(kickOff: false)
            Task { @MainActor in await self?.tokenRenewer.renewIfDue() }
        }
        // Disconnect, a removed master token, or a failed re-verification deletes the credential;
        // there is nothing left to renew until a new bundle is imported.
        connection.onNetworkAuthorityRevoked = { [weak self] in self?.tokenRenewer.stop() }
        tokenRenewer.onStatusChange = { [weak self] in self?.rebuildMenu() }
        // Keep the menu-bar elapsed time ticking while recording (objectWillChange only fires on
        // event/state changes, not every second).
        let timer = Timer(timeInterval: 1.0, repeats: true) { [weak self] _ in
            // The timer fires on the main run loop, so we are on the main actor at runtime.
            MainActor.assumeIsolated { self?.updateStatusTitle() }
        }
        RunLoop.main.add(timer, forMode: .common)
        recTimer = timer

        AppBundleReplacer.restoreIfNeeded(currentApp: Bundle.main.bundleURL)
        // Update check: poll this repository's releases at most once a day. When a newer
        // macOS pkg is present and `update.auto` allows it, download, verify, and replace
        // the app. Failures stay silent and never block launch.
        Task { @MainActor in await self.runUpdatePass() }
        let update = Timer(timeInterval: 6 * 60 * 60, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated {
                guard let self else { return }
                Task { @MainActor in await self.runUpdatePass() }
            }
        }
        RunLoop.main.add(update, forMode: .common)
        updateTimer = update

        // Launch-time reconnect: if a token was stored on a previous run (and the user left
        // the toggle on), re-verify it in the background — refreshing the detected identity
        // and surfacing an expired token in the menu. Soft-fail, never blocks launch. The
        // spool sender drains regardless (CaptureController starts it unconditionally).
        Task { @MainActor in
            let plan = connectionLaunchPlan(
                hasPendingEnrollment: connection.deviceEnrollmentPending,
                reconnectEnabled: AgentSettings.shared.reconnectOnLaunch,
                hasStoredToken: connection.hasStoredToken
            )
            if plan != .none {
                await connection.reconnectAtLaunch()
                rebuildMenu()
            }
            // Unattended token renewal starts after any launch reconnect, so it reads the
            // credential that reconnect may just have re-proved rather than racing it.
            tokenRenewer.start()
            // Entra ID enrollment fetches and renews the device bundle when a profile, a user
            // preference or this build names the Jazz server and the Entra registrations.
            EntraProvisioner.shared.importBundle = { [weak self] text in
                let accepted = await self?.connection.importEnrollmentReveal(text) ?? false
                // The device id the consent calls need came with the bundle.
                if accepted { ConsentCoordinator.shared.refreshSoon() }
                return accepted
            }
            EntraProvisioner.shared.onStatusChange = { [weak self] in self?.rebuildMenu() }
            EntraProvisioner.shared.start()
            ConsentCoordinator.shared.onVerdict = { [weak self] verdict in
                self?.applyConsentVerdict(verdict)
            }
            ConsentCoordinator.shared.start()
            // Continuous capture (opt-in): once we know we're connected, start capturing
            // automatically so the user just leaves jazz running and brackets work with labels.
            autoStartCaptureIfEnabled()
        }
    }

    /// The menu-bar item's title: a live "● 2:34 · 47" while recording, "○ Jazz" when idle.
    private func updateStatusTitle() {
        if controller.isCapturing, let started = controller.captureStartedAt {
            statusItem.button?.title = RecordingIndicator.menuBarTitle(
                elapsed: Date().timeIntervalSince(started), events: controller.eventCount)
        } else {
            statusItem.button?.title = "○ Jazz"
        }
    }

    /// Install a main menu with an Edit submenu so ⌘X/⌘C/⌘V/⌘A and right-click → Paste work in text
    /// fields. The items use the standard responder-chain selectors (nil target), so they act on
    /// whatever text field is first responder. Without this, a menu-bar app's fields can't paste.
    private func installEditMenu() {
        let mainMenu = NSMenu()

        // App menu (conventional first slot; also gives ⌘Q a home).
        let appItem = NSMenuItem()
        mainMenu.addItem(appItem)
        let appMenu = NSMenu()
        appItem.submenu = appMenu
        appMenu.addItem(
            withTitle: "Quit Jazz Capture", action: #selector(NSApplication.terminate(_:)),
            keyEquivalent: "q"
        )

        // Edit menu — the part that makes paste work.
        let editItem = NSMenuItem()
        mainMenu.addItem(editItem)
        let editMenu = NSMenu(title: "Edit")
        editItem.submenu = editMenu
        editMenu.addItem(withTitle: "Undo", action: Selector(("undo:")), keyEquivalent: "z")
        editMenu.addItem(withTitle: "Redo", action: Selector(("redo:")), keyEquivalent: "Z")
        editMenu.addItem(.separator())
        editMenu.addItem(withTitle: "Cut", action: #selector(NSText.cut(_:)), keyEquivalent: "x")
        editMenu.addItem(withTitle: "Copy", action: #selector(NSText.copy(_:)), keyEquivalent: "c")
        editMenu.addItem(withTitle: "Paste", action: #selector(NSText.paste(_:)), keyEquivalent: "v")
        editMenu.addItem(
            withTitle: "Select All", action: #selector(NSText.selectAll(_:)), keyEquivalent: "a"
        )

        NSApp.mainMenu = mainMenu
    }

    private func rebuildMenu() {
        updateStatusTitle()

        let menu = NSMenu()
        let status = NSMenuItem(title: controller.status, action: nil, keyEquivalent: "")
        status.isEnabled = false
        menu.addItem(status)
        if controller.isCapturing, let started = controller.captureStartedAt {
            let rec = NSMenuItem(
                title: RecordingIndicator.statusLine(
                    elapsed: Date().timeIntervalSince(started),
                    events: controller.eventCount, workshop: controller.isWorkshopSession
                ),
                action: nil, keyEquivalent: ""
            )
            rec.isEnabled = false
            menu.addItem(rec)
        }
        // The open bracketed label (and thus the mic indicator — voice records ONLY while a
        // label is open). The 🔴🎙 prefix doubles as the mic-active indicator.
        if controller.isCapturing, let label = controller.currentLabel {
            let l = NSMenuItem(
                title: "🔴🎙 \(label)".prefix(70).description, action: nil, keyEquivalent: "")
            l.isEnabled = false
            menu.addItem(l)
        }
        if controller.isCapturing {
            let coach = NSMenuItem(
                title: "Coach: \(controller.coachStatus)".prefix(80).description,
                action: nil,
                keyEquivalent: "")
            coach.isEnabled = false
            menu.addItem(coach)
        }
        if let err = controller.lastError {
            let e = NSMenuItem(title: "⚠︎ \(err)".prefix(80).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        let archiveDelivery = controller.archiveUploadManager
        let delivery = NSMenuItem(
            title: "Archive delivery: \(archiveDelivery.status)".prefix(90).description,
            action: nil,
            keyEquivalent: "")
        delivery.isEnabled = false
        menu.addItem(delivery)
        if let uploadError = archiveDelivery.lastError {
            let item = NSMenuItem(
                title: "⚠︎ \(uploadError)".prefix(90).description,
                action: nil,
                keyEquivalent: "")
            item.isEnabled = false
            menu.addItem(item)
        }

        // OTLP/Files counters exist only for the explicit migration compatibility mode.
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            controller.senderStatus.pendingCount > 0
        {
            let p = NSMenuItem(
                title: "⇪ \(controller.senderStatus.pendingCount) batch(es) waiting to ship",
                action: nil, keyEquivalent: ""
            )
            p.isEnabled = false
            menu.addItem(p)
        }
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            let serr = controller.senderStatus.lastError
        {
            let e = NSMenuItem(title: "⚠︎ \(serr)".prefix(80).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        // Narration backlog/error: clips staged on disk waiting to upload (durable — they
        // survive an offline period and a restart), and why an upload is deferred.
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            controller.narrationStatus.pendingCount > 0
        {
            let p = NSMenuItem(
                title: "🎙 \(controller.narrationStatus.pendingCount) narration clip(s) waiting to upload",
                action: nil, keyEquivalent: ""
            )
            p.isEnabled = false
            menu.addItem(p)
        }
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            let nerr = controller.narrationStatus.lastError
        {
            let e = NSMenuItem(title: "⚠︎ \(nerr)".prefix(80).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            controller.artifactStatus.pendingCount > 0
        {
            let p = NSMenuItem(
                title: "⇪ \(controller.artifactStatus.pendingCount) archive artifact(s) waiting to upload",
                action: nil, keyEquivalent: "")
            p.isEnabled = false
            menu.addItem(p)
        }
        if controller.deliveryPolicy.usesLiveCompatibilityProjection,
            let artifactError = controller.artifactStatus.lastError
        {
            let item = NSMenuItem(
                title: "⚠︎ \(artifactError)".prefix(80).description,
                action: nil,
                keyEquivalent: "")
            item.isEnabled = false
            menu.addItem(item)
        }
        if let cerr = connection.lastError {
            let e = NSMenuItem(title: "⚠︎ \(cerr)".prefix(80).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        // The device credential expires hourly. A renewal that can no longer succeed must be
        // visible here — a pilot recording must never stop uploading without anyone noticing.
        if let renewal = tokenRenewer.status.menuMessage {
            let e = NSMenuItem(
                title: "⚠︎ \(renewal)".prefix(110).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        if let entra = EntraProvisioner.shared.statusLine {
            let e = NSMenuItem(
                title: "⚠︎ \(entra)".prefix(110).description, action: nil, keyEquivalent: "")
            e.isEnabled = false
            menu.addItem(e)
        }
        // Tap re-arms: a rising count means the tap callback is too slow (the OS keeps
        // disabling it) — visible here so a capture stall is diagnosable, not silent.
        if controller.tapReArms > 0 {
            let t = NSMenuItem(
                title: "⚠︎ Event tap re-armed \(controller.tapReArms)× this session",
                action: nil, keyEquivalent: ""
            )
            t.isEnabled = false
            menu.addItem(t)
        }
        menu.addItem(.separator())

        if controller.deviceOperations.recordingIdentity == .anonymous {
            // Shown so the person can ask for a copy or deletion of their recordings.
            let id = NSMenuItem(
                title: "Anonymous ID: \(AgentSettings.shared.anonymousRecordingId ?? "created at the next capture")",
                action: nil, keyEquivalent: "")
            id.isEnabled = false
            menu.addItem(id)
        }
        if ConsentCoordinator.shared.isActive {
            let verdict = ConsentCoordinator.shared.verdict
            let line = NSMenuItem(
                title: (verdict?.statusText ?? "Checking the recording policy…").prefix(90).description,
                action: nil, keyEquivalent: "")
            line.isEnabled = false
            menu.addItem(line)
            let mode = NSMenuItem(
                title: effectiveRecordingMode().trayDescription, action: nil, keyEquivalent: "")
            mode.isEnabled = false
            menu.addItem(mode)
            if let verdict, verdict.prompt != .none, verdict.offeredText != nil {
                menu.addItem(menuItem(UiText.get("Tray_AnswerConsent"), #selector(answerConsentQuestion)))
            } else if let verdict, verdict.canGiveConsent, verdict.offeredText != nil {
                menu.addItem(menuItem(UiText.get("Tray_GiveConsentAgain"), #selector(answerConsentQuestion)))
            }
            if verdict?.canWithdraw == true {
                menu.addItem(menuItem(UiText.get("Consent_WithdrawButton"), #selector(withdrawConsent)))
            }
        }
        // Entra ID enrollment is configured: the sign-in that collects a missing consent or
        // account is the next step, not the manual bundle import.
        if EntraProvisioner.shared.settings != nil
            && (EntraProvisioner.shared.signInRequired || !connection.connected)
        {
            let signIn = NSMenuItem(
                title: UiText.get("Tray_SignInWorkAccount"),
                action: #selector(signInWithWorkAccount), keyEquivalent: "")
            signIn.target = self
            menu.addItem(signIn)
        } else if !connection.connected {
            let connect = NSMenuItem(
                title: "Connect Keboola (Settings)…",
                action: #selector(openSettings), keyEquivalent: ""
            )
            connect.target = self
            menu.addItem(connect)
        }

        let toggle = NSMenuItem(
            title: bdmWorkshop.isRunning
                ? "End BDM workshop"
                : (controller.isCapturing
                    ? UiText.get("Tray_PauseCapture") : UiText.get("Tray_ResumeCapture")),
            action: #selector(toggleCapture), keyEquivalent: ""
        )
        toggle.target = self
        menu.addItem(toggle)

        // The Area (scope) the next capture is anchored to (ADR 0002 / docs/AREA_MODEL_PLAN.md).
        // An Area groups related captures — downstream they share one process inventory and one
        // ontology. Picked while idle (the area is fixed once a session's events start streaming),
        // sticky across launches; "General" is the un-anchored default. Hidden mid-capture and
        // during a workshop (a workshop is itself area-agnostic for now).
        if !controller.isCapturing && !bdmWorkshop.isRunning {
            let settings = AgentSettings.shared
            let enrolledScope = settings.archiveUploadScope
            let currentName: String
            if let enrolledScope {
                currentName = enrolledScope.areaId == CaptureScope.generalAreaId
                    ? CaptureScope.generalAreaName
                    : (settings.lastAreaName.isEmpty
                        ? enrolledScope.areaId : settings.lastAreaName)
            } else {
                currentName = settings.lastAreaName.isEmpty
                    ? CaptureScope.generalAreaName : settings.lastAreaName
            }
            let area = NSMenuItem(title: "Area: \(currentName)", action: nil, keyEquivalent: "")
            let submenu = NSMenu()
            if enrolledScope != nil {
                let fixed = NSMenuItem(
                    title: "Fixed by device enrollment", action: nil, keyEquivalent: "")
                fixed.state = .on
                submenu.addItem(fixed)
                area.submenu = submenu
                menu.addItem(area)
            } else {
                let isGeneral = settings.lastAreaId.isEmpty

                let general = NSMenuItem(
                    title: CaptureScope.generalAreaName, action: #selector(useGeneralArea),
                    keyEquivalent: ""
                )
                general.target = self
                general.state = isGeneral ? .on : .off
                submenu.addItem(general)

                // Keep the current non-General pick listed (and checked) so staying on it is one click.
                if !isGeneral {
                    let pick = NSMenuItem(title: currentName, action: nil, keyEquivalent: "")
                    pick.state = .on
                    submenu.addItem(pick)
                }

                submenu.addItem(.separator())
                let newArea = NSMenuItem(
                    title: "New area…", action: #selector(promptNewArea), keyEquivalent: ""
                )
                newArea.target = self
                submenu.addItem(newArea)

                area.submenu = submenu
                menu.addItem(area)
            }
        }

        // Bracketed labeling — ⌥⌘L toggles. With a label open, the item ends it directly
        // (the mic stops); otherwise it opens the start panel (a hint shows while idle). Hidden
        // during a BDM workshop, which owns the label segments itself (one per question).
        if !bdmWorkshop.isRunning {
            let label: NSMenuItem
            if controller.isCapturing, let open = controller.currentLabel {
                label = NSMenuItem(
                    title: "End label — \(open)".prefix(60).description,
                    action: #selector(endLabel), keyEquivalent: "l"
                )
            } else {
                label = NSMenuItem(
                    title: UiText.get("Label_PromptTitle"), action: #selector(openLabelPanel),
                    keyEquivalent: "l"
                )
            }
            label.keyEquivalentModifierMask = [.option, .command]
            label.target = self
            menu.addItem(label)
        }

        // BDM workshop: a guided, narrated recording. A floating panel walks the user through the
        // interview questions; each answer (spoken + shown on screen) is recorded as its own label
        // segment, and the Business Data Model is assembled afterwards in the review app
        // ("Build BDM from recording"). Offered only while idle; "End BDM workshop" stops it.
        if !controller.isCapturing {
            // A submenu lets the user pick the workshop language before starting (the request the
            // app never asked before). The choice is persisted, so the last pick is pre-checked.
            let workshop = NSMenuItem(
                title: "Start BDM workshop session", action: nil, keyEquivalent: ""
            )
            let submenu = NSMenu()
            let current = AgentSettings.shared.bdmLanguage
            for choice in Self.bdmLanguageChoices {
                let item = NSMenuItem(
                    title: choice.label, action: #selector(startWorkshopWithLanguage(_:)),
                    keyEquivalent: ""
                )
                item.target = self
                item.representedObject = choice.value
                item.state = (choice.value == current) ? .on : .off
                submenu.addItem(item)
            }
            workshop.submenu = submenu
            menu.addItem(workshop)
        }

        let main = NSMenuItem(
            title: "Open Jazz…", action: #selector(openMain), keyEquivalent: "o"
        )
        main.target = self
        menu.addItem(main)

        let guided = NSMenuItem(
            title: "Guided execution…",
            action: #selector(openGuidedExecution),
            keyEquivalent: "g")
        guided.target = self
        menu.addItem(guided)

        let settings = NSMenuItem(
            title: UiText.get("Tray_Settings"), action: #selector(openSettings), keyEquivalent: ","
        )
        settings.target = self
        menu.addItem(settings)

        if automaticChecksAllowed, let release = availableRelease {
            let title =
                updateMenuTitle.isEmpty
                ? UiText.format("Tray_UpdateNowFormat", release.version) : updateMenuTitle
            let update = NSMenuItem(
                title: title, action: #selector(installAvailableUpdate), keyEquivalent: "")
            update.target = self
            update.isEnabled = !updateApplyInFlight
            menu.addItem(update)
        }

        menu.addItem(.separator())
        let quit = NSMenuItem(title: "Quit", action: #selector(quit), keyEquivalent: "q")
        quit.target = self
        menu.addItem(quit)

        statusItem.menu = menu
    }

    @objc private func toggleCapture() {
        if bdmWorkshop.isRunning {
            // "Stop capture" during a workshop ends it cleanly: closes the open segment, stops
            // capture, and hides the panel (same as the panel's own End button).
            bdmWorkshop.finish()
        } else if controller.isCapturing {
            capturePausedByUser = true
            // A user stop with a label open asks the end-state question first.
            if controller.currentLabel != nil { endLabelAskingEndState() }
            controller.stop()
        } else {
            capturePausedByUser = false
            controller.start()
        }
        refreshPauseReminder()
        rebuildMenu()
    }

    /// Whether this label records the microphone: the device policy, then the lasting answer,
    /// then the question. Same order as the Windows `TrayHost.ResolveVoiceForLabel`.
    private func resolveVoiceForLabel() -> Bool {
        guard controller.deviceOperations.captureNarration else { return false }
        let state = AgentSettings.shared.voiceConsent
        if VoiceConsent.recordWithoutPrompt(state) { return true }
        guard VoiceConsent.shouldPrompt(state) else { return false }
        let alert = NSAlert()
        alert.messageText = "Would you like to describe what you are doing?"
        alert.informativeText =
            "Jazz will record your microphone until you end this label. "
            + "You can change this later in Jazz Settings."
        alert.addButton(withTitle: "Yes")
        alert.addButton(withTitle: "Not now")
        alert.showsSuppressionButton = true
        alert.suppressionButton?.title = "Don't ask again"
        NSApp.activate(ignoringOtherApps: true)
        let record = alert.runModal() == .alertFirstButtonReturn
        AgentSettings.shared.voiceConsent = VoiceConsent.afterPrompt(
            state, record: record, dontAskAgain: alert.suppressionButton?.state == .on)
        return record
    }

    private func isPauseReminderDue() -> Bool {
        PauseReminder.isDue(
            captureEnabled: controller.deviceOperations.captureEnabled,
            mayRecord: ConsentCoordinator.shared.mayRecord,
            capturing: controller.isCapturing,
            pausedByUser: capturePausedByUser,
            continuous: effectiveRecordingMode().mode == .continuous,
            captureAtLaunch: ManagedSettings.captureAtLaunch.effective(
                userChoice: AgentSettings.shared.continuousCapture))
    }

    /// Starts, restarts or stops the repeating pause reminder after a capture or policy change.
    private func refreshPauseReminder() {
        let interval = PauseReminder.interval(
            policyMinutes: controller.deviceOperations.pauseReminderMinutes)
        guard let interval, isPauseReminderDue() else {
            pauseReminderTimer?.invalidate()
            pauseReminderTimer = nil
            pauseReminderWindow?.close()
            return
        }
        if let timer = pauseReminderTimer, timer.isValid, timer.timeInterval == interval { return }
        pauseReminderTimer?.invalidate()
        let timer = Timer(timeInterval: interval, repeats: true) { [weak self] _ in
            MainActor.assumeIsolated { self?.postPauseReminder() }
        }
        RunLoop.main.add(timer, forMode: .common)
        pauseReminderTimer = timer
    }

    private func postPauseReminder() {
        guard isPauseReminderDue() else { return refreshPauseReminder() }
        if let window = pauseReminderWindow, window.isVisible { return window.orderFrontRegardless() }
        let window = NSWindow(
            contentViewController: NSHostingController(rootView: PauseReminderView { [weak self] in
                self?.pauseReminderWindow?.close()
            }))
        window.title = "Jazz Capture"
        window.styleMask = [.titled]
        window.isReleasedWhenClosed = false
        window.level = .floating
        window.center()
        window.orderFrontRegardless()
        pauseReminderWindow = window
    }

    /// Device policy first, then the profile's `RecordingMode`, then session.
    private func effectiveRecordingMode() -> EffectiveRecordingMode {
        EffectiveRecordingMode.resolve(
            remotePolicyMode: ConsentCoordinator.shared.isActive
                ? ConsentCoordinator.shared.verdict?.mode : nil,
            managedPolicyMode: RecordingMode.parse(ManagedSettings.recordingModeValue))
    }

    /// Applies what the server decided: consent and the administrator's capture switch stop a
    /// running capture; a change of recording mode starts or stops capture as on Windows; the
    /// capture options apply from the next capture start.
    private func applyConsentVerdict(_ verdict: ConsentVerdict) {
        let operations = verdict.operations ?? .default
        controller.deviceOperations = operations
        // Narration off ends an open label at once, so its clip stops now (no end-state question).
        if VoiceConsent.policyEndsNarratedLabel(
            captureNarration: operations.captureNarration,
            capturing: controller.isCapturing,
            narrationRecording: controller.isNarrationRecording),
            !bdmWorkshop.isRunning
        {
            controller.endLabel()
        }
        if let epoch = operations.voiceConsentEpoch {
            AgentSettings.shared.voiceConsent = VoiceConsent.afterPolicyEpoch(
                AgentSettings.shared.voiceConsent, epoch: epoch)
        }
        automaticChecksAllowed = operations.autoUpdate
        if !automaticChecksAllowed { availableRelease = nil }
        // A capture keeps the names it started with. When the company changes "identity in
        // recordings", the capture ends and a continuous client starts a new one with the new names.
        let identityChanged =
            verdict.mayRecord && controller.sessionIdentityMode != operations.recordingIdentity
        if !verdict.mayRecord || identityChanged, controller.isCapturing {
            if bdmWorkshop.isRunning { bdmWorkshop.finish() } else { controller.stop() }
        }
        let mode = effectiveRecordingMode().mode
        if let previous = appliedRecordingMode, previous != mode, mode == .session {
            // Session mode does not restart what it stopped through capture at launch.
            captureAtLaunchUsed = true
            if controller.isCapturing, !bdmWorkshop.isRunning { controller.stop() }
        }
        appliedRecordingMode = mode
        autoStartCaptureIfEnabled()
        refreshPauseReminder()
        rebuildMenu()
    }

    /// Start capture automatically: in continuous recording mode, or in session mode with capture at
    /// launch on (the profile's `CaptureAtLaunch`, else the Settings toggle). Called at launch
    /// (after any reconnect), after a connect and after each policy change. Confirmed-archive mode
    /// is fully offline, so a stored token is required only for live delivery.
    /// Idempotent: never restarts an already-running session (which would create a new sessionId).
    private func autoStartCaptureIfEnabled() {
        guard !controller.isCapturing, !bdmWorkshop.isRunning, !capturePausedByUser else { return }
        guard ConsentCoordinator.shared.mayRecord else { return }
        let captureAtLaunch = ManagedSettings.captureAtLaunch.effective(
            userChoice: AgentSettings.shared.continuousCapture)
        let continuous = effectiveRecordingMode().mode == .continuous
        let wanted = continuous || (captureAtLaunch && !captureAtLaunchUsed)
        guard
            shouldAutoStartCapture(
                continuousCapture: wanted,
                deliveryPolicy: AgentSettings.shared.deliveryPolicy,
                hasStoredToken: connection.hasStoredToken,
                accessibilityGranted: Permissions.status(.accessibility) == .granted
            )
        else { return }
        if !continuous { captureAtLaunchUsed = true }
        controller.start()
        rebuildMenu()
    }

    private func menuItem(_ title: String, _ action: Selector) -> NSMenuItem {
        let item = NSMenuItem(title: title, action: action, keyEquivalent: "")
        item.target = self
        return item
    }

    @objc private func answerConsentQuestion() {
        ConsentCoordinator.shared.answerConsentQuestion()
    }

    @objc private func withdrawConsent() {
        ConsentCoordinator.shared.withdraw()
    }

    @objc private func signInWithWorkAccount() {
        EntraProvisioner.shared.signInInteractively()
    }

    @objc private func openLabelPanel() {
        labelPanel.show()
    }

    @objc private func installAvailableUpdate() {
        Task { @MainActor in
            guard automaticChecksAllowed, let release = availableRelease else { return }
            await applyUpdate(release)
        }
    }

    private func runUpdatePass() async {
        await AutomaticUpdateCheck(
            autoUpdateAllowed: { [weak self] in self?.automaticChecksAllowed ?? true },
            check: { [weak self] in
                guard let self else { return nil }
                return await self.updateClient.check()
            },
            announceAndApply: { [weak self] release in
                await self?.applyUpdate(release)
            }
        ).run()
    }

    private func applyUpdate(_ release: UpdateCheck.AvailableRelease) async {
        guard automaticChecksAllowed, !updateApplyInFlight else { return }
        updateApplyInFlight = true
        availableRelease = release
        updateMenuTitle = UiText.get("Tray_DownloadingUpdate")
        rebuildMenu()
        let updates = FileManager.default.homeDirectoryForCurrentUser
            .appendingPathComponent(".jazz/updates", isDirectory: true)
        let session = URLSession(configuration: .ephemeral)
        updateMenuTitle = UiText.get("Tray_InstallingUpdate")
        rebuildMenu()
        let result = await PkgUpdateApplier().apply(
            release: release,
            updatesDirectory: updates,
            currentApp: Bundle.main.bundleURL,
            session: session)
        updateApplyInFlight = false
        updateMenuTitle = ""
        if result.installed {
            relaunchUpdatedApp()
            return
        }
        rebuildMenu()
    }

    private func relaunchUpdatedApp() {
        let configuration = NSWorkspace.OpenConfiguration()
        configuration.createsNewApplicationInstance = true
        NSWorkspace.shared.openApplication(
            at: Bundle.main.bundleURL, configuration: configuration
        ) { _, _ in
            DispatchQueue.main.async { NSApp.terminate(nil) }
        }
    }

    /// End the open bracketed label directly from the menu (mirrors ⌥⌘L while a label is open).
    @objc private func endLabel() {
        endLabelAskingEndState()
        rebuildMenu()
    }

    /// Asks what the finished state looks like, then ends the open label with the answer. The label
    /// (and its microphone, when it records) stays open while the question is on screen, so the
    /// user can also say the answer aloud. Skip ends the label without an end state.
    private func endLabelAskingEndState() {
        guard !endStatePromptOpen, controller.isCapturing,
            let labelId = controller.currentLabelId,
            let labelName = controller.currentLabel
        else { return }
        endStatePromptOpen = true
        defer { endStatePromptOpen = false }
        let endState = LabelEndStatePrompt.ask(labelName: labelName)
        // The modal loop keeps the menu working, so the capture may have stopped or the label
        // changed under the prompt. End only the label the question was about.
        guard controller.isCapturing, controller.currentLabelId == labelId else { return }
        controller.endLabel(endState: endState)
    }

    /// Anchor the next capture to the default "General" Area — clears the sticky pick so the
    /// processor applies its own General default (we send no area.id at all).
    @objc private func useGeneralArea() {
        guard AgentSettings.shared.archiveUploadScope == nil else { return }
        AgentSettings.shared.lastAreaId = ""
        AgentSettings.shared.lastAreaName = ""
        rebuildMenu()
    }

    /// Prompt for a new Area name, mint a stable kebab-case id from it (``CaptureScope``), and make
    /// it the sticky pick for the next capture. Empty/cancelled leaves the current pick unchanged.
    /// The id is minted here (not downstream) so it's the one stable handle the processor groups by.
    @objc private func promptNewArea() {
        guard AgentSettings.shared.archiveUploadScope == nil else { return }
        let alert = NSAlert()
        alert.messageText = "New Area"
        alert.informativeText =
            "Name the area of work the next capture belongs to (e.g. \"Merchant Onboarding\"). "
            + "Captures in the same area share one process inventory and one ontology."
        alert.addButton(withTitle: "Use this area")
        alert.addButton(withTitle: "Cancel")
        let field = NSTextField(frame: NSRect(x: 0, y: 0, width: 240, height: 24))
        field.placeholderString = "Area name"
        alert.accessoryView = field
        alert.window.initialFirstResponder = field
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        let name = field.stringValue.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !name.isEmpty else { return }
        AgentSettings.shared.lastAreaName = name
        AgentSettings.shared.lastAreaId = CaptureScope.mintAreaId(from: name)
        rebuildMenu()
    }

    /// Languages offered for a BDM workshop (menu label -> value passed to the backend, which writes
    /// the questions AND the model's wording in it). Empty value = Auto (mirror the spoken
    /// narration). Mirrors the L4 output-language choices in the SPA for consistency.
    private static let bdmLanguageChoices: [(label: String, value: String)] = [
        ("Auto (mirror narration)", ""),
        ("English", "English"),
        ("Čeština", "Czech"),
        ("Deutsch", "German"),
        ("Español", "Spanish"),
        ("Français", "French"),
    ]

    /// Pick the workshop language (persisted as the new default), then start. Every submenu item
    /// points here, carrying its language in ``representedObject``; Auto is the empty string.
    @objc private func startWorkshopWithLanguage(_ sender: NSMenuItem) {
        AgentSettings.shared.bdmLanguage = (sender.representedObject as? String) ?? ""
        startWorkshop()
    }

    /// Start a BDM workshop: the floating panel guides the scripted interview while capture records
    /// each spoken+shown answer as its own label segment. When a review app is configured, the main
    /// window also opens in LIVE mode — each closed segment is pushed to the embedded Data App so
    /// the Business Data Model assembles itself on screen as the interview proceeds (it can still be
    /// rebuilt afterwards in the review app via "Build BDM from recording").
    @objc private func startWorkshop() {
        guard !bdmWorkshop.isRunning, !bdmCapabilityCheckInFlight else { return }
        let reviewAppURL = AgentSettings.shared.reviewAppURL.trimmingCharacters(
            in: .whitespacesAndNewlines)
        guard !reviewAppURL.isEmpty else {
            bdmWorkshop.adaptive = false
            bdmWorkshop.start()
            rebuildMenu()
            return
        }
        bdmCapabilityCheckInFlight = true
        Task { @MainActor [weak self] in
            guard let self else { return }
            defer {
                self.bdmCapabilityCheckInFlight = false
                self.rebuildMenu()
            }
            let adaptive: Bool
            do {
                let client = try BdmServerCapabilityHTTPClient(reviewAppURL: reviewAppURL)
                adaptive = try await client.capabilities().adaptiveWorkshopEnabled
            } catch {
                // The archive-first capture remains useful offline. A failed or old server starts
                // the deterministic local workshop immediately instead of showing a fake spinner.
                NSLog("jazz: BDM capability handshake unavailable; using local script")
                adaptive = false
            }
            self.bdmWorkshop.adaptive = adaptive
            self.bdmWorkshop.start()
        }
    }

    @objc private func openMain() {
        let settings = AgentSettings.shared
        if mainModel == nil {
            // The sidebar reads the capture controller's own spool — instant, local.
            mainModel = SessionListModel(
                spool: controller.spool,
                archiveUploads: controller.archiveUploadManager)
        }
        if mainWindow == nil, let model = mainModel {
            let view = MainView(
                model: model,
                archiveUploads: controller.archiveUploadManager,
                liveBridge: bdmLiveBridge,
                reviewAppURL: settings.reviewAppURL,
                onMessage: { [weak self] type in
                    if type == "openSettings" {
                        Task { @MainActor in self?.openSettings() }
                    }
                }
            )
            let window = NSWindow(contentViewController: NSHostingController(rootView: view))
            window.title = "Jazz"
            window.styleMask = [.titled, .closable, .miniaturizable, .resizable]
            window.isReleasedWhenClosed = false
            window.setContentSize(NSSize(width: 1100, height: 720))
            window.delegate = self
            mainWindow = window
        }
        // The big window is a real app surface, so become a regular app while it's open: it then
        // shows in the Dock, ⌘-Tab, and gets the menu bar. (LSUIElement keeps us menu-bar-only at
        // rest.) Reverted to .accessory when the window closes (windowWillClose).
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        mainWindow?.center()
        mainWindow?.makeKeyAndOrderFront(nil)
        mainModel?.reload()
    }

    /// Separate native surface for server-authorized human guidance. It is never opened from a raw
    /// capture/evidence timeline and owns no input-injection API.
    @objc private func openGuidedExecution() {
        if guidedExecutionWorkspace == nil {
            guidedExecutionWorkspace = GuidedExecutionWorkspace(
                root: controller.spool.root.appendingPathComponent(
                    "guided-execution", isDirectory: true))
        }
        if guidedExecutionWindow == nil, let workspace = guidedExecutionWorkspace {
            let view = GuidedExecutionView(
                workspace: workspace,
                onOpenSettings: { [weak self] in
                    Task { @MainActor in self?.openSettings() }
                })
            let panel = NSPanel(contentViewController: NSHostingController(rootView: view))
            panel.title = "Jazz — Guided execution"
            panel.styleMask = [.titled, .closable, .resizable, .utilityWindow]
            panel.isReleasedWhenClosed = false
            panel.level = .floating
            panel.hidesOnDeactivate = false
            panel.collectionBehavior = [.canJoinAllSpaces, .fullScreenAuxiliary]
            panel.setContentSize(NSSize(width: 700, height: 760))
            panel.delegate = self
            guidedExecutionWindow = panel
        }
        NSApp.setActivationPolicy(.regular)
        NSApp.activate(ignoringOtherApps: true)
        guidedExecutionWindow?.center()
        guidedExecutionWindow?.makeKeyAndOrderFront(nil)
    }

    /// When the main window closes, drop back to a menu-bar-only accessory app.
    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? NSWindow else { return }
        guard closing === mainWindow || closing === guidedExecutionWindow else { return }
        let anotherPrimaryWindowVisible =
            (closing !== mainWindow && mainWindow?.isVisible == true)
            || (closing !== guidedExecutionWindow && guidedExecutionWindow?.isVisible == true)
        if !anotherPrimaryWindowVisible {
            NSApp.setActivationPolicy(.accessory)
        }
    }

    @objc private func openSettings() {
        if settingsWindow == nil {
            let host = NSHostingController(rootView: SettingsView(connection: connection))
            let window = NSWindow(contentViewController: host)
            window.title = "Jazz Capture — Settings"
            window.styleMask = [.titled, .closable]
            window.isReleasedWhenClosed = false
            window.setContentSize(NSSize(width: 500, height: 820))
            settingsWindow = window
        }
        NSApp.activate(ignoringOtherApps: true)
        settingsWindow?.center()
        settingsWindow?.makeKeyAndOrderFront(nil)
    }

    @objc private func quit() {
        NSApp.terminate(nil)  // applicationShouldTerminate finishes capture + flushes the spool
    }

    /// Opening Jazz again (Finder, Launchpad, `open -a`) while it runs shows its status, so a
    /// person whose menu bar hides the Jazz item still reaches it, as on Windows.
    func applicationShouldHandleReopen(_ sender: NSApplication, hasVisibleWindows flag: Bool) -> Bool {
        if !flag { openSettings() }
        return true
    }

    /// Finish capture and let the spool sender settle before dying: `.terminateLater` plus a
    /// bounded drain (5s, inside ``CaptureController/shutdown(deadline:)``). The spool
    /// persists everything, so the deadline only trades promptness — never data (leftovers
    /// ship on the next launch).
    func applicationShouldTerminate(_ sender: NSApplication) -> NSApplication.TerminateReply {
        // Stand renewal down first: its timers, wake/reachability observers and session must not
        // outlive the app, and a renewal started during the drain could not be committed anyway.
        tokenRenewer.stop()
        Task { @MainActor in
            await controller.shutdown()
            NSApp.reply(toApplicationShouldTerminate: true)
        }
        return .terminateLater
    }
}
