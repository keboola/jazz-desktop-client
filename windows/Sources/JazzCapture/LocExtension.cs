using System.Windows.Markup;
using JazzCaptureCore.Localization;

namespace JazzCapture;

/// <summary>
/// XAML access to <see cref="UiText"/>: <c>Text="{l:Loc Settings_Title}"</c> with
/// <c>xmlns:l="clr-namespace:JazzCapture"</c>. The text is read when the window is built, so a
/// window always shows the language the process started with.
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class LocExtension : MarkupExtension
{
    public LocExtension()
    {
    }

    public LocExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("key")]
    public string Key { get; set; } = string.Empty;

    public override object ProvideValue(IServiceProvider serviceProvider) => UiText.Get(Key);
}
