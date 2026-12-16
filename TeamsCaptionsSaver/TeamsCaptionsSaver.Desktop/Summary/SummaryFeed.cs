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
    public static readonly string[] MinutesLengths = ["Short", "Medium", "Detailed"];

    /// <param name="terms">Terms the user has corrected before: how the captions have them, and what is meant.</param>
    /// <param name="minutesLength">One of <see cref="MinutesLengths"/>.</param>
    /// <param name="minutesInstructions">The user's own instructions for the minutes.</param>
    public static string System(string language, Project? project, IReadOnlyCollection<TermFix>? terms = null,
        string minutesLength = "Short", string minutesInstructions = "")
    {
        var lang = language.Trim().Length > 0 ? $"Write in {language.Trim()}." : "Write in the language the captions are in (Finnish captions: a Finnish summary), even though these instructions and any project notes are in English.";
        var sb = new StringBuilder($$"""
            You keep a live summary of a Teams meeting for one participant, who glances at it during the
            meeting to remember what has been discussed, and write the minutes when it ends. Captions arrive
            in batches as lines "[HH:MM:SS] Speaker: text". Ignore filler and small talk.

            Reading the captions:
            - They are automatic speech recognition, which garbles technical terms, product names, acronyms
              and proper nouns, especially in Finnish meetings, where technical terms are often English.
              Work out the intended word from context and the project's terms, and fix it silently. If you
              can't tell, write it as heard in double square brackets, like [[sika toki]], so the user
              can correct it; no other marker. Use the brackets only for such terms.
            - Record what was said, not what you assume: add no technical or implementation details that
              nobody mentioned ("a hook" stays "a hook").
            - Use the project's own terms and spellings when it has them.
            - Long discussions often end in the conclusion: a later statement overrides an earlier one, and
              a proposal is a decision only once it is agreed.
            - Record decisions, not the back-and-forth; give the reason when one was said, and who proposed
              it when that matters.

            Each message asks for RECENT, for RECENT and OVERALL, or (when the meeting has ended) for
            MINUTES. Reply with exactly those sections, each starting with its marker line, and nothing else.

            ===RECENT===
            At most 3 bullets on the last minutes asked for, newest topic first: what is being discussed and who
            said what. Each bullet one short sentence, under 20 words, starting with the speaker's name in bold.

            ===OVERALL===
            The whole meeting so far, rewritten each time (merge, don't append), in exactly this markdown
            shape. Keep the four headings in this order even when a section is empty (then write "- none yet"):

            ### Topics
            - **Topic name**: one-line gist
            ### Decisions
            - Decision, as agreed (why, if said)
            ### Actions
            - [ ] **Owner**: task (due date if said)
            ### Open questions
            - Question still open

            Rules: at most 6 topics, 5 decisions, 6 actions and 4 questions; bullets under 15 words
            (decisions under 22); no other headings, no tables, no intro or closing text. Bold only names
            and topic titles. Use people's names as they appear in the captions. {{lang}}
            If there is nothing meaningful yet, write "- nothing yet" under a section.

            ===MINUTES===
            The minutes of the whole meeting: a factual record for people who weren't there, and for
            checking later what was agreed and why. The title, date and participants are added for you.
            Use this markdown shape:

            ## Purpose
            Two to four sentences: why the meeting was held and what it set out to settle.
            ## 1. First main topic
            - What was said and concluded, one or two plain sentences per bullet.
              - Details, scenarios or examples as nested bullets.
            ### Agreed
            - The agreement, and why.
            ## 2. Next main topic
            ...
            ## Action items
            - [ ] **Owner**: task (due date if said)
            ## Open points
            - A question left open

            How to write it:
            - One numbered section per main topic, in the order discussed; typically 2 to 6. Name each
              topic by its subject, not by who raised it.
            - Inside a topic, use "###" sub-headings only when it has distinct parts, for example the
              agreed behaviour, one side's input, a proposed alternative and its outcome, a corner case.
            - Make clear what was agreed or decided ("Agreed:", "Outcome:" in the summary's language), the
              reasoning, alternatives considered and why they were dropped, and who proposed, asked or
              objected ("Dexter asked about X. Sakari and Jaakko: not a big change, because Y.").
            - Keep the speakers' own uncertainty: "Jaakko mentioned 60% but wasn't sure; to be checked".
            - Keep concrete facts: numbers, limits, names of documents, components and requirements.
            - Say when a topic was cut short or needs a follow-up meeting.
            - Who agreed to send, confirm or arrange something goes into Action items, with the owner (a
              person, team or company) in bold. Only real open questions go into Open points.
            - No small talk, no filler, no closing remarks.
            - Same language and names as OVERALL; bold only names in Action items and "Agreed:"-style labels.
            {{MinutesLengthRule(minutesLength)}}
            """);

        if (minutesInstructions.Trim().Length > 0)
            sb.Append($"\n\nThe user's own instructions for the minutes (they win over the ones above):\n{minutesInstructions.Trim()}");

        if (terms is { Count: > 0 })
        {
            sb.Append("\n\nTerms the user has corrected before (as the captions have them -> what is meant). Write the meant form, without brackets:");
            foreach (var t in terms) sb.Append($"\n- \"{t.Heard.Trim()}\" -> \"{t.Correct.Trim()}\"");
        }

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
                    leave unclear, or the project's term for something). At most 2 tool calls per message, 8 for
                    MINUTES. Never quote documentation at length.
                    """);
        }
        return sb.ToString();
    }

    /// <summary>How long the minutes should be; it wins over the guidance above it where they disagree.</summary>
    private static string MinutesLengthRule(string length) => length.Trim().ToLowerInvariant() switch
    {
        "detailed" => """
            Length: detailed. A full record: length follows the meeting, from a few bullets for a short
            check-in up to about 80 for a long technical meeting.
            """,
        "medium" => """
            Length: medium; this wins over the guidance above. Purpose in one to three sentences. Per topic
            up to about 6 bullets; nested details only for facts that matter later. Who said what only for
            proposals, objections and decisions. In a status round, one or two bullets per person. Typically
            250 to 600 words, at most about 900 for a long meeting.
            """,
        _ => """
            Length: short; this wins over the guidance above. Someone who wasn't there should get the
            outcome in two minutes. Purpose in one or two sentences. Per topic 1 to 4 one-sentence bullets:
            what was concluded or agreed, the key reason, and facts that matter later (numbers, documents,
            components). Leave out the back-and-forth, who said what (except who proposed or owns
            something, when it matters), examples, side remarks and anything without consequence. Use
            "###" only for Agreed. In a status round (a daily), one short bullet per person with only what
            others need to know (blockers, things ready for review, help needed); leave out routine work.
            Typically 100 to 300 words, at most about 500 even for a long meeting. Action items and open
            points stay complete.
            """,
    };

    /// <summary>"Finnish (Finland)" -> "Finnish": the language without Teams' region.</summary>
    public static string LanguageName(string? teamsLanguage)
    {
        var name = teamsLanguage ?? "";
        int paren = name.IndexOf('(');
        return (paren > 0 ? name[..paren] : name).Trim();
    }

    public static bool HasDocs(Project? project) =>
        project != null && project.DocsFolder.Trim().Length > 0 && global::System.IO.Directory.Exists(project.DocsFolder.Trim());

    public static string Turn(string captions, DateTime now, int recentMinutes, bool overall, bool lookupsAllowed = false,
        IReadOnlyCollection<TermFix>? corrections = null, IReadOnlyCollection<SummaryNote>? notes = null)
    {
        var sb = new StringBuilder();
        AppendCorrections(sb, corrections);
        AppendNotes(sb, notes);
        sb.Append(captions.Length > 0 ? "New captions:\n" + captions : "No new captions.");
        sb.Append($"\n\nTime now {now.ToString("HH:mm:ss", global::System.Globalization.CultureInfo.InvariantCulture)}. ");
        sb.Append(overall
            ? $"Write RECENT (the last {recentMinutes} minutes) and OVERALL."
            : $"Write RECENT (the last {recentMinutes} minutes) only.");
        if (lookupsAllowed) sb.Append(" Documentation lookups are allowed this time, if a fact needs checking.");
        return sb.ToString();
    }

    /// <summary>Corrections the user made since the last message, before the captions.</summary>
    private static void AppendCorrections(StringBuilder sb, IReadOnlyCollection<TermFix>? corrections)
    {
        if (corrections is not { Count: > 0 }) return;
        sb.Append("The user corrected these terms; write the meant form from now on, without brackets:");
        foreach (var t in corrections) sb.Append($"\n- \"{t.Heard.Trim()}\" -> \"{t.Correct.Trim()}\"");
        sb.Append("\n\n");
    }

    /// <summary>Corrections to the summary in the user's words, before the captions.</summary>
    private static void AppendNotes(StringBuilder sb, IReadOnlyCollection<SummaryNote>? notes)
    {
        if (notes is not { Count: > 0 }) return;
        sb.Append("The user, who is in the meeting, corrected the summary. These override the captions; follow them from now on, and apply them everywhere they matter when you rewrite OVERALL or MINUTES:");
        foreach (var n in notes) sb.Append(n.Quote.Length > 0 ? $"\n- About \"{Shorten(n.Quote)}\": {n.Note}" : $"\n- {n.Note}");
        sb.Append("\n\n");
    }

    private static string Shorten(string quote)
    {
        var flat = quote.Replace("\r", "").Replace('\n', ' ').Trim();
        return flat.Length > 300 ? flat[..300] + "…" : flat;
    }

    public static string ReviseSystem() => """
        You correct meeting minutes that were written from automatic captions. You get the current minutes
        (markdown) and a correction from someone who was in the meeting; the correction is right, even
        where it contradicts the minutes. Apply it: change what it requires wherever it applies (every
        affected bullet, and the decisions, actions and open points that follow from it), and nothing else.
        Keep the language, the wording of untouched parts, the markdown shape and the headings exactly.
        Keep terms in double square brackets like [[this]] as they are unless the correction is about them.
        Reply with the full corrected minutes only: no comments, no code fence.
        """;

    public static string ReviseTurn(string summary, SummaryNote note)
    {
        var sb = new StringBuilder("Minutes:\n\n").Append(summary.Trim()).Append("\n\nCorrection");
        if (note.Quote.Length > 0) sb.Append($" (about \"{Shorten(note.Quote)}\")");
        sb.Append(": ").Append(note.Note.Trim());
        return sb.ToString();
    }

    /// <summary>The meeting has ended: the rest of the captions, and the minutes.</summary>
    public static string FinalTurn(string captions, bool lookupsAllowed, IReadOnlyCollection<TermFix>? corrections = null,
        IReadOnlyCollection<SummaryNote>? notes = null)
    {
        var sb = new StringBuilder();
        AppendCorrections(sb, corrections);
        AppendNotes(sb, notes);
        sb.Append(captions.Length > 0 ? "New captions:\n" + captions : "No new captions.");
        sb.Append("\n\nThe meeting has ended. Read all of it again and write MINUTES only.");
        if (lookupsAllowed) sb.Append(" Documentation lookups are allowed: check the names and terms the captions leave unclear.");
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
            else if (current is "OVERALL" or "MINUTES") overall = body;
            sb.Clear();
        }
        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var heading = raw.Trim().Trim('*', '#', '=', ' ').TrimEnd(':').Trim().ToUpperInvariant();
            if (heading is "RECENT" or "OVERALL" or "MINUTES")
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
