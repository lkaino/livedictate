using System.Text.RegularExpressions;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// Terms Claude couldn't make out from the captions, which it writes as heard in double brackets:
/// "[[sika toki]]". The user corrects them, and the corrections are remembered per project.
/// </summary>
public static partial class UnclearTerms
{
    /// <summary>The unclear terms in a summary, each once, in order.</summary>
    public static List<string> Find(params string?[] texts)
    {
        var found = new List<string>();
        foreach (var text in texts)
        {
            if (string.IsNullOrEmpty(text)) continue;
            foreach (Match m in MarkRx().Matches(text))
            {
                var heard = m.Groups[1].Value.Trim();
                if (heard.Length > 0 && !found.Contains(heard, StringComparer.OrdinalIgnoreCase)) found.Add(heard);
            }
        }
        return found;
    }

    /// <summary>Replaces the marked terms that have a correction with the correct form.</summary>
    public static string Apply(string? text, IEnumerable<TermFix> fixes)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fix in fixes)
        {
            var heard = fix.Heard.Trim();
            if (heard.Length > 0 && fix.Correct.Trim().Length > 0) map[heard] = fix.Correct.Trim();
        }
        if (map.Count == 0) return text;
        return MarkRx().Replace(text, m => map.TryGetValue(m.Groups[1].Value.Trim(), out var correct) ? correct : m.Value);
    }

    /// <summary>
    /// Replaces the terms wherever they appear: marked "[[term]]" or plain, as whole words, ignoring case.
    /// For a term the user selected and corrected in a summary.
    /// </summary>
    public static string ApplyEverywhere(string? text, IEnumerable<TermFix> fixes)
    {
        var result = Apply(text, fixes);
        foreach (var fix in fixes)
        {
            var heard = fix.Heard.Trim();
            var correct = fix.Correct.Trim();
            if (heard.Length == 0 || correct.Length == 0) continue;
            result = Regex.Replace(result, $@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(heard)}(?![\p{{L}}\p{{N}}])", correct.Replace("$", "$$"),
                RegexOptions.IgnoreCase);
        }
        return result;
    }

    /// <summary>For pasting elsewhere: "[[sika toki]]" becomes "sika toki (?)".</summary>
    public static string Plain(string text) => MarkRx().Replace(text, m => $"{m.Groups[1].Value.Trim()} (?)");

    /// <summary>
    /// The corrections Claude should know for a meeting: the project's, then the general ones (for
    /// meetings without a project, and terms used everywhere). The project's win on the same term.
    /// </summary>
    public static List<TermFix> Known(AppSettings settings, Project? project)
    {
        var known = new List<TermFix>();
        foreach (var fix in (project?.Terms ?? []).Concat(settings.Terms))
        {
            if (fix.Heard.Trim().Length == 0 || fix.Correct.Trim().Length == 0) continue;
            if (known.Any(k => string.Equals(k.Heard.Trim(), fix.Heard.Trim(), StringComparison.OrdinalIgnoreCase))) continue;
            known.Add(fix);
        }
        return known;
    }

    /// <summary>Where corrections for a meeting are kept: its project's list, or the general one.</summary>
    public static List<TermFix> ListFor(AppSettings settings, Project? project) => project?.Terms ?? settings.Terms;

    /// <summary>"project ESPS" / "meetings without a project", for telling the user where it went.</summary>
    public static string WhereFor(Project? project) => project != null ? $"the project {project.Name}" : "meetings without a project";

    /// <summary>Adds or updates corrections in <paramref name="list"/> (by the heard form, ignoring case).</summary>
    public static void Remember(List<TermFix> list, IEnumerable<TermFix> fixes)
    {
        foreach (var fix in fixes)
        {
            var heard = fix.Heard.Trim();
            var correct = fix.Correct.Trim();
            if (heard.Length == 0 || correct.Length == 0) continue;
            var existing = list.FirstOrDefault(f => string.Equals(f.Heard.Trim(), heard, StringComparison.OrdinalIgnoreCase));
            if (existing != null) existing.Correct = correct;
            else list.Add(new TermFix { Heard = heard, Correct = correct });
        }
    }

    [GeneratedRegex(@"\[\[([^\[\]\r\n]{1,80})\]\]")] private static partial Regex MarkRx();
}
