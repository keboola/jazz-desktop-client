import XCTest

@testable import JazzCaptureCore

final class ManagedConfigurationTests: XCTestCase {
    private let url = "https://jazz.example.com/"
    private let client = "11111111-2222-3333-4444-555555555555"
    private let api = "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE"

    private func entra(_ url: String?, _ client: String?, _ api: String?) -> [String: Any] {
        var values: [String: Any] = [:]
        values["EnrollmentServerUrl"] = url
        values["EntraClientId"] = client
        values["EntraApiId"] = api
        return values
    }

    func testProfileSetWinsAndIsNormalized() {
        let source = StaticManagedPreferenceSource(
            forced: entra(url, client, api),
            user: entra("https://other.example.com", client, api))
        let read = EntraEnrollmentConfiguration.read(source)
        XCTAssertNil(read.detail)
        XCTAssertEqual(read.settings?.serverURL, "https://jazz.example.com")
        XCTAssertEqual(read.settings?.apiId, api.lowercased())
        XCTAssertEqual(read.settings?.origin, .profile)
        XCTAssertEqual(read.settings?.scope, api.lowercased() + "/Jazz.Device.Enroll")
        XCTAssertEqual(
            read.settings?.startURL.absoluteString, "https://jazz.example.com/device/entra/bundle/start")
    }

    func testPartialProfileSetIsAnErrorAndDoesNotFallBack() {
        let source = StaticManagedPreferenceSource(
            forced: entra(url, nil, nil), user: entra(url, client, api))
        let read = EntraEnrollmentConfiguration.read(source)
        XCTAssertNil(read.settings)
        XCTAssertNotNil(read.detail)
    }

    func testUserPreferenceThenBuiltIn() {
        let user = EntraEnrollmentConfiguration.read(
            StaticManagedPreferenceSource(user: entra(url, client, api)))
        XCTAssertEqual(user.settings?.origin, .userPreference)

        let builtIn = EntraEnrollmentConfiguration.read(
            StaticManagedPreferenceSource(), builtIn: (url, client, api))
        XCTAssertEqual(builtIn.settings?.origin, .builtIn)

        let none = EntraEnrollmentConfiguration.read(StaticManagedPreferenceSource())
        XCTAssertNil(none.settings)
        XCTAssertNil(none.detail)
    }

    func testServerURLRules() {
        XCTAssertNil(EntraEnrollmentConfiguration.normalizeServerURL("http://jazz.example.com"))
        XCTAssertNil(EntraEnrollmentConfiguration.normalizeServerURL("https://jazz.example.com/?a=1"))
        XCTAssertNil(EntraEnrollmentConfiguration.normalizeServerURL("https://jazz.example.com/#x"))
        XCTAssertNil(EntraEnrollmentConfiguration.normalizeServerURL("https://u:p@jazz.example.com"))
        XCTAssertEqual(
            EntraEnrollmentConfiguration.normalizeServerURL("https://jazz.example.com/app//"),
            "https://jazz.example.com/app")
        XCTAssertNil(EntraEnrollmentConfiguration.canonicalGUID("not-a-guid"))
        XCTAssertNil(EntraEnrollmentConfiguration.canonicalGUID("{\(client)}"))
    }

    func testCaptureAtLaunchRanks() {
        func read(_ value: Any?) -> ManagedCaptureAtLaunch {
            var forced: [String: Any] = [:]
            forced["CaptureAtLaunch"] = value
            return ManagedCaptureAtLaunch.read(StaticManagedPreferenceSource(forced: forced))
        }
        XCTAssertEqual(read(nil), .notSet)
        XCTAssertEqual(read(true), .enabled)
        XCTAssertEqual(read(false), .notSet)
        XCTAssertEqual(read(1), .enabled)
        XCTAssertEqual(read(2), .malformed)
        XCTAssertEqual(read("yes"), .malformed)
        XCTAssertTrue(ManagedCaptureAtLaunch.notSet.effective(userChoice: true))
        XCTAssertFalse(ManagedCaptureAtLaunch.malformed.effective(userChoice: true))
        XCTAssertTrue(ManagedCaptureAtLaunch.enabled.effective(userChoice: false))
        // A user preference is not a profile: it never ranks as an admin value.
        XCTAssertEqual(
            ManagedCaptureAtLaunch.read(StaticManagedPreferenceSource(user: ["CaptureAtLaunch": true])),
            .notSet)
    }

    func testDelivery() {
        XCTAssertEqual(
            ManagedDeliveryPolicy.read(StaticManagedPreferenceSource(forced: ["DeliveryPolicy": " Live "])),
            .live)
        XCTAssertNil(ManagedDeliveryPolicy.read(StaticManagedPreferenceSource(forced: ["DeliveryPolicy": "x"])))
        XCTAssertNil(ManagedDeliveryPolicy.read(StaticManagedPreferenceSource(user: ["DeliveryPolicy": "live"])))

        XCTAssertTrue(EffectiveDelivery.usesLiveDelivery(managed: nil, entraProvisioned: true, userChoiceIsLive: false))
        XCTAssertFalse(EffectiveDelivery.usesLiveDelivery(managed: nil, entraProvisioned: false, userChoiceIsLive: false))
        XCTAssertTrue(EffectiveDelivery.usesLiveDelivery(managed: nil, entraProvisioned: false, userChoiceIsLive: true))
        XCTAssertFalse(EffectiveDelivery.usesLiveDelivery(managed: .archive, entraProvisioned: true, userChoiceIsLive: true))
        XCTAssertTrue(EffectiveDelivery.usesLiveDelivery(managed: .live, entraProvisioned: false, userChoiceIsLive: false))
    }
}
