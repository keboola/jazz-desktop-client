using JazzCaptureCore.Localization;

namespace JazzCapture;

/// <summary>Production file picker filtered to <c>.jazz-archive</c> packages.</summary>
internal sealed class Win32JazzArchivePackagePicker : JazzArchiveTrayImport.IArchivePackagePicker
{
    public string? PickPackagePath()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = UiText.Get("Tray_ImportDialogTitle"),
            Filter = UiText.Get("Tray_ImportDialogFilter"),
            Multiselect = false,
            CheckFileExists = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}