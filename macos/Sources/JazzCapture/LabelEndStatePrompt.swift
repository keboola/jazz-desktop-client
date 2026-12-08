import AppKit
import JazzCaptureCore

/// Asks the user, when they end a label, what the finished state looks like. The answer is
/// optional: Skip (or an empty field) ends the label without one.
@MainActor
enum LabelEndStatePrompt {
    /// Shows the question as a modal alert and returns the trimmed answer, or nil when skipped.
    static func ask(labelName: String) -> String? {
        let alert = NSAlert()
        alert.messageText = "What does the finished state of \"\(labelName)\" look like?"
        alert.informativeText =
            "Describe the result: how do you know this task is done? Type it, or say it aloud "
            + "while this window is open if the microphone records this label. You can also skip."
        alert.addButton(withTitle: "End label")
        alert.addButton(withTitle: "Skip")

        let scroll = NSScrollView(frame: NSRect(x: 0, y: 0, width: 360, height: 96))
        scroll.hasVerticalScroller = true
        scroll.borderType = .bezelBorder
        let text = NSTextView(frame: scroll.contentView.bounds)
        text.isRichText = false
        text.isAutomaticQuoteSubstitutionEnabled = false
        text.font = NSFont.systemFont(ofSize: NSFont.systemFontSize)
        text.autoresizingMask = [.width]
        text.isVerticallyResizable = true
        text.textContainer?.widthTracksTextView = true
        scroll.documentView = text
        alert.accessoryView = scroll
        alert.window.initialFirstResponder = text

        NSApp.activate(ignoringOtherApps: true)
        guard alert.runModal() == .alertFirstButtonReturn else { return nil }
        return LabelEndState.sanitize(text.string)
    }
}
