import AppKit
import Foundation
import JazzCaptureCore
import SwiftUI

/// `consent-state.json` and `device-policy.json` next to the capture spool, written atomically.
struct FileConsentStorage: ConsentStorage {
    let root: URL

    init(root: URL = FileManager.default.homeDirectoryForCurrentUser
        .appendingPathComponent(".jazz", isDirectory: true))
    {
        self.root = root
    }

    private var ledgerURL: URL { root.appendingPathComponent("consent-state.json") }
    private var policyURL: URL { root.appendingPathComponent("device-policy.json") }

    func readLedger() throws -> String? { try read(ledgerURL) }
    func writeLedger(_ json: String) throws { try write(json, ledgerURL) }
    func readPolicy() throws -> String? { try read(policyURL) }
    func writePolicy(_ json: String) throws { try write(json, policyURL) }

    private func read(_ url: URL) throws -> String? {
        guard FileManager.default.fileExists(atPath: url.path) else { return nil }
        return try String(contentsOf: url, encoding: .utf8)
    }

    private func write(_ json: String, _ url: URL) throws {
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        try Data(json.utf8).write(to: url, options: [.atomic])
    }
}

/// Runs the consent flow and the device policy of `GET /device/policy` for a Mac that Entra ID
/// enrollment configures, as `ConsentCoordinator` does on Windows. The server gives the recording
/// mode, the consent policy, every text and the capture options; the client builds none of them in.
@MainActor
final class ConsentCoordinator {
    static let shared = ConsentCoordinator()

    /// The latest verdict, after the withdrawal guard. Nil until the first evaluation.
    private(set) var verdict: ConsentVerdict?
    /// Called on every change of ``verdict``.
    var onVerdict: ((ConsentVerdict) -> Void)?

    private var controller: ConsentController?
    private var withdrawal = WithdrawalGuard()
    private var loop: Task<Void, Never>?
    private var promptWindow: NSWindow?
    private var promptKey: String?

    /// Consent applies when Entra ID enrollment is configured. A Mac without it keeps today's
    /// behaviour (local-first capture that the person starts), because it has no route to the
    /// server's consent text.
    var isActive: Bool { EntraProvisioner.shared.settings != nil }

    /// False only when consent applies and does not allow recording now.
    var mayRecord: Bool {
        guard isActive else { return true }
        return verdict?.mayRecord ?? false
    }

    var operations: DeviceOperations { (isActive ? verdict?.operations : nil) ?? .default }

    func start() {
        guard loop == nil, isActive else { return }
        let transport = EntraConsentTransport(
            transport: URLSessionJazzServerTransport(),
            tokens: EntraProvisioner.shared.tokens,
            settings: { ManagedSettings.entraEnrollment().settings },
            deviceId: { AgentSettings.shared.archiveEnrollmentRouting?.scope.deviceId },
            clientVersion: AppInfo.shortVersion,
            language: UiLanguageApply.decision.language)
        let controller = ConsentController(
            transport: transport,
            storage: FileConsentStorage(),
            clientVersion: AppInfo.shortVersion,
            publish: { verdict in
                Task { @MainActor in ConsentCoordinator.shared.receive(verdict) }
            })
        self.controller = controller
        loop = Task { @MainActor [weak self] in
            await controller.load()
            while !Task.isCancelled {
                await controller.refresh()
                // No policy yet (no bundle, no token): try again soon, as Windows does.
                let ready = self?.verdict.map { $0.status != .notSetUp } ?? false
                var interval: TimeInterval = 30
                if ready { interval = await controller.refreshInterval }
                try? await Task.sleep(nanoseconds: UInt64(interval * 1_000_000_000))
            }
        }
    }

    /// A policy fetch now, for example right after a new device bundle arrived.
    func refreshSoon() {
        guard let controller else { return start() }
        Task { await controller.refresh() }
    }

    private func receive(_ raw: ConsentVerdict) {
        let next = withdrawal.apply(raw)
        guard next != verdict else { return }
        verdict = next
        onVerdict?(next)
        presentIfNeeded(next)
    }

    // MARK: - Menu actions

    func answerConsentQuestion() {
        guard let verdict, let text = verdict.offeredText else { return }
        showPrompt(text: text, mode: verdict.mode ?? .session, reask: verdict.prompt == .reask)
    }

