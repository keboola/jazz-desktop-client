using System.Text;
using System.Text.Json.Nodes;
using JazzCaptureCore;
using JazzCaptureCore.Json;

namespace JazzCaptureCoreTests;

/// <summary>
/// The exclusion list is the one privacy control the user drives directly, so its persistence is
/// tested for the four things that decide whether it can be trusted: a fresh profile gets the seeds,
/// a removal survives a restart, what was saved is what comes back, and a damaged file degrades to
/// the seeds instead of taking the client down on startup.
/// </summary>
/// <remarks>
/// The microphone and screenshot preferences are held to the same standard, plus one of their own:
/// a file written before either key existed has to keep working, because an upgrade that silently
/// reset somebody's exclusion list would be a far worse failure than the missing preference it was
/// reacting to.
/// </remarks>
public sealed class HostSettingsStoreTests : IDisposable
{
    private static readonly string[] Seeds = { "1password", "bitwarden", "logonui.exe" };

    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "jazz-settings-" + Guid.NewGuid().ToString("n"));

    public HostSettingsStoreTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // A scanner still holding the directory must not fail the test run.
        }
    }

    private string Path_ => Path.Combine(_root, HostSettingsStore.FileName);

    [Fact]
    public void AFreshProfileStartsFromTheSeeds()
    {
        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Seeded, load.Origin);
        Assert.Null(load.Detail);
        Assert.Equal(new[] { "1password", "bitwarden", "logonui.exe" }, load.Settings.ExcludedApplications);
        Assert.Equal(HostSettingsStore.DefaultHighlightClicks, load.Settings.HighlightClicks);
        Assert.Equal(HostSettingsStore.DefaultScreenshotsEnabled, load.Settings.ScreenshotsEnabled);
        Assert.False(load.Settings.CaptureAtLaunchEnabled);
        Assert.False(load.Settings.CaptureAtLaunchPaused);
    }

    [Fact]
    public void LoadingAFreshProfileWritesNothing()
    {
        HostSettingsStore.Load(Path_, Seeds);

        // No file means no decision has been recorded yet, and that has to stay observable: it is
        // the only thing separating "never configured" from "configured to look like the defaults".
        Assert.False(File.Exists(Path_));
    }

    [Fact]
    public void ARemovedSeedStaysRemoved()
    {
        HostSettingsLoad first = HostSettingsStore.Load(Path_, Seeds);
        string[] withoutBitwarden = first.Settings.ExcludedApplications
            .Where(entry => entry != "bitwarden")
            .ToArray();

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                withoutBitwarden,
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));

        HostSettingsLoad reopened = HostSettingsStore.Load(Path_, Seeds);
        Assert.Equal(HostSettingsOrigin.Loaded, reopened.Origin);
        Assert.DoesNotContain("bitwarden", reopened.Settings.ExcludedApplications);
        Assert.Equal(new[] { "1password", "logonui.exe" }, reopened.Settings.ExcludedApplications);
    }

    [Fact]
    public void AnEmptiedListStaysEmpty()
    {
        // The strongest form of the same rule: a user who removes every seed is making a choice,
        // not resetting to the defaults.
        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Array.Empty<string>(),
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));

        HostSettingsLoad reopened = HostSettingsStore.Load(Path_, Seeds);
        Assert.Equal(HostSettingsOrigin.Loaded, reopened.Origin);
        Assert.Empty(reopened.Settings.ExcludedApplications);
    }

    [Fact]
    public void SavedSettingsRoundTrip()
    {
        var saved = new HostSettings(
            new[] { "c:/program files/contoso/vault.exe", "Contoso.Bank_8wekyb3d8bbwe!App" },
            HighlightClicks: true,
            NarrationEnabled: true,
            ScreenshotsEnabled: false);

        HostSettingsStore.Save(Path_, saved);
        HostSettingsLoad reopened = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Loaded, reopened.Origin);
        Assert.Equal(saved.ExcludedApplications, reopened.Settings.ExcludedApplications);
        Assert.True(reopened.Settings.HighlightClicks);
        Assert.True(reopened.Settings.NarrationEnabled);
        Assert.False(reopened.Settings.ScreenshotsEnabled);
        Assert.False(reopened.Settings.CaptureAtLaunchEnabled);
        Assert.False(reopened.Settings.CaptureAtLaunchPaused);
    }

    [Fact]
    public void NarrationStaysOffUntilTheUserTurnsItOnAndThenStaysOn()
    {
        // The whole point of persisting it: a decision about the microphone is made once, not once
        // per launch. Both directions have to survive, so turning it back off is tested too.
        Assert.False(HostSettingsStore.Load(Path_, Seeds).Settings.NarrationEnabled);

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Seeds,
                HighlightClicks: false,
                NarrationEnabled: true,
                ScreenshotsEnabled: true));
        Assert.True(HostSettingsStore.Load(Path_, Seeds).Settings.NarrationEnabled);

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Seeds,
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: true));
        Assert.False(HostSettingsStore.Load(Path_, Seeds).Settings.NarrationEnabled);
    }

    [Fact]
    public void ScreenshotsStayOnUntilTheUserTurnsThemOffAndThenStayOff()
    {
        Assert.True(HostSettingsStore.Load(Path_, Seeds).Settings.ScreenshotsEnabled);

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Seeds,
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));
        Assert.False(HostSettingsStore.Load(Path_, Seeds).Settings.ScreenshotsEnabled);

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Seeds,
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: true));
        Assert.True(HostSettingsStore.Load(Path_, Seeds).Settings.ScreenshotsEnabled);
    }

    [Fact]
    public void ASettingsFileWrittenBeforeOptionalPreferencesExistedStillLoads()
    {
        // Exactly what an installation upgraded from a build without the microphone has on disk:
        // schema version 1, no narrationEnabled key. Rejecting it would throw away the user's
        // exclusion list -- the thing this store exists to protect -- to learn something the
        // default already says.
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[\"vault.exe\"],\"highlightClicks\":true,\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Loaded, load.Origin);
        Assert.Null(load.Detail);
        Assert.Equal(new[] { "vault.exe" }, load.Settings.ExcludedApplications);
        Assert.True(load.Settings.HighlightClicks);
        Assert.Equal(HostSettingsStore.DefaultNarrationEnabled, load.Settings.NarrationEnabled);
        Assert.False(load.Settings.NarrationEnabled);
        Assert.Equal(HostSettingsStore.DefaultScreenshotsEnabled, load.Settings.ScreenshotsEnabled);
        Assert.True(load.Settings.ScreenshotsEnabled);
    }

    [Fact]
    public void ANarrationKeyThatIsNotABooleanIsStillAParseFailure()
    {
        // Absent is a fact about which version wrote the file; a string where a boolean belongs is a
        // file this build does not understand, and reading it as "off" would be inventing consent
        // state out of a mistyped preference.
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,"
            + "\"narrationEnabled\":\"yes\",\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.Contains("narrationEnabled", load.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public void AScreenshotsKeyThatIsNotABooleanIsStillAParseFailure()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,"
            + "\"screenshotsEnabled\":\"no\",\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.Contains("screenshotsEnabled", load.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public void SavingNormalizesAndCanonicalizes()
    {
        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                new[] { "  Zulu  ", "alpha", "ALPHA", "   ", "mike" },
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));

        string text = File.ReadAllText(Path_, Encoding.UTF8);

        // Byte-for-byte canonical: sorted keys, no whitespace, and the entries in the one order the
        // normalizer produces, so two profiles holding the same preferences hold the same file.
        Assert.Equal(
            "{\"captureAtLaunchEnabled\":false,\"captureAtLaunchPaused\":false,"
            + "\"excludedApplications\":[\"alpha\",\"mike\",\"Zulu\"],"
            + "\"highlightClicks\":false,\"language\":\"auto\",\"narrationEnabled\":false,\"schemaVersion\":1,"
            + "\"screenshotsEnabled\":false,\"suppressVoicePrompt\":false,\"voiceConsentEpoch\":0}",
            text);
        Assert.Equal(text, JsonCanonicalizer.Canonicalize(JsonStrictParser.Parse(text)));
    }

    [Fact]
    public void NoAbsentFieldIsEverWrittenAsNull()
    {
        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Array.Empty<string>(),
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));

        var root = Assert.IsType<JsonObject>(JsonStrictParser.Parse(File.ReadAllText(Path_, Encoding.UTF8)));
        Assert.All(root, pair => Assert.NotNull(pair.Value));
    }

    [Fact]
    public void CaptureAtLaunchAndPauseRoundTrip()
    {
        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                Seeds,
                HighlightClicks: false,
                NarrationEnabled: false,
                ScreenshotsEnabled: true,
                CaptureAtLaunchEnabled: true,
                CaptureAtLaunchPaused: true));

        HostSettings reopened = HostSettingsStore.Load(Path_, Seeds).Settings;
        Assert.True(reopened.CaptureAtLaunchEnabled);
        Assert.True(reopened.CaptureAtLaunchPaused);
    }

    [Fact]
    public void ASettingsFileWrittenBeforeCaptureAtLaunchExistedStaysDisabled()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,"
            + "\"narrationEnabled\":false,\"schemaVersion\":1,\"screenshotsEnabled\":true}",
            Encoding.UTF8);

        HostSettings settings = HostSettingsStore.Load(Path_, Seeds).Settings;
        Assert.False(settings.CaptureAtLaunchEnabled);
        Assert.False(settings.CaptureAtLaunchPaused);
    }

    [Fact]
    public void ANonBooleanCaptureAtLaunchValueIsRejected()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,"
            + "\"captureAtLaunchEnabled\":\"yes\",\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);
        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.Contains("captureAtLaunchEnabled", load.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public void AFailedSaveDoesNotPretendTheScreenshotChoiceWasPersisted()
    {
        // A directory at the document path makes the final atomic rename fail on every supported
        // platform. The store must surface that failure; after a restart the caller sees the seeded
        // value instead of being told the unsaved choice survived.
        Directory.CreateDirectory(Path_);

        Exception failure = Assert.ThrowsAny<Exception>(
            () => HostSettingsStore.Save(
                Path_,
                new HostSettings(
                    Seeds,
                    HighlightClicks: false,
                    NarrationEnabled: false,
                    ScreenshotsEnabled: false)));
        Assert.True(failure is IOException or UnauthorizedAccessException);

        HostSettingsLoad reopened = HostSettingsStore.Load(Path_, Seeds);
        Assert.Equal(HostSettingsOrigin.Seeded, reopened.Origin);
        Assert.True(reopened.Settings.ScreenshotsEnabled);
    }

    [Theory]
    [InlineData("{ this is not json")]
    [InlineData("[]")]
    [InlineData("\"a string\"")]
    [InlineData("{\"schemaVersion\":1}")]
    [InlineData("{\"schemaVersion\":99,\"excludedApplications\":[],\"highlightClicks\":false}")]
    [InlineData("{\"schemaVersion\":1,\"excludedApplications\":[7],\"highlightClicks\":false}")]
    [InlineData("{\"schemaVersion\":1,\"excludedApplications\":[],\"highlightClicks\":\"yes\"}")]
    [InlineData("{\"schemaVersion\":1,\"excludedApplications\":{},\"highlightClicks\":false}")]
    public void ACorruptFileFallsBackToTheSeedsInsteadOfThrowing(string contents)
    {
        File.WriteAllText(Path_, contents, Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.False(string.IsNullOrWhiteSpace(load.Detail));
        Assert.Equal(new[] { "1password", "bitwarden", "logonui.exe" }, load.Settings.ExcludedApplications);
        Assert.True(load.Settings.ScreenshotsEnabled);

        // Falling back must not destroy what the user had: the next save supersedes the file, but a
        // parser disagreement on its own is no reason to throw their list away.
        Assert.Equal(contents, File.ReadAllText(Path_, Encoding.UTF8));
    }

    /// <summary>
    /// #76 acceptance box 3: a <c>captureAtLaunchEnabled: true</c> preset placed in
    /// <c>settings.json</c> before first launch must be honoured on that launch, and "loading never
    /// writes" (<see cref="HostSettingsStore"/>'s own type remarks) must hold for the preset case,
    /// not only the no-file case <see cref="LoadingAFreshProfileWritesNothing"/> already pins. The
    /// literal below is copied from the canonical preset document in windows/README.md and is
    /// asserted to actually equal what <see cref="HostSettingsStore.Serialize"/> produces, so this
    /// literal cannot itself silently drift from what the client writes -- but nothing here reads
    /// the README file itself, so keeping the two copies in sync when either changes is still a
    /// manual step, not one this test enforces.
    /// </summary>
    [Fact]
    public void APresetDocumentIsHonouredOnFirstLaunchAndNeverRewritten()
    {
        // Array order matches ApplicationDenylist.Normalize's OrdinalIgnoreCase sort -- the same
        // order Serialize always writes -- not the declaration order of Settings.SeedExcludedApplications.
        const string canonicalPreset =
            "{\"captureAtLaunchEnabled\":true,\"captureAtLaunchPaused\":false,"
            + "\"excludedApplications\":[\"1password\",\"bitwarden\",\"consent.exe\","
            + "\"credentialuibroker\",\"dashlane\",\"keepass\",\"lastpass\",\"logonui.exe\"],"
            + "\"highlightClicks\":false,\"language\":\"auto\",\"narrationEnabled\":false,\"schemaVersion\":1,"
            + "\"screenshotsEnabled\":true,\"suppressVoicePrompt\":false,\"voiceConsentEpoch\":0}";
        File.WriteAllText(Path_, canonicalPreset, Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Loaded, load.Origin);
        Assert.True(load.Settings.CaptureAtLaunchEnabled);
        Assert.False(load.Settings.CaptureAtLaunchPaused);

        // Loading never writes: the preset document on disk must be exactly what was written
        // before the load, byte for byte.
        Assert.Equal(canonicalPreset, File.ReadAllText(Path_, Encoding.UTF8));

        // The literal above is asserted to actually BE canonical -- what Serialize would produce
        // from the loaded settings -- not merely round-trippable, so the README's "exact key
        // order this client writes" claim is enforced rather than aspirational.
        Assert.Equal(canonicalPreset, HostSettingsStore.Serialize(load.Settings));
    }

    /// <summary>
    /// The plan's documented "sharp edge" (#76 §2.3): <c>Parse</c> requires
    /// <c>schemaVersion</c>, <c>excludedApplications</c> and <c>highlightClicks</c>, so the
    /// obvious minimal one-key preset an administrator might write is rejected wholesale, and
    /// capture stays off rather than silently starting with the wrong shape. This is the failure
    /// mode the documentation has to state explicitly.
    /// </summary>
    [Fact]
    public void ADocumentCarryingOnlyTheCaptureAtLaunchKeyIsRejectedAndCaptureStaysOff()
    {
        File.WriteAllText(Path_, "{\"captureAtLaunchEnabled\":true}", Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.False(string.IsNullOrWhiteSpace(load.Detail));
        Assert.False(load.Settings.CaptureAtLaunchEnabled);
        Assert.Equal("{\"captureAtLaunchEnabled\":true}", File.ReadAllText(Path_, Encoding.UTF8));
    }

    [Fact]
    public void SavingReplacesAnUnreadableFile()
    {
        File.WriteAllText(Path_, "{ broken", Encoding.UTF8);

        HostSettingsStore.Save(
            Path_,
            new HostSettings(
                new[] { "vault.exe" },
                HighlightClicks: true,
                NarrationEnabled: false,
                ScreenshotsEnabled: false));

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);
        Assert.Equal(HostSettingsOrigin.Loaded, load.Origin);
        Assert.Equal(new[] { "vault.exe" }, load.Settings.ExcludedApplications);
        Assert.False(load.Settings.ScreenshotsEnabled);
    }

    [Fact]
    public void TheLanguageChoiceIsSavedAndReadBack()
    {
        HostSettingsStore.Save(
            Path_,
            new HostSettings(Seeds, HighlightClicks: false, NarrationEnabled: false, ScreenshotsEnabled: true, Language: "sk"));

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Loaded, load.Origin);
        Assert.Equal("sk", load.Settings.Language);
        Assert.Contains("\"language\":\"sk\"", File.ReadAllText(Path_, Encoding.UTF8), StringComparison.Ordinal);
    }

    [Fact]
    public void AFileWithoutALanguageFollowsWindows()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,\"schemaVersion\":1}",
            Encoding.UTF8);

        Assert.Equal("auto", HostSettingsStore.Load(Path_, Seeds).Settings.Language);
    }

    [Fact]
    public void AnUnknownLanguageFallsBackToAutomaticAndKeepsTheRestOfTheFile()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[\"vault.exe\"],\"highlightClicks\":true,\"language\":\"de\",\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Loaded, load.Origin);
        Assert.Equal("auto", load.Settings.Language);
        Assert.True(load.Settings.HighlightClicks);
    }

    [Fact]
    public void ANonStringLanguageIsRejected()
    {
        File.WriteAllText(
            Path_,
            "{\"excludedApplications\":[],\"highlightClicks\":false,\"language\":1,\"schemaVersion\":1}",
            Encoding.UTF8);

        HostSettingsLoad load = HostSettingsStore.Load(Path_, Seeds);

        Assert.Equal(HostSettingsOrigin.Unreadable, load.Origin);
        Assert.Contains("language", load.Detail!, StringComparison.Ordinal);
    }
}
