using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>A saved meeting: its JSON transcript, and its summary next to it if there is one.</summary>
public sealed record PastMeeting(string Title, DateTime StartedAt, DateTime? EndedAt, IReadOnlyList<string> Participants, int Turns, string TranscriptPath)
{
    public int Speakers => Participants.Count;

    /// <summary>The key of the meeting's project choice in the settings: the transcript's file name.</summary>
    public string Key => Path.GetFileName(TranscriptPath);

    /// <summary>"…/2026-12-03_15-55_Ayush Gupta summary.md", as the app saves it at the end of a meeting.</summary>
    public string SummaryPath => MeetingHistory.SummaryPathFor(TranscriptPath);

    public bool HasSummary => File.Exists(SummaryPath);

    /// <summary>The detailed minutes, next to the short ones in <see cref="SummaryPath"/>.</summary>
    public string DetailedPath => MeetingHistory.DetailedPathFor(SummaryPath);

    public bool HasDetailed => File.Exists(DetailedPath);

    public TimeSpan? Duration => EndedAt is { } end && end > StartedAt ? end - StartedAt : null;
}

/// <summary>What a saved summary file shows: the summary itself, and the note at its end.</summary>
public sealed record SavedSummary(string Body, string? Project, string? Note, string? Participants = null);

/// <summary>Finds the meetings saved in the transcripts folder and reads their transcripts and summaries.</summary>
public static partial class MeetingHistory
{
    public static string SummaryPathFor(string transcriptPath) =>
        Path.Combine(Path.GetDirectoryName(transcriptPath)!, Path.GetFileNameWithoutExtension(transcriptPath) + " summary.md");

    /// <summary>"… summary.md" -> "… summary (detailed).md"</summary>
    public static string DetailedPathFor(string summaryPath) =>
        Path.Combine(Path.GetDirectoryName(summaryPath)!, Path.GetFileNameWithoutExtension(summaryPath) + " (detailed).md");

