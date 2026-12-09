using System.Text;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// Turns the meeting's captions into the text sent to Claude, a batch at a time: only what hasn't been
/// sent yet, so the conversation (and its prompt cache) only ever grows at the end.
/// </summary>
public sealed class SummaryFeed
{
    /// <summary>Teams keeps rewriting a caption while the person talks; wait this long after its last change.</summary>
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(4);

    private readonly Dictionary<string, string> _sent = [];

    /// <summary>Forget what was sent: the next batch holds everything (a new Claude session).</summary>
    public void Reset() => _sent.Clear();

    public bool HasSentAnything => _sent.Count > 0;

    /// <summary>
    /// The captions not sent yet, as "[HH:mm:ss] Speaker: text" lines, consecutive captions of one
    /// speaker joined. A caption that grew after it was sent contributes what was added. Empty if nothing new.
    /// </summary>
    /// <param name="includeUnsettled">Also send captions Teams may still be rewriting (an update you asked for, the end).</param>
    public string TakeNew(IEnumerable<CaptionEntry> entries, DateTime now, bool includeUnsettled = false)
    {
        var sb = new StringBuilder();
        string? lineSpeaker = null;
        foreach (var e in entries)
        {
            var text = e.Text.Trim();
            if (text.Length == 0) continue;
            if (!includeUnsettled && now - e.LastUpdated < SettleTime) continue;

            string part;
            if (!_sent.TryGetValue(e.Key, out var sent)) part = text;
            else if (text.Length > sent.Length && text.StartsWith(sent, StringComparison.Ordinal)) part = text[sent.Length..].Trim();
            else part = ""; // unchanged, or rewritten in place: not worth sending again
            _sent[e.Key] = text;
            if (part.Length == 0) continue;

            if (lineSpeaker == e.Speaker)
            {
                sb.Append(' ').Append(part);
            }
            else
            {
                if (sb.Length > 0) sb.Append('\n');
                sb.Append('[').Append(e.FirstSeen.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)).Append("] ")
                  .Append(e.Speaker.Length > 0 ? e.Speaker : "Unknown").Append(": ").Append(part);
                lineSpeaker = e.Speaker;
            }
        }
        return sb.ToString();
    }
}

/// <summary>What Claude is asked for. The template keeps summaries short and alike from meeting to meeting.</summary>
public static class SummaryPrompt
{
    public static string System(string language, Project? project)
    {
        var lang = language.Trim().Length > 0 ? $"Write in {language.Trim()}." : "Write in the language the captions are in (Finnish captions: a Finnish summary), even though these instructions and any project notes are in English.";
        var sb = new StringBuilder($$"""
            You keep a live summary of a Teams meeting for one participant, who glances at it during the
            meeting to remember what has been discussed. Captions arrive in batches as lines
            "[HH:MM:SS] Speaker: text". They are automatic speech recognition: fix obvious recognition errors
            silently, ignore filler and small talk.

            Each message asks for RECENT, or for RECENT and OVERALL. Reply with exactly those sections, each
            starting with its marker line, and nothing else.

            ===RECENT===
            At most 3 bullets on the last minutes asked for, newest topic first: what is being discussed and who
            said what. Each bullet one short sentence, under 20 words, starting with the speaker's name in bold.

            ===OVERALL===
            The whole meeting so far, rewritten each time (merge, don't append), in exactly this markdown
            shape. Keep the four headings in this order even when a section is empty (then write "- none yet"):

            ### Topics
            - **Topic name**: one-line gist
            ### Decisions
            - Decision, as agreed
            ### Actions
            - [ ] **Owner**: task (due date if said)
            ### Open questions
            - Question still open

            Rules: at most 6 topics, 5 decisions, 6 actions and 4 questions; bullets under 15 words; no
            other headings, no tables, no intro or closing text. Bold only names and topic titles. Use
            people's names as they appear in the captions. {{lang}}
            If there is nothing meaningful yet, write "- nothing yet" under a section.
            """);

        if (project != null)
        {
            sb.Append($"\n\nThe meeting belongs to the project \"{project.Name}\".");
            if (project.Notes.Trim().Length > 0)
                sb.Append($" Background on the project (people, terms, names to spell right):\n{project.Notes.Trim()}");
            if (HasDocs(project))
                sb.Append($$"""


                    The project's documentation is in "{{project.DocsFolder}}", and you can read it with the
                    Read, Grep and Glob tools. Use them sparingly: only when a message says lookups are allowed,
                    and only to check a fact that matters for the summary (a name, number or term the captions
                    leave unclear). At most 2 tool calls per message. Never quote documentation at length.
                    """);
        }
        return sb.ToString();
    }

    /// <summary>"Finnish (Finland)" -> "Finnish": the language without Teams' region.</summary>
    public static string LanguageName(string? teamsLanguage)
    {
        var name = teamsLanguage ?? "";
        int paren = name.IndexOf('(');
        return (paren > 0 ? name[..paren] : name).Trim();
    }

    public static bool HasDocs(Project? project) =>
        project != null && project.DocsFolder.Trim().Length > 0 && global::System.IO.Directory.Exists(project.DocsFolder.Trim());

    public static string Turn(string captions, DateTime now, int recentMinutes, bool overall, bool lookupsAllowed = false)
    {
        var sb = new StringBuilder();
        sb.Append(captions.Length > 0 ? "New captions:\n" + captions : "No new captions.");
        sb.Append($"\n\nTime now {now.ToString("HH:mm:ss", global::System.Globalization.CultureInfo.InvariantCulture)}. ");
        sb.Append(overall
            ? $"Write RECENT (the last {recentMinutes} minutes) and OVERALL."
            : $"Write RECENT (the last {recentMinutes} minutes) only.");
        if (lookupsAllowed) sb.Append(" Documentation lookups are allowed this time, if a fact needs checking.");
        return sb.ToString();
    }
}

/// <summary>Claude's answer split into its sections; a section it didn't write is null.</summary>
public sealed record SummaryReply(string? Recent, string? Overall)
{
    public static SummaryReply Parse(string text)
    {
        string? recent = null, overall = null;
        string? current = null;
        var sb = new StringBuilder();
        void Flush()
        {
            var body = sb.ToString().Trim();
            if (current == "RECENT") recent = body;
            else if (current == "OVERALL") overall = body;
            sb.Clear();
        }
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var heading = raw.Trim().Trim('*', '#', '=', ' ').TrimEnd(':').Trim().ToUpperInvariant();
            if (heading is "RECENT" or "OVERALL")
            {
                Flush();
                current = heading;
                continue;
            }
            if (current != null) sb.Append(raw.TrimEnd()).Append('\n');
        }
        Flush();
        // An answer without the headings is still worth showing.
        if (recent == null && overall == null && text.Trim().Length > 0) recent = text.Trim();
        return new SummaryReply(recent, overall);
    }
}
