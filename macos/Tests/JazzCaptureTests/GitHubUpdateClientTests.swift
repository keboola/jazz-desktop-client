import Foundation
import XCTest

@testable import JazzCapture
@testable import JazzCaptureCore

final class GitHubUpdateClientTests: XCTestCase {
    override func tearDown() {
        UpdateClientURLProtocol.reset()
        super.tearDown()
    }

    func testPersistsThrottleBeforeRequestAndReportsOnlyNewerTrustedRelease() async {
        var lastCheck: Date?
        let now = Date(timeIntervalSince1970: 1_800_000_000)
        var calls = 0
        UpdateClientURLProtocol.handler = { request in
            calls += 1
            XCTAssertEqual(
                request.url?.absoluteString,
                "https://api.github.com/repos/keboola/jazz-desktop-client/releases")
            XCTAssertEqual(lastCheck, now)
            XCTAssertEqual(request.value(forHTTPHeaderField: "User-Agent"), "JazzCapture/0.26.3")
            let body = Self.feed(tag: "v0.26.4")
            return (200, Data(body.utf8), ["Content-Type": "application/json"])
        }
        let client = GitHubUpdateClient(
            session: Self.session(),
            currentVersion: { "0.26.3" },
            lastCheck: { lastCheck },
            recordCheck: { lastCheck = $0 },
            clock: { now },
            interval: 12 * 60 * 60)

        let release = await client.check()
        XCTAssertEqual(release?.version, "0.26.4")
        XCTAssertEqual(calls, 1)

        let second = await client.check()
        XCTAssertNil(second)
        XCTAssertEqual(calls, 1)
    }

    func testRejectsBodyOverOneMegabyte() async {
        var lastCheck: Date?
        UpdateClientURLProtocol.handler = { _ in
            (200, Data(count: UpdateCheck.maximumFeedBytes + 1), [:])
        }
        let client = GitHubUpdateClient(
            session: Self.session(),
            currentVersion: { "0.26.3" },
            lastCheck: { lastCheck },
            recordCheck: { lastCheck = $0 },
            clock: Date.init,
            interval: 0)

        let release = await client.check()
        XCTAssertNil(release)
        XCTAssertNotNil(lastCheck)
    }

    func testNetworkFailureIsInformationalAndStillThrottled() async {
        var lastCheck: Date?
        UpdateClientURLProtocol.handler = { _ in
            throw URLError(.notConnectedToInternet)
        }
        let client = GitHubUpdateClient(
            session: Self.session(),
            currentVersion: { "0.26.3" },
            lastCheck: { lastCheck },
            recordCheck: { lastCheck = $0 },
            clock: Date.init,
            interval: 0)

        let release = await client.check()
        XCTAssertNil(release)
        XCTAssertNotNil(lastCheck)
    }

    private static func session() -> URLSession {
        let configuration = URLSessionConfiguration.ephemeral
        configuration.protocolClasses = [UpdateClientURLProtocol.self]
        return URLSession(configuration: configuration)
    }

    private static func feed(tag: String) -> String {
        let version = String(tag.dropFirst())
        let file = "JazzCapture-\(version)-macos-unsigned.pkg"
        let sha = String(repeating: "a", count: 64)
        return """
            [{"tag_name":"\(tag)","html_url":"https://github.com/keboola/jazz-desktop-client/releases/tag/\(tag)","draft":false,"prerelease":false,"assets":[{"name":"\(file)","browser_download_url":"https://github.com/keboola/jazz-desktop-client/releases/download/\(tag)/\(file)","digest":"sha256:\(sha)","size":12}]}]
            """
    }
}

final class UpdateClientURLProtocol: URLProtocol {
    static var handler: ((URLRequest) throws -> (Int, Data, [String: String]))?

    static func reset() { handler = nil }

    override class func canInit(with request: URLRequest) -> Bool { true }
    override class func canonicalRequest(for request: URLRequest) -> URLRequest { request }

    override func startLoading() {
        do {
            guard let handler = Self.handler else {
                throw URLError(.unknown)
            }
            let (status, data, headers) = try handler(request)
            let response = HTTPURLResponse(
                url: request.url!, statusCode: status, httpVersion: "HTTP/1.1",
                headerFields: headers)!
            client?.urlProtocol(self, didReceive: response, cacheStoragePolicy: .notAllowed)
            client?.urlProtocol(self, didLoad: data)
            client?.urlProtocolDidFinishLoading(self)
        } catch {
            client?.urlProtocol(self, didFailWithError: error)
        }
    }

    override func stopLoading() {}
}