    func withdraw() {
        guard let controller else { return }
        withdrawal.request()
        if let verdict { receive(verdict) }
        Task { _ = await controller.withdraw() }
    }

    func giveConsentAgain() { answerConsentQuestion() }

    // MARK: - Windows

    private func presentIfNeeded(_ verdict: ConsentVerdict) {
        if verdict.prompt != .none, let text = verdict.offeredText {
            let key = "prompt:\(text.version):\(text.sha256)"
            guard promptKey != key else { return }
            showPrompt(text: text, mode: verdict.mode ?? .session, reask: verdict.prompt == .reask)
        } else if verdict.notice != .none, let text = verdict.noticeText {
            let key = "notice:\(verdict.notice):\(text.version):\(text.sha256)"
            guard promptKey != key else { return }
            showNotice(verdict.notice, text: text, mode: verdict.mode ?? .session, key: key)
        }
    }

    private func showPrompt(text: ServedText, mode: RecordingMode, reask: Bool) {
        promptKey = "prompt:\(text.version):\(text.sha256)"
        let view = ConsentView(
            title: UiText.get("Consent_WindowTitle"),
            text: text.body,
            primary: UiText.get("Consent_Agree"),
            secondary: UiText.get("Consent_Decline"),
            onPrimary: { [weak self] in
                guard let self, let controller = self.controller else { return }
                self.closeWindow()
                Task { @MainActor in
                    let outcome = await controller.agree(shown: text, shownMode: mode)
                    if outcome == .offerChanged, let verdict = self.verdict {
                        self.promptKey = nil
                        self.presentIfNeeded(verdict)
                    }
                }
            },
            onSecondary: { [weak self] in
                guard let self, let controller = self.controller else { return }
                self.closeWindow()
                Task { _ = await controller.decline() }
            })
        show(view)
    }

    private func showNotice(_ notice: ConsentNotice, text: ServedText, mode: RecordingMode, key: String) {
        promptKey = key
        let view = ConsentView(
            title: UiText.get("Consent_NoticeTitle"),
            text: text.body,
            primary: UiText.get("Common_Ok"),
            secondary: nil,
            onPrimary: { [weak self] in
                guard let self, let controller = self.controller else { return }
                self.closeWindow()
                Task { await controller.acknowledgeNotice(notice, shownText: text, shownMode: mode) }
            },
            onSecondary: nil)
        show(view)
    }

    private func show(_ view: ConsentView) {
        closeWindow()
        let window = NSWindow(contentViewController: NSHostingController(rootView: view))
        window.title = UiText.get("Consent_WindowTitle")
        window.styleMask = [.titled]
        window.isReleasedWhenClosed = false
        window.setContentSize(NSSize(width: 520, height: 480))
        window.level = .floating
        window.center()
        NSApp.activate(ignoringOtherApps: true)
        window.makeKeyAndOrderFront(nil)
        promptWindow = window
    }

    private func closeWindow() {
        promptWindow?.close()
        promptWindow = nil
    }
}

/// The served text with its buttons. The body is markdown from the server.
private struct ConsentView: View {
    let title: String
    let text: String
    let primary: String
    let secondary: String?
    let onPrimary: () -> Void
    let onSecondary: (() -> Void)?

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(title).font(.headline)
            ScrollView {
                Text(rendered)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .textSelection(.enabled)
            }
            HStack {
                Spacer()
                if let secondary, let onSecondary {
                    Button(secondary, action: onSecondary)
                }
                Button(primary, action: onPrimary).keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(minWidth: 480, minHeight: 360)
    }

    /// Headings become bold lines and list items bullets: SwiftUI `Text` shows inline markdown only.
    private var rendered: AttributedString {
        let lines = text.components(separatedBy: "\n").map { line -> String in
            let trimmed = line.trimmingCharacters(in: .whitespaces)
            if trimmed.hasPrefix("#") {
                let heading = trimmed.drop(while: { $0 == "#" }).trimmingCharacters(in: .whitespaces)
                return heading.isEmpty ? "" : "**\(heading)**"
            }
            if trimmed.hasPrefix("- ") || trimmed.hasPrefix("* ") {
                return "• " + trimmed.dropFirst(2)
            }
            return line
        }
        let markdown = lines.joined(separator: "\n")
        return (try? AttributedString(
            markdown: markdown,
            options: .init(interpretedSyntax: .inlineOnlyPreservingWhitespace)))
            ?? AttributedString(text)
    }
}
