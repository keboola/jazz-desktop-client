using JazzCaptureCore.Localization;
using Microsoft.Win32;

namespace JazzCapture;

/// <summary>Production file picker filtered to <c>.jazz-archive</c> packages.</summary>
internal sealed class Win32JazzArchivePackagePicker : JazzArchiveTrayImport.IArchivePackagePicker
{
    public string? PickPackagePath()
    {
        var dialog = new OpenFileDialog
        {
            Title = UiText.Get("Tray_ImportDialogTitle"),
            Filter = UiText.Get("Tray_ImportDialogFilter"),
            Multiselect = false,
            CheckFileExists = true,
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}