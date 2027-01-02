using JazzCapture;
using JazzCaptureCore;
using JazzCaptureCore.Archive;

namespace JazzCaptureHostTests;

public sealed class JazzArchiveTrayImportTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), "jazz-import-ui-" + Guid.NewGuid().ToString("N"));

    public JazzArchiveTrayImportTests() => Directory.CreateDirectory(_workspace);

    public void Dispose()
    {
        try
        {
            JazzArchiveImporter.RemoveTree(_workspace);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakePicker : JazzArchiveTrayImport.IArchivePackagePicker
    {
        internal string? NextPath { get; init; }

        public string? PickPackagePath() => NextPath;
    }

    [Fact]
    public void CancelledPickerDoesNotImport()
    {
        string archives = Path.Combine(_workspace, "archives");
        var outcome = JazzArchiveTrayImport.Run(
            archives,
            new FakePicker { NextPath = null },
            () => new JazzArchiveImportContext());

        Assert.True(outcome.Cancelled);
        Assert.False(outcome.Succeeded);
        Assert.False(Directory.Exists(archives));
    }

    [Fact]
    public void VerifiedPackageImportsIntoArchivesRoot()
    {
        string package = BuildMinimalPackage();
        string archives = Path.Combine(_workspace, "archives");
        string captureRoot = Path.Combine(_workspace, "captures");
        var identities = new CaptureImportIdentityStore(captureRoot);

        JazzArchiveTrayImport.Outcome outcome = JazzArchiveTrayImport.Run(
            archives,
            new FakePicker { NextPath = package },
            () =>
            {
                CaptureImportIdentityStore.CaptureInstallationIdentity installation = identities.LoadOrCreate();
                CaptureImportIdentityStore.CaptureSourceIdentity source = identities.NativeSource();
                return new JazzArchiveImportContext
                {
                    ImportedBy = new JazzArchiveExternalIdentity("user.email", "alice@example.test"),
                    ImportingOriginId = installation.OriginId,
                    ImportingSourceId = source.SourceId,
                    ImportingDevice = new JazzArchiveExternalIdentity("windows.device-name", "WORKSTATION"),
                };
            });

        Assert.False(outcome.Cancelled);
        Assert.True(outcome.Succeeded);
        Assert.Contains("01-minimal-desktop.jazz-archive", outcome.Message, StringComparison.Ordinal);
        Assert.True(Directory.EnumerateDirectories(archives, "*" + JazzArchiveImporter.FinalizedSuffix).Any());
    }

    [Fact]
    public void MissingPackageSurfacesClearBlockedMessage()
    {
        string archives = Path.Combine(_workspace, "archives");
        var outcome = JazzArchiveTrayImport.Run(
            archives,
            new FakePicker { NextPath = Path.Combine(_workspace, "absent.jazz-archive") },
            () => new JazzArchiveImportContext());

        Assert.False(outcome.Cancelled);
        Assert.False(outcome.Succeeded);
        Assert.StartsWith("Jazz Archive import blocked:", outcome.Message, StringComparison.Ordinal);
    }

    private string BuildMinimalPackage()
    {
        string repoRoot = LocateRepositoryRoot();
        string fixture = Path.Combine(repoRoot, "contract", "archive", "fixtures", "01-minimal-desktop");
        string output = Path.Combine(_workspace, "01-minimal-desktop.jazz-archive");
        JazzArchiveContainer.Export(fixture, output);
        return output;
    }

    private static string LocateRepositoryRoot()
    {
        DirectoryInfo? current = new(AppContext.BaseDirectory);
        for (int level = 0; level <= 8 && current is not null; level++)
        {
            string marker = Path.Combine(current.FullName, "contract", "conformance", "fixtures");
            if (Directory.Exists(marker))
            {
                return current.FullName;
            }

            current = current.Parent;
        }

        throw new DirectoryNotFoundException("repository root not found from test output directory.");
    }
}