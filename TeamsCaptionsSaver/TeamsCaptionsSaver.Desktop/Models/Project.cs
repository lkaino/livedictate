namespace TeamsCaptionsSaver.Desktop.Models;

/// <summary>
/// A project meetings belong to: recognized from words in the meeting title, with documentation Claude
/// may check facts in and notes (names, terms) that help it understand the captions.
/// </summary>
public sealed class Project
{
    public string Name { get; set; } = "";

    /// <summary>Words that mark a meeting as this project's when its title contains one ("ESPS").</summary>
    public List<string> Keywords { get; set; } = [];

    /// <summary>Folder of documentation Claude may read (empty = none).</summary>
    public string DocsFolder { get; set; } = "";

    /// <summary>Background for Claude: people and their roles, product names, terms, abbreviations.</summary>
    public string Notes { get; set; } = "";

    /// <summary>Terms speech recognition gets wrong in this project's meetings, corrected by the user.</summary>
    public List<TermFix> Terms { get; set; } = [];

    /// <summary>Picks the project whose keyword appears in the title; the longest matching keyword wins.</summary>
    public static Project? Detect(string title, IEnumerable<Project> projects)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        return projects
            .SelectMany(p => p.Keywords.Append(p.Name).Select(k => (Project: p, Keyword: k.Trim())))
            .Where(m => m.Keyword.Length > 0 && ContainsWord(title, m.Keyword))
            .OrderByDescending(m => m.Keyword.Length)
            .Select(m => m.Project)
            .FirstOrDefault();
    }

    /// <summary>
    /// True when <paramref name="keyword"/> appears in <paramref name="text"/> as a whole word, ignoring
    /// case ("ESPS daily" and "Meet ESPS_team" match "ESPS"; "ESPSX" doesn't). Also matches inside Finnish
    /// inflections that follow a separator ("ESPS:n", "ESPS-projekti").
    /// </summary>
    internal static bool ContainsWord(string text, string keyword)
    {
        int at = 0;
        while ((at = text.IndexOf(keyword, at, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            bool startOk = at == 0 || !char.IsLetterOrDigit(text[at - 1]);
            int end = at + keyword.Length;
            bool endOk = end == text.Length || !char.IsLetterOrDigit(text[end]);
            if (startOk && endOk) return true;
            at++;
        }
        return false;
    }
}
