import XCTest

@testable import JazzCaptureCore

final class UpdateCheckTests: XCTestCase {
    private let digest = "sha256:" + String(repeating: "a", count: 64)

    func testSelectsOnlyNewerStableMacPkg() throws {
        let json = "[" + release("v0.26.4") + "," + release("v0.30.0-rc1", prerelease: true) + "]"
        let found = try XCTUnwrap(
            UpdateCheck.tryGetNewer(current: "0.26.3", releasesJSON: Data(json.utf8)))
        XCTAssertEqual(found.version, "0.26.4")
        XCTAssertEqual(
            found.packageURL.absoluteString,
            "https://github.com/keboola/jazz-desktop-client/releases/download/v0.26.4/JazzCapture-0.26.4-macos-unsigned.pkg"
        )
        XCTAssertEqual(found.sha256, String(repeating: "a", count: 64))
        XCTAssertEqual(found.size, 12)
        XCTAssertTrue(found.unsigned)
    }

    func testPrefersSignedPkgWhenBothAssetsExist() throws {
        let json = "[" + release("v0.27.0", includeSigned: true) + "]"
        let found = try XCTUnwrap(
            UpdateCheck.tryGetNewer(current: "0.26.3", releasesJSON: Data(json.utf8)))
        XCTAssertFalse(found.unsigned)
        XCTAssertTrue(found.packageURL.absoluteString.hasSuffix("JazzCapture-0.27.0-macos.pkg"))
    }

    func testRejectsMalformedAndNonAllowlistedUrls() {
        let rejected = [
            "not-json",
            "{}",
            #"[{"tag_name":"v9.0.0","html_url":"http://evil.invalid","draft":false,"prerelease":false}]"#,
            #"[{"tag_name":"v9.0.0","html_url":"https://github.com/other/repo/releases/tag/v9.0.0","draft":false,"prerelease":false}]"#,
            "[" + release("v9.0.0", htmlRepo: "jazz-windows-releases") + "]",
            #"[{"tag_name":"v9.0.0","html_url":"https://github.com/keboola/jazz-desktop-client/releases/tag/v8.0.0","draft":false,"prerelease":false}]"#,
            #"[{"tag_name":"v9.0.0.0","html_url":"https://github.com/keboola/jazz-desktop-client/releases/tag/v9.0.0.0","draft":false,"prerelease":false}]"#,
            "[" + release("v9.0.0", digest: "sha256:dead") + "]",
            "[" + release("v9.0.0", size: UpdateCheck.maximumPackageBytes + 1) + "]",
            "[" + release("v9.0.0", assetName: "JazzCapture-0.26.5-macos-unsigned.pkg") + "]",
            "[" + release("v9.0.0", assetName: "JazzCapture-9.0.0-win-x64.msi") + "]",
        ]
        for json in rejected {
            XCTAssertNil(
                UpdateCheck.tryGetNewer(current: "0.26.3", releasesJSON: Data(json.utf8)), json)
        }
    }

    func testIgnoresEqualOlderDraftAndPrereleaseVersions() {
        let json =
            "[" + release("v0.26.3") + "," + release("v0.26.2") + ","
            + release("v0.27.0", draft: true) + "," + release("v0.28.0", prerelease: true) + "]"
        XCTAssertNil(UpdateCheck.tryGetNewer(current: "0.26.3", releasesJSON: Data(json.utf8)))
    }

    func testDevBuildNeverSeesAnUpdate() {
        let json = "[" + release("v9.0.0") + "]"
        XCTAssertNil(UpdateCheck.tryGetNewer(current: "dev", releasesJSON: Data(json.utf8)))
    }

    func testNewerPatchMinorMajor() {
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1", latest: "0.21.2"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1", latest: "0.22.0"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1", latest: "1.0.0"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.9.0", latest: "0.10.0"))
    }

    func testEqualAndOlderAreNotNewer() {
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0.21.1"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0.21.0"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "1.0.0", latest: "0.99.99"))
    }

    func testVPrefixToleratedOnEitherSide() {
        XCTAssertTrue(UpdateCheck.isNewer(current: "v0.21.1", latest: "v0.22.0"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1", latest: "v0.22.0"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "v0.21.1", latest: "0.22.0"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "v0.21.1", latest: "V0.21.1"))
    }

    func testUnequalComponentCountsZeroPad() {
        XCTAssertFalse(UpdateCheck.isNewer(current: "1.2", latest: "1.2.0"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "1.2.0", latest: "1.2"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "1.2", latest: "1.2.1"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "1.2.1", latest: "1.2"))
    }

    func testPrereleaseSuffixesCompareOnNumericCore() {
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1", latest: "0.22.0-rc.1"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0.21.1-rc.1"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0.21.1+5"))
        XCTAssertTrue(UpdateCheck.isNewer(current: "0.21.1-rc.1", latest: "0.21.2"))
    }

    func testMalformedVersionsAreNeverNewer() {
        XCTAssertFalse(UpdateCheck.isNewer(current: "dev", latest: "v0.22.0"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "latest"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "", latest: "v0.22.0"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: ""))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "v"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0..1"))
        XCTAssertFalse(UpdateCheck.isNewer(current: "0.21.1", latest: "0.x.1"))
    }

    func testShouldCheckThrottle() {
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        XCTAssertTrue(UpdateCheck.shouldCheck(now: now, lastCheck: nil))
        XCTAssertFalse(
            UpdateCheck.shouldCheck(now: now, lastCheck: now.addingTimeInterval(-2 * 3600)))
        XCTAssertTrue(
            UpdateCheck.shouldCheck(now: now, lastCheck: now.addingTimeInterval(-25 * 3600)))
        XCTAssertTrue(
            UpdateCheck.shouldCheck(
                now: now, lastCheck: now.addingTimeInterval(-UpdateCheck.checkInterval)))
        XCTAssertFalse(UpdateCheck.shouldCheck(now: now, lastCheck: now.addingTimeInterval(3600)))
    }

    private func release(
        _ tag: String,
        draft: Bool = false,
        prerelease: Bool = false,
        htmlRepo: String = "jazz-desktop-client",
        digest: String? = nil,
        size: Int64 = 12,
        assetName: String? = nil,
        includeSigned: Bool = false
    ) -> String {
        let version = tag.hasPrefix("v") ? String(tag.dropFirst()) : tag
        let file = assetName ?? "JazzCapture-\(version)-macos-unsigned.pkg"
        let html = "https://github.com/keboola/\(htmlRepo)/releases/tag/\(tag)"
        let download =
            "https://github.com/keboola/jazz-desktop-client/releases/download/\(tag)/\(file)"
        let digestValue = digest ?? self.digest
        var assets =
            #"{"name":"\#(file)","browser_download_url":"\#(download)","digest":"\#(digestValue)","size":\#(size)}"#
        if includeSigned {
            let signed = "JazzCapture-\(version)-macos.pkg"
            let signedURL =
                "https://github.com/keboola/jazz-desktop-client/releases/download/\(tag)/\(signed)"
            assets =
                #"{"name":"\#(signed)","browser_download_url":"\#(signedURL)","digest":"\#(digestValue)","size":\#(size)},"#
                + assets
        }
        return
            #"{"tag_name":"\#(tag)","html_url":"\#(html)","draft":\#(draft),"prerelease":\#(prerelease),"assets":[\#(assets)]}"#
    }
}
