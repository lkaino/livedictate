namespace TeamsCaptionsSaver.Desktop.Models;

/// <summary>
/// A term speech recognition got wrong and what was meant: "vatsa toki" -> "watchdog". Corrected by the
/// user in a summary, remembered per project, and given to Claude so later summaries get it right.
/// </summary>
public sealed class TermFix
{
    public string Heard { get; set; } = "";
    public string Correct { get; set; } = "";
}
