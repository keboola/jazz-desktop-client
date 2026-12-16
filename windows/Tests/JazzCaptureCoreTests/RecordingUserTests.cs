using System.Text.Json.Nodes;
using JazzCaptureCore;
using JazzCaptureCore.Consent;

namespace JazzCaptureCoreTests;

public sealed class RecordingUserTests
{
    private const string WindowsUser = "jnovak";
    private const string Machine = "PC-0042";
    private const string Upn = "jana.novak@contoso.com";
    private const string DeviceId = "entra-0123456789abcdef0123";
    private const string AnonymousId = "a-mfrggzdfmztwq2lknnwg23tpoa";

    [Fact]
    public void EntraDeviceLabelsRecordsWithTheAccountName()
    {
        RecordingLabels labels = Resolve(entraConfigured: true, Upn, RecordingIdentityMode.Email);

        Assert.Equal((Upn, Machine), Labels(labels));
        Assert.False(labels.Anonymous);
    }

    [Fact]
    public void DeviceWithoutEntraLabelsRecordsWithTheWindowsName()
    {
        // A name left from an earlier Entra ID enrollment does not apply once the settings are gone.
        RecordingLabels labels = Resolve(entraConfigured: false, Upn, RecordingIdentityMode.Email);

        Assert.Equal((WindowsUser, Machine), Labels(labels));
    }

    [Fact]
    public void EntraDeviceBeforeTheFirstTokenUsesTheWindowsName()
    {
        Assert.Equal(WindowsUser, Resolve(entraConfigured: true, null, RecordingIdentityMode.Email).User);
        Assert.Equal(WindowsUser, Resolve(entraConfigured: true, "  ", RecordingIdentityMode.Email).User);
    }

    [Fact]
    public void AccountNameThatIsNotAnEmailIsIgnored()
    {
        Assert.Equal(WindowsUser, Resolve(entraConfigured: true, "jnovak2", RecordingIdentityMode.Email).User);
    }

    [Fact]
    public void AccountNameIsTrimmed()
    {
        Assert.Equal(Upn, Resolve(entraConfigured: true, " " + Upn + "\n", RecordingIdentityMode.Email).User);
    }

    [Fact]
    public void EmailModeDoesNotCreateTheAnonymousId()
    {
        RecordingUser.Resolve(WindowsUser, Machine, true, Upn, RecordingIdentityMode.Email, () => throw new InvalidOperationException());
    }

    [Theory]
    [InlineData(true, Upn)]
    [InlineData(false, null)]
    public void AnonymousModeLabelsRecordsWithTheAnonymousIdOnly(bool entraConfigured, string? accountName)
    {
        RecordingLabels labels = Resolve(entraConfigured, accountName, RecordingIdentityMode.Anonymous);

        Assert.Equal((AnonymousId, AnonymousId), Labels(labels));
        Assert.True(labels.Anonymous);
    }

