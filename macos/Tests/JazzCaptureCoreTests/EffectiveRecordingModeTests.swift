import XCTest

@testable import JazzCaptureCore

final class EffectiveRecordingModeTests: XCTestCase {
    func testRemotePolicyWinsOverManagedAndDefault() {
        let remote = EffectiveRecordingMode.resolve(
            remotePolicyMode: .session, managedPolicyMode: .continuous)
        XCTAssertEqual(remote.mode, .session)
        XCTAssertEqual(remote.source, .remotePolicy)
        XCTAssertFalse(remote.usingDocumentedDefault)

        let managed = EffectiveRecordingMode.resolve(
            remotePolicyMode: nil, managedPolicyMode: .continuous)
        XCTAssertEqual(managed.mode, .continuous)
        XCTAssertEqual(managed.source, .managedPolicy)

        let defaultMode = EffectiveRecordingMode.resolve(remotePolicyMode: nil, managedPolicyMode: nil)
        XCTAssertEqual(defaultMode.mode, .session)
        XCTAssertTrue(defaultMode.usingDocumentedDefault)
        XCTAssertTrue(defaultMode.trayDescription.lowercased().contains("default"))
    }

    func testStartupHonoursRecordingMode() {
        let cases: [(RecordingMode, Bool, Bool, Bool)] = [
            (.continuous, true, false, true),
            (.continuous, false, false, true),
            (.continuous, true, true, false),
            (.session, true, false, true),
            (.session, false, false, false),
        ]
        for (mode, enabled, paused, expected) in cases {
            XCTAssertEqual(
                CaptureStartupDecision.shouldStart(
                    ownsSingleInstance: true, initializationSucceeded: true,
                    recoveryCompleted: true, captureAtLaunchEnabled: enabled,
                    captureAtLaunchPaused: paused, recordingMode: mode),
                expected, "\(mode) enabled=\(enabled) paused=\(paused)")
        }
    }

    func testParsesTheModeInAnyCaseAndRejectsOtherValues() {
        XCTAssertEqual(RecordingMode.parse("continuous"), .continuous)
        XCTAssertEqual(RecordingMode.parse("Session"), .session)
        XCTAssertNil(RecordingMode.parse(nil))
        XCTAssertNil(RecordingMode.parse("always"))
        XCTAssertNil(RecordingMode.parse(" session"))
    }
}
