using JazzCapture;

namespace JazzCaptureHostTests;

/// <summary>
/// <see cref="SettingsWindow.ResolveSavedLanguage"/>: while a policy sets the language the disabled
/// list only mirrors the policy, so saving must keep the user's own choice.
/// </summary>
public sealed class SettingsWindowLanguageTests
{
    [Theory]
    [InlineData("cs", "auto", "cs")]
    [InlineData("auto", "sk", "auto")]
    [InlineData("en", "cs", "en")]
    public void AnEditableChoiceIsSaved(string selected, string prior, string expected)
    {
        Assert.Equal(expected, SettingsWindow.ResolveSavedLanguage(selected, enforced: false, prior));
    }

    [Fact]
    public void AnEnforcedChoiceNeverOverwritesTheUserSetting()
    {
        Assert.Equal("auto", SettingsWindow.ResolveSavedLanguage("sk", enforced: true, "auto"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("de")]
    public void NoUsableSelectionKeepsTheUserSetting(string? selected)
    {
        Assert.Equal("cs", SettingsWindow.ResolveSavedLanguage(selected, enforced: false, "cs"));
    }
}
