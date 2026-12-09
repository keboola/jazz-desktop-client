using System.Globalization;
using System.Windows;

namespace JazzCapture;

/// <summary>
/// Asks the user, when they end a label, what the finished state looks like.
/// </summary>
/// <remarks>
/// The label stays open while this window is shown, so the microphone (when it records for this
/// label) also takes a spoken answer. The answer is optional: Skip ends the label without one.
/// </remarks>
public partial class LabelEndStateWindow : System.Windows.Window
{
    private const string QuestionFormat = "What does the finished state of \"{0}\" look like?";

    private const string Hint =
        "Describe the result: how do you know this task is done? You can leave this empty and skip.";

    private const string VoiceHint =
        "Describe the result: how do you know this task is done? Type it, or say it aloud while this "
        + "window is open. You can also skip.";

    private LabelEndStateWindow(string labelText, bool voiceRecording)
    {
        InitializeComponent();
        QuestionText.Text = string.Format(CultureInfo.InvariantCulture, QuestionFormat, labelText);
        HintText.Text = voiceRecording ? VoiceHint : Hint;
    }

    /// <summary>The typed end state, trimmed; null when it is blank.</summary>
    private string? EndState => EndStateBox.Text.Trim() is { Length: > 0 } text ? text : null;

    /// <summary>
    /// Shows the question and returns the end state, or null when the user skipped it, closed the
    /// window, or typed nothing.
    /// </summary>
    /// <param name="labelText">The name of the label being ended.</param>
    /// <param name="voiceRecording">Whether the microphone records this label.</param>
    public static string? Ask(string labelText, bool voiceRecording)
    {
        var window = new LabelEndStateWindow(labelText, voiceRecording);
        return window.ShowDialog() == true ? window.EndState : null;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Activate();
        EndStateBox.Focus();
    }

    private void OnEnd(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnSkip(object sender, RoutedEventArgs e) => DialogResult = false;
}
