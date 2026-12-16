using System.IO;
using System.Text.RegularExpressions;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Transcript;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>One caption as Teams showed it: when it appeared, when it last changed, who, and what.</summary>
public sealed record CaptionBlock(DateTime Start, DateTime End, string Speaker, string Text);

/// <summary>A stretch of the recording where an unclear term was said.</summary>
/// <param name="From">Where the clip starts in <paramref name="AudioPath"/>.</param>
/// <param name="At">When the caption with the term appeared.</param>
/// <param name="Caption">The caption around the term, for recognizing it.</param>
public sealed record TermClip(string AudioPath, TimeSpan From, TimeSpan Length, DateTime At, string Speaker, string Caption)
{
    public string LengthText => $"{Math.Max(1, (int)Math.Round(Length.TotalSeconds))} s";
}

/// <summary>The captions and audio of one meeting, to find where its unclear terms were said.</summary>
public sealed class MeetingAudio(IReadOnlyList<CaptionBlock> captions, IReadOnlyList<AudioPart> parts)
{
    public static readonly MeetingAudio None = new([], []);

    public bool HasAudio => parts.Count > 0;

    public List<TermClip> Find(string heard) => TermAudio.Find(heard, captions, parts);

    /// <summary>The live meeting's captions (as they are now) and the audio recorded so far.</summary>
    public static MeetingAudio Live(IReadOnlyList<CaptionEntry> entries, IReadOnlyList<AudioPart> parts) =>
        new(entries.Select(e => new CaptionBlock(e.FirstSeen, e.LastUpdated, e.Speaker, e.Text)).ToList(), parts);
}

/// <summary>
/// Finds an unclear term ("[[sika toki]]", written as the captions had it) in the captions, and the
/// stretch of the recording around each place it was said.
/// </summary>
public static partial class TermAudio
{
    /// <summary>A caption up to this long is played whole; in a longer one, a window around the term's estimated place.</summary>
    private const double WholeCaptionSeconds = 25;
    private static readonly TimeSpan WindowBefore = TimeSpan.FromSeconds(8), WindowAfter = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan MinLength = TimeSpan.FromSeconds(4);

    /// <summary>Every place the term was said that has audio, shortest clip first (the most precise).</summary>
    public static List<TermClip> Find(string heard, IEnumerable<CaptionBlock> captions, IReadOnlyList<AudioPart> parts)
    {
        var want = Words(heard);
        var clips = new List<TermClip>();
        if (want.Count == 0 || parts.Count == 0) return clips;
        // Teams sometimes shows the same caption again later: only where it first appeared is right.
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in captions.OrderBy(c => c.Start))
        {
            if (!seen.Add(c.Text.Trim())) continue;
            var words = Words(c.Text);
            int at = BestMatch(want, words);
            if (at < 0) continue;

            // Captions appear a moment after the words are said (TranscriptExporter.AudioLead).
            var lead = TranscriptExporter.AudioLead;
            var span = c.End > c.Start ? c.End - c.Start : TimeSpan.Zero;
            DateTime from, to;
            if (span.TotalSeconds <= WholeCaptionSeconds)
            {
                from = c.Start - lead - TimeSpan.FromSeconds(1);
                to = c.End - lead + TimeSpan.FromSeconds(2);
            }
            else
            {
                // Spoken at about the same pace as the caption grew.
                var estimate = c.Start + span * (words[at].Index / (double)Math.Max(1, c.Text.Length));
                from = estimate - lead - WindowBefore;
                to = estimate - lead + WindowAfter;
            }
            if (to - from < MinLength) to = from + MinLength;

            int p = LastIndex(parts, from);
            if (p < 0)
            {
                if (to <= parts[0].Start) continue; // said before the recording started
                p = 0;
                from = parts[0].Start;
            }
            var part = parts[p];
            if (p + 1 < parts.Count && to > parts[p + 1].Start) to = parts[p + 1].Start; // a clip stays in one file
            if (to <= from || !File.Exists(part.Path)) continue;
            clips.Add(new TermClip(part.Path, from - part.Start, to - from, c.Start, c.Speaker, Snippet(c.Text, words[at].Index)));
        }
        return clips.OrderBy(c => c.Length).ThenBy(c => c.At).ToList();
    }

    private static int LastIndex(IReadOnlyList<AudioPart> parts, DateTime time)
    {
        for (int i = parts.Count - 1; i >= 0; i--)
            if (parts[i].Start <= time) return i;
        return -1;
    }

    private readonly record struct Word(string Text, int Index);

    private static List<Word> Words(string text) =>
        WordRx().Matches(text).Select(m => new Word(m.Value.ToLowerInvariant(), m.Index)).ToList();

    /// <summary>
    /// Where in <paramref name="words"/> the term starts, or -1. Captions differ a little from what Claude
    /// wrote (endings, one letter), so words match loosely, and most of a longer term is enough.
    /// </summary>
    private static int BestMatch(List<Word> want, List<Word> words)
    {
        int n = want.Count, best = -1, bestMatched = 0;
        int needed = n <= 2 ? n : (int)Math.Ceiling(n * 0.6);
        for (int i = 0; i < words.Count; i++)
        {
            if (!Similar(want[0].Text, words[i].Text) && (n == 1 || !Similar(want[1].Text, words[i].Text))) continue;
            int matched = 0, j = i, end = Math.Min(words.Count, i + n + 2);
            foreach (var w in want)
            {
                for (int k = j; k < end; k++)
                {
                    if (!Similar(w.Text, words[k].Text)) continue;
                    matched++;
                    j = k + 1;
                    break;
                }
            }
            if (matched >= needed && matched > bestMatched)
            {
                best = i;
                bestMatched = matched;
            }
        }
        return best;
    }

    /// <summary>The same word, give or take an ending ("tsekkeri", "tsekkeristä") or one wrong letter.</summary>
    internal static bool Similar(string a, string b)
    {
        if (a == b) return true;
        int shorter = Math.Min(a.Length, b.Length);
        if (shorter < 4) return false;
        int prefix = 0;
        while (prefix < shorter && a[prefix] == b[prefix]) prefix++;
        if (prefix >= Math.Max(4, (int)(shorter * 0.75))) return true;
        return Math.Abs(a.Length - b.Length) <= 1 && shorter >= 5 && EditDistance(a, b) <= 1;
    }

    private static int EditDistance(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(prev[j] + 1, cur[j - 1] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    /// <summary>About a line of the caption around the term.</summary>
    private static string Snippet(string text, int index)
    {
        const int before = 40, after = 70;
        int start = Math.Max(0, index - before), end = Math.Min(text.Length, index + after);
        while (start > 0 && !char.IsWhiteSpace(text[start - 1])) start--;
        while (end < text.Length && !char.IsWhiteSpace(text[end])) end++;
        return (start > 0 ? "…" : "") + text[start..end].Trim() + (end < text.Length ? "…" : "");
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")] private static partial Regex WordRx();
}