    /// <summary>Every saved meeting with captions under <paramref name="folder"/>, the newest first.</summary>
    public static List<PastMeeting> Find(string folder)
    {
        var meetings = new List<PastMeeting>();
        if (!Directory.Exists(folder)) return meetings;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(folder, "*.json", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true });
        }
        catch (IOException)
        {
            return meetings;
        }
        foreach (var file in files)
        {
            // A filtered export is a part of a meeting that's also saved whole.
            if (Path.GetFileNameWithoutExtension(file).EndsWith("_filtered", StringComparison.OrdinalIgnoreCase)) continue;
            if (Read(file) is { Turns: > 0 } meeting) meetings.Add(meeting);
        }
        return meetings.OrderByDescending(m => m.StartedAt).ToList();
    }

    /// <summary>The meeting in a transcript, or null if the file isn't one of the app's JSON transcripts.</summary>
    public static PastMeeting? Read(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("turns", out var turns) || turns.ValueKind != JsonValueKind.Array
                || !root.TryGetProperty("startedAt", out var started) || !TryDate(started, out var startedAt))
                return null;
            var title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "";
            DateTime? endedAt = root.TryGetProperty("endedAt", out var e) && TryDate(e, out var end) ? end : null;
            var speakers = root.TryGetProperty("speakers", out var s) && s.ValueKind == JsonValueKind.Array
                ? s.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
                    .Where(x => x.Trim().Length > 0).Distinct().ToList()
                : [];
            return new PastMeeting(title.Trim().Length > 0 ? title.Trim() : "Meeting", startedAt, endedAt, speakers, turns.GetArrayLength(), path);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or FormatException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The transcript's turns as captions, for summarizing.</summary>
    public static List<CaptionEntry> LoadCaptions(string path)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream);
        var entries = new List<CaptionEntry>();
        int key = 0;
        foreach (var turn in doc.RootElement.GetProperty("turns").EnumerateArray())
        {
            var text = Str(turn, "text");
            if (text.Trim().Length == 0 || !turn.TryGetProperty("start", out var st) || !TryDate(st, out var start)) continue;
            var speaker = Str(turn, "speaker");
            var end = turn.TryGetProperty("end", out var en) && TryDate(en, out var e) ? e : start;
            entries.Add(new CaptionEntry
            {
                Key = (key++).ToString(), FirstSeen = start, Speaker = speaker, RawSpeaker = speaker, Text = text,
                LastUpdated = end,
            });
        }
        return entries;
    }

    /// <summary>
    /// A saved meeting's captions (each as Teams showed it, for finer timing than whole turns) and its
    /// audio files, to find where something was said. Empty when the transcript can't be read.
    /// </summary>
    public static MeetingAudio LoadAudio(string transcriptPath)
    {
        try
        {
            using var stream = File.OpenRead(transcriptPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;
            var folder = Path.GetDirectoryName(transcriptPath)!;
            var parts = new List<AudioPart>();
            if (root.TryGetProperty("audioFiles", out var files) && files.ValueKind == JsonValueKind.Array)
                foreach (var f in files.EnumerateArray())
                    if (Str(f, "file") is { Length: > 0 } name && f.TryGetProperty("start", out var st) && TryDate(st, out var start))
                        parts.Add(new AudioPart(Path.Combine(folder, name), start));

            var captions = new List<CaptionBlock>();
            if (root.TryGetProperty("turns", out var turns) && turns.ValueKind == JsonValueKind.Array)
            {
                foreach (var turn in turns.EnumerateArray())
                {
                    if (!turn.TryGetProperty("start", out var ts) || !TryDate(ts, out var turnStart)) continue;
                    var turnEnd = turn.TryGetProperty("end", out var te) && TryDate(te, out var e) ? e : turnStart;
                    var speaker = Str(turn, "speaker");
                    var blocks = new List<(DateTime Time, string Text)>();
                    if (turn.TryGetProperty("captions", out var cs) && cs.ValueKind == JsonValueKind.Array)
                        foreach (var c in cs.EnumerateArray())
                            if (c.TryGetProperty("time", out var ct) && TryDate(ct, out var time) && Str(c, "text") is { Length: > 0 } text)
                                blocks.Add((time, text));
                    if (blocks.Count == 0)
                    {
                        captions.Add(new CaptionBlock(turnStart, turnEnd, speaker, Str(turn, "text")));
                        continue;
                    }
                    // A caption lasts until the next one appears (the last one until the turn ends).
                    for (int i = 0; i < blocks.Count; i++)
                    {
                        var end = i + 1 < blocks.Count ? blocks[i + 1].Time : turnEnd > blocks[i].Time ? turnEnd : blocks[i].Time;
                        captions.Add(new CaptionBlock(blocks[i].Time, end, speaker, blocks[i].Text));
                    }
                }
            }
            return new MeetingAudio(captions, parts);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return MeetingAudio.None;
        }
    }

    /// <summary>
    /// The summary from a saved summary file, without what the window shows itself: the title, the date
    /// line (its project is kept), the last-minutes section of a live summary and the closing note.
    /// </summary>
    public static SavedSummary ParseSummaryFile(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').ToList();
        string? project = null, note = null, participants = null;
        var body = new List<string>();
        bool skipping = false, headerDone = false;
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd();
            if (!headerDone)
            {
                if (line.Length == 0) continue;
                if (line.StartsWith("# ")) continue; // the title
                if (DateLineRx().Match(line) is { Success: true } m)
                {
                    if (m.Groups[1].Success) project = m.Groups[1].Value.Trim();
                    continue;
                }
                if (line.StartsWith("Participants:", StringComparison.OrdinalIgnoreCase))
                {
                    participants = line["Participants:".Length..].Trim();
                    continue;
                }
                if (line.StartsWith("Project:", StringComparison.OrdinalIgnoreCase))
                {
                    project = line["Project:".Length..].Trim();
                    continue;
                }
                headerDone = true;
            }
            // The app's own sections: "## The meeting" (older files) holds the summary; "## The last minutes"
            // of a live summary isn't wanted afterwards. Other headings are the summary's own.
            if (line.Equals("## The meeting", StringComparison.OrdinalIgnoreCase))
            {
                skipping = false;
                continue;
            }
            if (line.Equals("## The last minutes", StringComparison.OrdinalIgnoreCase))
            {
                skipping = true;
                continue;
            }
            if (skipping && line.StartsWith("#")) skipping = false;
            if (line.StartsWith("_Written by", StringComparison.Ordinal))
            {
                note = line.Trim('_');
                continue;
            }
            if (!skipping) body.Add(line);
        }
        // Older summaries may end with a remark from Claude about its lookups: not part of the minutes.
        return new SavedSummary(Minutes.DropTrailingRemarks(string.Join("\n", body).Trim()), project, note, participants);
    }

    /// <summary>
    /// The meeting's project: the one chosen for it (none is a choice too), otherwise the one its title
    /// matches. <paramref name="chosen"/> tells which.
    /// </summary>
    public static Project? ProjectFor(PastMeeting meeting, AppSettings settings, out bool chosen)
    {
        chosen = settings.MeetingProjects.TryGetValue(meeting.Key, out var name);
        if (chosen)
        {
            if (name!.Length == 0) return null;
            var project = settings.Projects.FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
            if (project != null) return project;
            chosen = false; // the project was removed since: back to the title
        }
        return Project.Detect(meeting.Title, settings.Projects);
    }

    private static bool TryDate(JsonElement e, out DateTime value)
    {
        value = default;
        return e.ValueKind == JsonValueKind.String && e.TryGetDateTime(out value);
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}(?: · (.+))?$")]
    private static partial Regex DateLineRx();
}
