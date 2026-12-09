namespace TeamsCaptionsSaver.Desktop.Models;

/// <summary>
/// Follows who is in the current meeting and decides when the caption language needs a decision:
/// <list type="bullet">
/// <item>At the start, once captions have shown for <see cref="SettleTime"/> (so the video tiles have loaded).</item>
/// <item>When someone new is present: unknown people mean asking (suggesting the language in use);
/// a known person who doesn't know the current language means choosing again.</item>
/// <item>Not when the language in use still suits everyone present - no switching mid-meeting just
/// because a newcomer would make another language the "best" pick.</item>
/// <item>At most one question per meeting. Once you've answered (or chosen the language yourself), that
/// stands for the rest of the meeting: newcomers neither ask nor switch, and at the end everyone seen
/// in the meeting is recorded with its language (<see cref="EndMeeting"/>). "Not now" also stops the
/// questions, without recording anything - so a large meeting with people trickling in asks once.</item>
/// </list>
/// "Present" means in a video tile now, or spoke within <see cref="SpeakerMemory"/>; people who left
/// stop counting. No UI here; <c>CaptionLanguageController</c> shows the questions.
/// </summary>
public sealed class MeetingLanguageTracker
{
    public static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan SpeakerMemory = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, DateTime> _lastSpoke = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _tiles = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>People a decision, an answer or a "Not now" has covered, so they don't trigger another.</summary>
    private readonly HashSet<string> _handled = new(StringComparer.OrdinalIgnoreCase);
    private DateTime? _captionsSince;
    /// <summary>Everyone present at some point in this meeting.</summary>
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>A question was answered or dismissed (or you set the language): no more questions.</summary>
    private bool _asked;
    /// <summary>You chose the language (answer or override): it's recorded for everyone at the end.</summary>
    private bool _confirmed;

    /// <summary>The language set (or being set) for this meeting; null before the first decision.</summary>
    public string? Current { get; private set; }

    public void Reset()
    {
        _lastSpoke.Clear();
        _tiles.Clear();
        _handled.Clear();
        _captionsSince = null;
        _seen.Clear();
        _asked = false;
        _confirmed = false;
        Current = null;
    }

    /// <summary>Look at everyone present again (after the stored languages were edited).</summary>
    public void ForgetHandled() => _handled.Clear();

    /// <summary>Captions are off: nothing to decide until they're back (and have settled again).</summary>
    public void CaptionsHidden() => _captionsSince = null;

    /// <summary>Records who is in the video tiles now and who is speaking.</summary>
    public void Observe(IEnumerable<string> tiles, IEnumerable<string> speakers, DateTime now)
    {
        _captionsSince ??= now;
        _tiles = Clean(tiles).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var speaker in Clean(speakers)) _lastSpoke[speaker] = now;
        _seen.UnionWith(Present(now));
    }

    /// <summary>People present now that the app knows no language for (for the open question).</summary>
    public IReadOnlyList<string> Unknown(DateTime now, IReadOnlyDictionary<string, List<string>> known) =>
        Present(now).Where(p => !Knows(known, p)).ToList();

    /// <summary>Everyone present now, sorted by name.</summary>
    public IReadOnlyList<string> Present(DateTime now) =>
        _tiles.Concat(_lastSpoke.Where(s => now - s.Value <= SpeakerMemory).Select(s => s.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>
    /// What to do now, or null for nothing. A <see cref="UseLanguage"/> is taken as done; after an
    /// <see cref="AskLanguage"/>, report the outcome with <see cref="Answered"/>.
    /// </summary>
    public LanguageDecision? Next(DateTime now, IReadOnlyDictionary<string, List<string>> known, string preferred)
    {
        if (_asked || _captionsSince == null || now - _captionsSince < SettleTime) return null;
        var present = Present(now);
        if (present.Count == 0 || present.All(_handled.Contains)) return null;

        if (Current != null)
        {
            var unknown = present.Where(p => !Knows(known, p)).ToList();
            if (unknown.Count > 0) return new AskLanguage(unknown, Current);
            if (present.All(p => known[p].Contains(Current, StringComparer.OrdinalIgnoreCase)))
            {
                _handled.UnionWith(present); // the language in use still suits everyone
                return null;
            }
        }

        var decision = LanguageChooser.Choose(present, known, preferred);
        if (decision is UseLanguage) _handled.UnionWith(present);
        return decision;
    }

    /// <summary>
    /// The outcome of a question about <paramref name="people"/>: the language chosen, or null for
    /// "Not now". A chosen language is recorded for all of them.
    /// </summary>
    /// <returns>True if <paramref name="known"/> changed (save it).</returns>
    public bool Answered(IReadOnlyCollection<string> people, string? answer, IDictionary<string, List<string>> known)
    {
        _handled.UnionWith(people);
        _asked = true;
        if (answer == null) return false;
        _confirmed = true;
        return LanguageChooser.Record(known, people, answer);
    }

    /// <summary>
    /// You set the meeting's language yourself: it's recorded for everyone present, stands for the rest
    /// of the meeting (no questions), and is recorded at the end for those who join later.
    /// </summary>
    /// <returns>True if <paramref name="known"/> changed (save it).</returns>
    public bool Overridden(IReadOnlyCollection<string> people, string language, IDictionary<string, List<string>> known)
    {
        _handled.UnionWith(people);
        _asked = true;
        _confirmed = true;
        return LanguageChooser.Record(known, people, language);
    }

    /// <summary>
    /// The meeting is over. If you chose its language, everyone seen in it is recorded with that
    /// language (including people who joined after you answered).
    /// </summary>
    /// <returns>True if <paramref name="known"/> changed (save it).</returns>
    public bool EndMeeting(IDictionary<string, List<string>> known) =>
        _confirmed && Current != null && LanguageChooser.Record(known, _seen, Current);

    /// <returns>True if this is a different language from the one in use (so Teams must be told).</returns>
    public bool SetCurrent(string language)
    {
        if (string.Equals(Current, language, StringComparison.OrdinalIgnoreCase)) return false;
        Current = language;
        return true;
    }

    private static bool Knows(IReadOnlyDictionary<string, List<string>> known, string person) =>
        known.TryGetValue(person, out var langs) && langs.Count > 0;

    private static IEnumerable<string> Clean(IEnumerable<string> names) =>
        names.Select(n => n.Trim())
            .Where(n => n.Length > 0 && !n.Equals("Unknown", StringComparison.OrdinalIgnoreCase));
}
