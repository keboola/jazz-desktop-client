using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using JazzCaptureCore.Localization;
using JazzCaptureCoreTests.Support;

namespace JazzCaptureCoreTests;

/// <summary>
/// The UI texts are looked up by key at run time, so nothing at compile time checks that a key
/// exists or that a translation keeps its placeholders. These tests do that for every key the
/// Windows sources use, in all three languages.
/// </summary>
public sealed class UiTextResourceTests
{
    private static readonly string SourcesRoot = Path.Combine(ContractPaths.Root(), "windows", "Sources");

    private static readonly string LocalizationDirectory = Path.Combine(SourcesRoot, "JazzCaptureCore", "Localization");

    private static readonly Regex Placeholder = new(@"\{(\d+)(?::[^}]*)?\}", RegexOptions.CultureInvariant);

    private static IReadOnlyDictionary<string, string> Read(string fileName) =>
        XDocument.Load(Path.Combine(LocalizationDirectory, fileName))
            .Root!
            .Elements("data")
            .ToDictionary(data => (string)data.Attribute("name")!, data => (string)data.Element("value")!, StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> English = Read("Strings.resx");

    public static TheoryData<string> Translations => new() { "Strings.cs.resx", "Strings.sk.resx" };

    [Theory]
    [MemberData(nameof(Translations))]
    public void EveryTranslationHasExactlyTheEnglishKeys(string fileName)
    {
        IReadOnlyDictionary<string, string> translated = Read(fileName);

        Assert.Empty(English.Keys.Except(translated.Keys).OrderBy(key => key, StringComparer.Ordinal));
        Assert.Empty(translated.Keys.Except(English.Keys).OrderBy(key => key, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Translations))]
    public void EveryTranslationKeepsThePlaceholdersAndIsNotEmpty(string fileName)
    {
        IReadOnlyDictionary<string, string> translated = Read(fileName);
        foreach ((string key, string english) in English)
        {
            string text = translated[key];
            Assert.False(string.IsNullOrWhiteSpace(text), key);
            Assert.True(
                Placeholders(english).SequenceEqual(Placeholders(text)),
                $"{key}: placeholders differ between English and {fileName}");
        }
    }

    [Fact]
    public void EveryKeyTheSourcesUseExistsAndEveryKeyIsUsed()
    {
        string[] prefixes = English.Keys.Select(key => key[..key.IndexOf('_', StringComparison.Ordinal)]).Distinct().ToArray();
        var codeKey = new Regex("\"((?:" + string.Join("|", prefixes) + ")_[A-Za-z0-9]+)\"", RegexOptions.CultureInvariant);
        var xamlKey = new Regex(@"\{l:Loc ([A-Za-z0-9_]+)\}", RegexOptions.CultureInvariant);

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (string file in Directory.EnumerateFiles(SourcesRoot, "*.*", SearchOption.AllDirectories))
        {
            if (file.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                || file.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                continue;
            }

            Regex? pattern = Path.GetExtension(file) switch
            {
                ".cs" => codeKey,
                ".xaml" => xamlKey,
                _ => null,
            };
            if (pattern is null) continue;

            foreach (Match match in pattern.Matches(File.ReadAllText(file)))
            {
                used.Add(match.Groups[1].Value);
            }
        }

        Assert.Empty(used.Except(English.Keys).OrderBy(key => key, StringComparer.Ordinal));
        Assert.Empty(English.Keys.Except(used).OrderBy(key => key, StringComparer.Ordinal));
    }

    [Fact]
    public void EveryTextFormatsInEveryLanguage()
    {
        foreach (string language in new[] { "en", "cs", "sk" })
        {
            var culture = new CultureInfo(language);
            foreach (string key in English.Keys)
            {
                string text = UiText.Get(key, culture);
                object[] args = Placeholders(English[key]).Select(_ => (object)TimeSpan.FromSeconds(3725)).ToArray();
                _ = string.Format(culture, text, args);
            }
        }
    }

    [Fact]
    public void TheSatelliteAssembliesLoadForCzechAndSlovak()
    {
        Assert.Equal("Cancel", UiText.Get("Common_Cancel", CultureInfo.InvariantCulture));
        Assert.Equal("Cancel", UiText.Get("Common_Cancel", new CultureInfo("en")));
        Assert.Equal("Zrušit", UiText.Get("Common_Cancel", new CultureInfo("cs")));
        Assert.Equal("Zrušiť", UiText.Get("Common_Cancel", new CultureInfo("sk")));
    }

    [Fact]
    public void WithoutAChosenLanguageTheTextsAreEnglish()
    {
        // Nothing in the tests sets UiText.Culture, so this also pins the English default the
        // other tests that compare English texts rely on.
        Assert.Null(UiText.Culture);
        Assert.Equal("Cancel", UiText.Get("Common_Cancel"));
        Assert.Equal("Archive x", UiText.Format("Review_ArchiveFormat", "x"));
    }

    [Fact]
    public void TheRecordingCounterFormatsTheElapsedTime()
    {
        string english = string.Format(CultureInfo.InvariantCulture, UiText.Get("Tray_RecordingFormat", CultureInfo.InvariantCulture), TimeSpan.FromSeconds(3725), 7);
        string czech = string.Format(new CultureInfo("cs"), UiText.Get("Tray_RecordingFormat", new CultureInfo("cs")), TimeSpan.FromSeconds(3725), 7);

        Assert.Equal("REC 01:02:05 - 7 events", english);
        Assert.Equal("ZÁZNAM 01:02:05 - událostí: 7", czech);
    }

    private static IEnumerable<string> Placeholders(string text) =>
        Placeholder.Matches(text).Select(match => match.Value).Distinct().OrderBy(value => value, StringComparer.Ordinal);
}
