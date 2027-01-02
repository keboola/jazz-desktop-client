// swift-tools-version: 6.0
import PackageDescription

// Jazz macOS capture agent. The core (pure Foundation) is testable in CI without any
// TCC permissions; the executable adds the system-capture layers (ScreenCaptureKit,
// Accessibility, CGEventTap, AVFoundation) and the menu-bar UI.
let package = Package(
    name: "JazzCapture",
    platforms: [.macOS(.v14)],
    dependencies: [
        // Entra ID sign-in through the Microsoft Enterprise SSO plug-in (Company Portal).
        .package(
            url: "https://github.com/AzureAD/microsoft-authentication-library-for-objc",
            exact: "2.19.2"),
    ],
    targets: [
        .target(
            name: "JazzCaptureCore",
            resources: [
                // Copied verbatim so ``UiText`` can parse the catalog at runtime (and tests can lint it).
                .copy("Localization/UiStrings.xcstrings"),
            ]),
        .target(
            name: "JazzEnrollmentSecurity",
            dependencies: ["JazzCaptureCore"]
        ),
        .executableTarget(
            name: "JazzCapture",
            dependencies: [
                "JazzCaptureCore",
                "JazzEnrollmentSecurity",
                .product(name: "MSAL", package: "microsoft-authentication-library-for-objc"),
            ]
        ),
        .testTarget(
            name: "JazzCaptureCoreTests",
            dependencies: ["JazzCaptureCore"],
            resources: [.copy("Fixtures")]
        ),
        .testTarget(
            name: "JazzCaptureTests",
            dependencies: ["JazzCapture", "JazzCaptureCore"]
        ),
        .testTarget(
            name: "JazzEnrollmentSecurityTests",
            dependencies: ["JazzCaptureCore", "JazzEnrollmentSecurity"],
            resources: [.copy("Fixtures")]
        ),
    ],
    // Language mode 5: this is system-level code with C callbacks (CGEventTap) and shared
    // capture state; Swift 6 strict-concurrency would add churn without real safety wins here.
    swiftLanguageModes: [.v5]
)
