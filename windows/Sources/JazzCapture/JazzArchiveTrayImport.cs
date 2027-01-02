using System.IO;
using JazzCaptureCore.Archive;
using JazzCaptureCore.Localization;

namespace JazzCapture;

/// <summary>
/// Tray-facing orchestration for importing a portable <c>.jazz-archive</c> from disk.
/// File picking is injectable so host tests can run the flow without a modal dialog.
/// </summary>
internal static class JazzArchiveTrayImport
{
    /// <summary>Selects one <c>.jazz-archive</c> package on disk, or cancels.</summary>
    internal interface IArchivePackagePicker
    {
        string? PickPackagePath();
    }

    internal readonly record struct Outcome(bool Cancelled, bool Succeeded, string Message);

    /// <summary>
    /// Runs pick-then-import against <paramref name="archivesRoot"/>. Import is local-only and does
    /// not depend on delivery credentials or recording consent.
    /// </summary>
    internal static Outcome Run(
        string archivesRoot,
        IArchivePackagePicker picker,
        Func<JazzArchiveImportContext> buildContext)
    {
        string? sourcePath = picker.PickPackagePath();
        if (sourcePath is null)
        {
            return new Outcome(Cancelled: true, Succeeded: false, Message: string.Empty);
        }

        try
        {
            var importer = new JazzArchiveImporter(archivesRoot);
            JazzArchiveImportResult result = importer.Import(sourcePath, buildContext());
            string fileName = Path.GetFileName(sourcePath);
            string message = result.Disposition == JazzArchiveImportDisposition.Imported
                ? UiText.Format("Tray_ImportSuccessFormat", fileName)
                : UiText.Get("Tray_ImportAlreadyPresent");
            return new Outcome(Cancelled: false, Succeeded: true, Message: message);
        }
        catch (JazzArchiveImportException error)
        {
            return new Outcome(
                Cancelled: false,
                Succeeded: false,
                Message: UiText.Format("Tray_ImportBlockedFormat", error.Message));
        }
        catch (InvalidDataException error)
        {
            return new Outcome(
                Cancelled: false,
                Succeeded: false,
                Message: UiText.Format("Tray_ImportBlockedFormat", error.Message));
        }
    }
}