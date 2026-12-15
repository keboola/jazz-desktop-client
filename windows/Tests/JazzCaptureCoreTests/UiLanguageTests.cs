using System.Globalization;
using JazzCaptureCore.Localization;

namespace JazzCaptureCoreTests;

public sealed class UiLanguageTests
{
    [Theory]
    [InlineData("cs-CZ", "cs")]
    [InlineData("cs", "cs")]
    [InlineData("sk-SK", "sk")]
    [InlineData("en-US", "en")]
    [InlineData("en-GB", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("pl-PL", "en")]
    public void TheWindowsDisplayLanguageMapsToCzechSlovakOrEnglish(string culture, string expected)
    {
        Assert.Equal(expected, UiLanguage.FromCulture(new CultureInfo(culture)));
        Assert.Equal(
            new UiLanguageDecision(expected, UiLanguageSource.Windows),
            UiLanguage.Resolve(null, UiLanguage.Automatic, new CultureInfo(culture)));
    }

    [Fact]
    public void TheInvariantCultureMapsToEnglish()
    {
        Assert.Equal("en", UiLanguage.FromCulture(CultureInfo.InvariantCulture));
    }

    [Fact]
    public void TheUserChoiceWinsOverWindows()
    {
        Assert.Equal(
            new UiLanguageDecision("sk", UiLanguageSource.User),
            UiLanguage.Resolve(null, "sk", new CultureInfo("cs-CZ")));
    }

    [Fact]
    public void ThePolicyWinsOverTheUserChoiceAndWindows()
    {
        Assert.Equal(
            new UiLanguageDecision("en", UiLanguageSource.Policy),
            UiLanguage.Resolve("en", "sk", new CultureInfo("cs-CZ")));
    }

    [Theory]
    [InlineData("de")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("auto")]
    [InlineData("cs-CZ")]
    public void AnUnknownPolicyValueIsIgnored(string policy)
    {
        Assert.Equal(
            new UiLanguageDecision("sk", UiLanguageSource.User),
            UiLanguage.Resolve(policy, "sk", new CultureInfo("en-US")));
    }

    [Theory]
    [InlineData("de")]
    [InlineData(null)]
    [InlineData("auto")]
    public void AnAutomaticOrUnknownUserChoiceFollowsWindows(string? choice)
    {
        Assert.Equal(
            new UiLanguageDecision("cs", UiLanguageSource.Windows),
            UiLanguage.Resolve(null, choice, new CultureInfo("cs-CZ")));
    }

    [Theory]
    [InlineData("cs", "cs")]
    [InlineData(" SK ", "sk")]
    [InlineData("En", "en")]
    public void ALanguageCodeIsReadInAnyCase(string raw, string expected)
    {
        Assert.True(UiLanguage.TryParse(raw, out string language));
        Assert.Equal(expected, language);
    }

    [Fact]
    public void AutomaticIsAChoiceButNotALanguage()
    {
        Assert.False(UiLanguage.TryParse("auto", out _));
        Assert.True(UiLanguage.TryParseChoice("AUTO", out string choice));
        Assert.Equal("auto", choice);
    }

    [Fact]
    public void TheHeaderNameIsTheServerContract()
    {
        Assert.Equal("X-Jazz-Language", UiLanguage.HeaderName);
    }
}