    [Fact]
    public void AnAnonymousLogsBodyHasNoRealNameAndNoDeviceId()
    {
        RecordingLabels labels = Resolve(entraConfigured: true, Upn, RecordingIdentityMode.Anonymous);
        ActivityEvent click = RecordingUser.HideProfileFolder(
            Click(@"C:\Users\jnovak\AppData\Local\Programs\Microsoft VS Code\Code.exe"), @"C:\Users\jnovak");

        string body = Body(labels, click, deviceId: labels.Anonymous ? null : DeviceId).ToJsonString();

        Assert.DoesNotContain(WindowsUser, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Machine, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Upn, body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(DeviceId, body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"%USERPROFILE%\\AppData\\Local\\Programs", body, StringComparison.Ordinal);
    }

    [Fact]
    public void AnEmailLogsBodyStillCarriesTheDeviceId()
    {
        RecordingLabels labels = Resolve(entraConfigured: true, Upn, RecordingIdentityMode.Email);

        Assert.Contains(DeviceId, Body(labels, Click(@"C:\Windows\explorer.exe"), DeviceId).ToJsonString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(@"C:\Users\jnovak\AppData\Local\app.exe", @"%USERPROFILE%\AppData\Local\app.exe")]
    [InlineData(@"c:\users\JNOVAK\app.exe", @"%USERPROFILE%\app.exe")]
    [InlineData(@"C:\Users\jnovakova\app.exe", @"C:\Users\jnovakova\app.exe")]
    [InlineData(@"C:\Program Files\app.exe", @"C:\Program Files\app.exe")]
    [InlineData(@"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App", @"Microsoft.WindowsCalculator_8wekyb3d8bbwe!App")]
    public void TheProfileFolderIsHiddenInTheApplicationPathAndUrl(string path, string expected)
    {
        ActivityEvent hidden = RecordingUser.HideProfileFolder(Click(path), @"C:\Users\jnovak\");

        Assert.Equal(expected, hidden.Application!.Value);
        Assert.Equal(CaptureEngine.ApplicationUrlPrefix + expected, hidden.Url);
    }

    private static RecordingLabels Resolve(bool entraConfigured, string? accountName, RecordingIdentityMode mode) =>
        RecordingUser.Resolve(WindowsUser, Machine, entraConfigured, accountName, mode, () => AnonymousId);

    private static ActivityEvent Click(string applicationPath) => new()
    {
        SessionId = "sess-1",
        EventId = "evt-1",
        Sequence = 1,
        Timestamp = "2026-12-16T09:00:01.000Z",
        EventType = "click",
        Url = CaptureEngine.ApplicationUrlPrefix + applicationPath,
        Application = new ApplicationRef("windows.path", applicationPath, "App"),
    };

    private static JsonObject Body(RecordingLabels labels, ActivityEvent activityEvent, string? deviceId)
    {
        var context = new SessionContext(
            SessionId: "sess-1",
            TraceId: "0123456789abcdef0123456789abcdef",
            SpanId: "0123456789abcdef",
            StartedAt: "2026-12-16T09:00:00.000Z",
            Kind: null,
            User: labels.User,
            InstanceName: labels.Host,
            AreaId: "general",
            AreaName: null,
            CompanyId: "default",
            DeviceId: deviceId);
        return OtlpMapper.LogsRequest(new[] { activityEvent }, context);
    }

    /// <summary>
    /// The user and machine values of a <c>/v1/logs</c> body built with <paramref name="labels"/>:
    /// every <c>enduser.id</c> and <c>service.instance.id</c>, and every <c>host.name</c>, must agree.
    /// </summary>
    private static (string User, string Host) Labels(RecordingLabels labels)
    {
        JsonNode resourceLogs = Body(labels, Click(@"C:\Windows\explorer.exe"), null)["resourceLogs"]![0]!;
        JsonNode?[] attributes = resourceLogs["resource"]!["attributes"]!.AsArray()
            .Concat(resourceLogs["scopeLogs"]![0]!["logRecords"]![0]!["attributes"]!.AsArray())
            .ToArray();
        return (Single(attributes, "enduser.id", "service.instance.id"), Single(attributes, "host.name"));
    }

    private static string Single(JsonNode?[] attributes, params string[] keys)
    {
        string[] values = attributes
            .Where(a => keys.Contains((string?)a!["key"]))
            .Select(a => (string)a!["value"]!["stringValue"]!)
            .Distinct()
            .ToArray();
        return Assert.Single(values);
    }
}

public sealed class AnonymousRecordingIdTests
{
    [Fact]
    public void AnIdIsAPrefixAnd128RandomBitsInBase32()
    {
        string id = AnonymousRecordingId.Create();

        Assert.Matches("^a-[a-z2-7]{26}$", id);
        Assert.True(AnonymousRecordingId.IsValid(id));
    }

    [Fact]
    public void EveryIdIsNew()
    {
        // Random, not derived from anything on the machine: two calls in one process differ.
        string[] ids = Enumerable.Range(0, 1000).Select(_ => AnonymousRecordingId.Create()).ToArray();

        Assert.Equal(ids.Length, ids.Distinct().Count());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("a-")]
    [InlineData("a-mfrggzdfmztwq2lknnwg23tpo")]
    [InlineData("a-mfrggzdfmztwq2lknnwg23tpob")]
    [InlineData("A-MFRGGZDFMZTWQ2LKNNWG23TPOA")]
    [InlineData("a-mfrggzdfmztwq2lknnwg23tpoa\n")]
    [InlineData("jana.novak@contoso.com")]
    public void OnlyTheExactShapeIsValid(string? value)
    {
        Assert.False(AnonymousRecordingId.IsValid(value));
    }
}
