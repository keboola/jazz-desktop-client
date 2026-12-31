import SwiftUI

/// The pause reminder. A window rather than a notification, as on Windows, so it is seen even
/// when notifications are off for Jazz.
struct PauseReminderView: View {
    let onOK: () -> Void

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            Text(
                "Jazz Capture is still paused. If that is intentional, you can ignore this. "
                    + "Resume capture when you want recording to continue."
            )
            .fixedSize(horizontal: false, vertical: true)
            HStack {
                Spacer()
                Button("OK", action: onOK).keyboardShortcut(.defaultAction)
            }
        }
        .padding(20)
        .frame(width: 360)
    }
}
