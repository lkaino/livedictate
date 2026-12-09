using TeamsCaptionsSaver.Desktop.Capture;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Picks the meeting's caption language from who is in it (<see cref="MeetingLanguageTracker"/>), asks
/// when someone is new, lets you override it, and tells the reader to set it in Teams.
/// Use from the UI thread.
/// </summary>
internal sealed class CaptionLanguageController
{
    private readonly AppSettings _settings;
    private readonly TeamsCaptionReader _reader;
    private readonly MeetingLanguageTracker _tracker = new();
    private LanguageDialog? _dialog;
    private bool _inMeeting;

    public CaptionLanguageController(AppSettings settings, TeamsCaptionReader reader)
    {
        _settings = settings;
        _reader = reader;
    }

    /// <summary>The meeting's caption language as the app last set or found it; null before deciding.</summary>
    public string? Current => _tracker.Current;

    /// <summary>People in the current meeting right now.</summary>
    public IReadOnlyList<string> Present => _tracker.Present(DateTime.UtcNow);

    /// <summary>Raised when <see cref="Current"/> changes.</summary>
    public event Action? CurrentChanged;

    /// <summary>Turns the automatic choice on or off (from the settings). Overriding still works when off.</summary>
    public void SettingsChanged()
    {
        if (_settings.AutoCaptionLanguage) return;
        CloseDialog();
    }

    /// <summary>The stored languages were edited: look at the people present again.</summary>
    public void LanguagesEdited() => _tracker.ForgetHandled();

    public void OnSnapshot(CaptureSnapshot snap)
    {
        if (!snap.InMeeting) return;
        if (!snap.CaptionsVisible)
        {
            _tracker.CaptionsHidden();
            return;
        }

        var now = DateTime.UtcNow;
        _tracker.Observe(snap.Participants ?? [], snap.Captions.Select(c => c.Speaker), now);
        if (_dialog != null)
        {
            _dialog.Update(_tracker.Unknown(now, _settings.ParticipantLanguages), _tracker.Present(now));
            return;
        }
        if (!_settings.AutoCaptionLanguage) return;

        switch (_tracker.Next(now, _settings.ParticipantLanguages, _settings.PreferredCaptionLanguage))
        {
            case UseLanguage use:
                Apply(use.Language, _tracker.Current == null ? "everyone here knows it" : "not everyone here knows the current one");
                break;
            case AskLanguage ask:
                Ask(ask);
                break;
        }
    }

    /// <summary>Call when a new meeting starts (including switching to another meeting).</summary>
    public void MeetingStarted()
    {
        CloseDialog();
        _tracker.Reset();
        _inMeeting = true;
        // Don't carry the last meeting's language into this one before deciding.
        _reader.CaptionLanguage = "";
        CurrentChanged?.Invoke();
    }

    /// <summary>Call when the meeting ends: an unanswered question goes away; a chosen language is remembered.</summary>
    public void MeetingEnded()
    {
        _inMeeting = false;
        CloseDialog();
        if (_tracker.EndMeeting(_settings.ParticipantLanguages))
        {
            _settings.Save();
            Log.Write($"Caption language: remembered {_tracker.Current} for everyone in the meeting.");
        }
    }

    /// <summary>
    /// You set the meeting's language: Teams switches to it, everyone present is recorded with it, and
    /// it stands for the rest of the meeting (no questions; later joiners are recorded at the end).
    /// </summary>
    /// <returns>False when there is no meeting to set it for.</returns>
    public bool Override(string language)
    {
        language = language.Trim();
        if (!_inMeeting || language.Length == 0) return false;
        CloseDialog();
        if (_tracker.Overridden(_tracker.Present(DateTime.UtcNow), language, _settings.ParticipantLanguages)) _settings.Save();
        if (!Apply(language, "you set it"))
            Log.Write($"Caption language: kept {language} (you set it).");
        return true;
    }

    private void Ask(AskLanguage ask)
    {
        var now = DateTime.UtcNow;
        Log.Write(ask.Unknown.Count > 0
            ? $"Caption language: asking, new participants: {Names(ask.Unknown)}."
            : "Caption language: asking, the participants share no known language.");
        LanguageDialog? dialog = null;
        dialog = _dialog = new LanguageDialog(ask.Unknown, _tracker.Present(now), ask.Suggested, Choices(), answer =>
        {
            if (_dialog != dialog) return; // closed because the meeting ended or you set the language
            _dialog = null;
            // Everyone present when you answer, including people who joined while the question was open.
            var people = _tracker.Present(DateTime.UtcNow);
            if (_tracker.Answered(people, answer, _settings.ParticipantLanguages)) _settings.Save();
            if (answer == null) Log.Write("Caption language: not now (no more questions this meeting).");
            else Apply(answer, "you chose it");
        });
    }

    /// <returns>True if the language changed (and Teams was told).</returns>
    private bool Apply(string language, string why)
    {
        if (!_tracker.SetCurrent(language)) return false;
        Log.Write($"Caption language: {language} ({why}).");
        _reader.CaptionLanguage = language;
        CurrentChanged?.Invoke();
        return true;
    }

    private void CloseDialog()
    {
        var dialog = _dialog;
        _dialog = null; // so its callback ignores the close
        dialog?.Close();
    }

    /// <summary>Languages to offer: the common ones, plus any the app has learned or is set to prefer.</summary>
    public IEnumerable<string> Choices() =>
        SpokenLanguage.Choices
            .Concat(_settings.ParticipantLanguages.Values.SelectMany(l => l))
            .Append(_settings.PreferredCaptionLanguage)
            .Where(l => l.Trim().Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase);

    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 6 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(5))} and {names.Count - 5} others";
}
