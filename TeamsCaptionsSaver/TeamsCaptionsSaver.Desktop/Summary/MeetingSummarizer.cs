using System.IO;
using System.Text;
using System.Windows.Threading;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// Keeps the meeting summary up to date with the local Claude Code: one Claude conversation per meeting,
/// fed only the captions that are new since the last update, so the earlier part comes from the prompt
/// cache. The short-term summary is asked for every update, the whole-meeting one every few minutes.
/// Use from the UI thread.
/// </summary>
internal sealed class MeetingSummarizer : IDisposable
{
    /// <summary>The whole-meeting summary is rewritten at most this often (it's the longer, costlier answer).</summary>
    public static readonly TimeSpan OverallEvery = TimeSpan.FromMinutes(5);

    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan RetryAfterError = TimeSpan.FromMinutes(2);

    private readonly AppSettings _settings;
    private readonly Func<string?> _meetingLanguage; // Teams' meeting spoken language, e.g. "Finnish (Finland)"
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly SummaryFeed _feed = new();
    private ClaudeSession? _claude;
    private SummaryWindow? _window;
    private IReadOnlyList<CaptionEntry> _entries = [];
    private readonly Func<IReadOnlyList<AudioPart>> _audioParts;
    private bool _inMeeting;
    private bool _active; // summarizing this meeting (on, and the window not closed)
    private bool _busy;
    private DateTime _lastUpdate = DateTime.MinValue;
    private DateTime _lastOverall = DateTime.MinValue;
    private DateTime _retryAt = DateTime.MinValue;
    private string? _recent, _overall;
    private string _title = "";
    private DateTime _startedAt = DateTime.Now;
    private Project? _project;
    private bool _projectDetected;
    private bool _projectPicked; // chosen in the window for this meeting
    private string? _sessionKey; // what the Claude conversation was started with: model, project
    private int _generation; // bumped per meeting, so a late answer from the last one is dropped
    private int _totalIn, _totalCached, _totalOut, _updates;
    private readonly List<TermFix> _pendingCorrections = []; // made since the last message to Claude
    private string? _detailed; // the detailed minutes, when _overall holds the short ones
    private readonly List<SummaryNote> _meetingNotes = []; // the user's corrections to this meeting's summary
    private readonly List<SummaryNote> _pendingNotes = []; // not yet told to the current Claude conversation

    /// <param name="audioParts">The meeting's audio files so far, to listen to where a term was said.</param>
    public MeetingSummarizer(AppSettings settings, Func<string?> meetingLanguage, Func<IReadOnlyList<AudioPart>> audioParts)
    {
        _settings = settings;
        _meetingLanguage = meetingLanguage;
        _audioParts = audioParts;
        _timer.Tick += (_, _) => OnTick();
        _timer.Start();
    }

    /// <summary>The settings changed: turning it off stops at once; the model applies from the next update.</summary>
    public void SettingsChanged()
    {
        if (_settings.SummaryEnabled)
        {
            if (_inMeeting && !_active) Show();
            return;
        }
        _active = false;
        StopClaude();
        _window?.Hide();
    }

    /// <summary>Call on every snapshot with the meeting's captions.</summary>
    public void OnCaptions(IReadOnlyList<CaptionEntry> entries) => _entries = entries;

    public void MeetingStarted(string title)
    {
        _generation++;
        _inMeeting = true;
        _title = title;
        _startedAt = DateTime.Now;
        _project = Project.Detect(title, _settings.Projects);
        _projectDetected = _project != null;
        _projectPicked = false;
        _meetingNotes.Clear();
        _pendingNotes.Clear();
        _detailed = null;
        if (_project != null) Log.Write($"Meeting summary: the meeting looks like project {_project.Name}.");
        StopClaude();
        _feed.Reset();
        _recent = _overall = null;
        _lastUpdate = DateTime.Now; // the first update comes after one interval of captions
        _lastOverall = DateTime.MinValue;
        _retryAt = DateTime.MinValue;
        _totalIn = _totalCached = _totalOut = _updates = 0;
        _window?.Clear();
        _window?.ShowProject(_project?.Name, _projectDetected);
        _active = false;
        if (_settings.SummaryEnabled) Show();
    }

    /// <summary>
    /// The meeting ended: one last update with everything, saved to <paramref name="savePath"/> (if given),
    /// then the Claude conversation ends and the window closes (Show summary brings it back).
    /// </summary>
    public async void MeetingEnded(string? savePath)
    {
        _inMeeting = false;
        bool wasActive = _active;
        _active = false;
        int generation = _generation;
        if (wasActive)
        {
            // Wait for an update that's under way, then the final one.
            while (_busy) await Task.Delay(500);
            if (generation != _generation) return;
            if (_feed.HasSentAnything || _entries.Count > 0) await Update(overall: true, everything: true, manual: false, final: true);
            if (generation != _generation) return; // the next meeting has started meanwhile
            await WriteShortMinutes(generation);
            if (generation != _generation) return;
            StopClaude();
            if (savePath != null && (_overall != null || _recent != null)) Save(savePath);
        }
        _window?.ShowStatus("Meeting ended", detail: Totals());
        if (_window is { IsVisible: true })
        {
            SaveBounds();
            _window.Hide();
        }
    }

    /// <summary>
    /// Summarizes the transcript shown now from the start, in a meeting or after it, and shows the window.
    /// Outside a meeting it starts over, so a different transcript doesn't mix with the last one.
    /// </summary>
    public void SummarizeNow(string title, DateTime startedAt)
    {
        if (!_inMeeting)
        {
            _generation++;
            StopClaude();
            _feed.Reset();
            _recent = _overall = _detailed = null;
            _totalIn = _totalCached = _totalOut = _updates = 0;
            _title = title;
            _startedAt = startedAt;
            if (_project == null || !_projectDetected)
            {
                _project = Project.Detect(title, _settings.Projects);
                _projectDetected = _project != null;
            }
            _window?.Clear();
            _window?.ShowProject(_project?.Name, _projectDetected);
        }
        Show();
        _ = Update(overall: true, everything: true, manual: true);
    }

    /// <summary>The project chosen in the window for this meeting ("" = none), or null if it wasn't.</summary>
    public string? PickedProject => _projectPicked ? _project?.Name ?? "" : null;

    /// <summary>The minutes: the meeting's title and date, its project and the whole-meeting summary.</summary>
    public string? MinutesMarkdown() =>
        _overall == null ? null : Minutes.Markdown(_title, _startedAt, _project?.Name, _overall, Participants());

    private List<string> Participants() =>
        _entries.Select(e => e.Speaker).Where(s => s.Trim().Length > 0).Distinct().ToList();

    /// <summary>
    /// Asks what the unclear terms mean, remembers the answers for the meeting's project, fixes the
    /// summary shown, and tells Claude with the next captions.
    /// </summary>
    private void CorrectTerms(IReadOnlyList<string> heard, bool selected = false)
    {
        if (heard.Count == 0) return;
        var fixes = TermsDialog.Ask(_window, heard, UnclearTerms.WhereFor(_project),
            selected ? "What should this say? It's corrected wherever it appears in the summary:" : null,
            MeetingAudio.Live(_entries, _audioParts()));
        if (fixes is not { Count: > 0 }) return;
        UnclearTerms.Remember(UnclearTerms.ListFor(_settings, _project), fixes);
        _settings.Save();
        _pendingCorrections.AddRange(fixes);
        Log.Write($"Corrected {fixes.Count} term(s) for {UnclearTerms.WhereFor(_project)}: " +
                  string.Join(", ", fixes.Select(f => $"{f.Heard} -> {f.Correct}")));
        var recent = _recent == null ? null : UnclearTerms.ApplyEverywhere(_recent, fixes);
        var overall = _overall == null ? null : UnclearTerms.ApplyEverywhere(_overall, fixes);
        _recent = recent;
        _overall = overall;
        _window?.ShowSummary(recent, overall, _settings.SummaryRecentMinutes);
    }

    /// <summary>
    /// A correction in the user's words: Claude gets it with an immediate update that rewrites the whole
    /// summary, and keeps following it for the rest of the meeting.
    /// </summary>
    private void Suggest(string quote)
    {
        var note = TermsDialog.Suggest(_window, quote);
        if (note == null) return;
        var item = new SummaryNote(quote, note);
        _meetingNotes.Add(item);
        _pendingNotes.Add(item);
        Log.Write($"Summary correction: {note}");
        if (_busy)
        {
            _window?.ShowStatus("Correction noted: it goes with the next update");
            return;
        }
        _window?.ShowStatus("Applying your correction…");
        _ = Update(overall: true, everything: true, manual: true, final: !_inMeeting && _overall != null && _recent == null);
    }

    private void CopyMinutes()
    {
        var markdown = MinutesMarkdown();
        if (markdown == null)
        {
            _window?.ShowStatus("No minutes yet");
            return;
        }
        if (Minutes.CopyToClipboard(markdown)) _window?.ShowStatus("Minutes copied", detail: "Paste into Outlook, Teams or Word for headings and bullets, or anywhere as markdown.");
        else _window?.ShowStatus("Couldn't copy: the clipboard is busy. Try again.", error: true);
    }

    /// <summary>Shows the window and summarizes the meeting (again, if you had closed it).</summary>
    public void Show()
    {
        if (_window == null)
        {
            _window = new SummaryWindow(_settings.SummaryTopmost, _settings.SummaryWindowBounds, _settings.SummaryFontSize, _settings.SummaryFont);
            _window.FontChanged += font =>
            {
                _settings.SummaryFont = font;
                _settings.Save();
            };
            _window.FontSizeChanged += size =>
            {
                _settings.SummaryFontSize = size;
                _settings.Save();
            };
            _window.ProjectMenu = () => (_settings.Projects.Select(p => p.Name).Where(n => n.Trim().Length > 0).ToList(), _project?.Name);
            _window.ProjectPicked += PickProject;
            _window.ShowProject(_project?.Name, _projectDetected);
            _window.UpdateRequested += () => _ = Update(overall: true, everything: true, manual: true);
            _window.CopyRequested += CopyMinutes;
            _window.UnclearClicked += term => CorrectTerms([term]);
            _window.TermCorrectionRequested += term => CorrectTerms([term], selected: true);
            _window.SuggestionRequested += Suggest;
            _window.CorrectUnclearRequested += () => CorrectTerms(UnclearTerms.Find(_recent, _overall));
            _window.TopmostChanged += topmost =>
            {
                _settings.SummaryTopmost = topmost;
                _settings.Save();
            };
            _window.Hidden += () =>
            {
                SaveBounds();
                if (_active) Log.Write("Meeting summary paused for this meeting (window closed).");
                _active = false;
            };
            _window.ShowSummary(_recent, _overall, _settings.SummaryRecentMinutes);
            if (!ClaudeFound(out _)) _window.ShowStatus(NotFoundMessage, error: true);
        }
        if (!_window.IsVisible) _window.Show();
        if (_inMeeting) _active = true;
        if (_inMeeting && _window.IsVisible) _window.ShowStatus(_updates == 0 ? "Waiting for captions" : $"Updated {_lastUpdate:HH.mm}", detail: Totals());
    }

    /// <summary>You picked the meeting's project: the next update starts a conversation with its context.</summary>
    private void PickProject(string? name)
    {
        var project = name == null ? null : _settings.Projects.FirstOrDefault(p => p.Name == name);
        if (project == _project) return;
        _project = project;
        _projectDetected = false;
        _projectPicked = true;
        _window?.ShowProject(_project?.Name, false);
        Log.Write($"Meeting summary: project set to {_project?.Name ?? "none"}.");
        if (_feed.HasSentAnything && !_busy)
        {
            StopClaude();
            _ = Update(overall: true, everything: true, manual: true);
        }
    }

    private void OnTick()
    {
        if (!_active || _busy || !_settings.SummaryEnabled) return;
        var now = DateTime.Now;
        if (now < _retryAt || now - _lastUpdate < TimeSpan.FromSeconds(Math.Max(15, _settings.SummaryIntervalSeconds))) return;
        _ = Update(overall: _overall == null || now - _lastOverall >= OverallEvery, everything: false, manual: false);
    }

    /// <param name="final">The meeting has ended: the full minutes instead of the live summary.</param>
    private async Task Update(bool overall, bool everything, bool manual, bool final = false)
    {
        if (_busy) return;
        if (!ClaudeFound(out var path))
        {
            _window?.ShowStatus(NotFoundMessage, error: true);
            return;
        }
        int generation = _generation;
        _busy = true;
        _window?.SetBusy(true);
        try
        {
            var model = _settings.SummaryModel.Trim().Length > 0 ? _settings.SummaryModel.Trim() : "sonnet";
            var docs = SummaryPrompt.HasDocs(_project) ? _project!.DocsFolder.Trim() : null;
            // The summary is written in the meeting's language; until that's known, in the captions' language.
            var language = SummaryPrompt.LanguageName(_meetingLanguage());
            var key = $"{model}|{_project?.Name}|{docs}|{language}";
            if (_claude != null && (_claude.HasExited || _sessionKey != key)) StopClaude();
            if (_claude == null)
            {
                // A new conversation knows nothing yet: it gets the whole meeting so far.
                _feed.Reset();
                _claude = ClaudeSession.Start(path, model, SummaryPrompt.System(language, _project, UnclearTerms.Known(_settings, _project), _settings.MinutesInstructions), docs);
                _pendingCorrections.Clear(); // the system prompt has them all
                _pendingNotes.Clear();
                _pendingNotes.AddRange(_meetingNotes); // a new conversation hasn't heard them
                _sessionKey = key;
                Log.Write($"Meeting summary: started Claude Code ({model}{(_project != null ? $", project {_project.Name}" : "")}{(docs != null ? ", with its documentation" : "")}).");
            }

            var now = DateTime.Now;
            var captions = _feed.TakeNew(_entries, now, includeUnsettled: everything);
            _lastUpdate = now;
            if (captions.Length == 0 && !manual && !(overall && everything)) return; // nothing new: costs nothing
            if (captions.Length == 0 && !_feed.HasSentAnything)
            {
                _window?.ShowStatus("No captions yet");
                return;
            }

            // Documentation only with the whole-meeting summary (every few minutes), to keep lookups rare.
            var corrections = _pendingCorrections.ToList();
            var notes = _pendingNotes.ToList();
            var reply = await _claude.SendAsync(
                final
                    ? SummaryPrompt.FinalTurn(captions, lookupsAllowed: docs != null, corrections, notes)
                    : SummaryPrompt.Turn(captions, now, _settings.SummaryRecentMinutes, overall, lookupsAllowed: overall && docs != null, corrections, notes),
                AnswerTimeout);
            _pendingCorrections.RemoveAll(corrections.Contains);
            _pendingNotes.RemoveAll(notes.Contains);
            if (generation != _generation) return;
            if (reply.IsError) throw new InvalidOperationException(reply.Text);

            var parsed = SummaryReply.Parse(reply.Text);
            // A term the user has corrected before is fixed even if Claude still marks it unclear.
            var known = UnclearTerms.Known(_settings, _project);
            parsed = new SummaryReply(
                parsed.Recent == null ? null : UnclearTerms.Apply(parsed.Recent, known),
                parsed.Overall == null ? null : UnclearTerms.Apply(parsed.Overall, known));
            if (final)
            {
                // The minutes replace the live summary; an answer without the marker line is the minutes too.
                var minutes = parsed.Overall ?? parsed.Recent;
                parsed = new SummaryReply(null, minutes == null ? null : Minutes.DropTrailingRemarks(minutes));
                _detailed = null;
                if (parsed.Overall != null) _recent = null;
            }
            if (parsed.Recent != null) _recent = parsed.Recent;
            if (parsed.Overall != null)
            {
                _overall = parsed.Overall;
                _lastOverall = now;
            }
            _updates++;
            _totalIn += reply.InputTokens;
            _totalCached += reply.CachedTokens;
            _totalOut += reply.OutputTokens;
            _retryAt = DateTime.MinValue;
            _window?.ShowSummary(parsed.Recent, parsed.Overall, _settings.SummaryRecentMinutes, parsed.Overall != null ? now : null);
            _window?.ShowStatus($"Updated {now:HH.mm}{(reply.UsedTools ? " · checked the docs" : "")}",
                detail: $"Last update: {reply.TotalInput:N0} tokens read ({Percent(reply.CachedTokens, reply.TotalInput)} from cache), " +
                        $"{reply.OutputTokens:N0} written, {reply.Duration.TotalSeconds:0.0} s.\n{Totals()}");
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            var message = Friendly(ex.Message);
            Log.Write($"Meeting summary failed: {message}");
            _window?.ShowStatus($"Failed: {message}", error: true,
                detail: $"{message}\nTrying again in {RetryAfterError.TotalMinutes:0} minutes, or click Update.");
            _retryAt = DateTime.Now + RetryAfterError;
            StopClaude(); // the next try starts a new conversation with the whole meeting
        }
        finally
        {
            _busy = false;
            _window?.SetBusy(false);
        }
    }

    private string Totals() => _updates == 0
        ? ""
        : $"Meeting total: {_totalIn + _totalCached:N0} read ({Percent(_totalCached, _totalIn + _totalCached)} cached), {_totalOut:N0} written in {_updates} updates";

    private static string Percent(int part, int whole) => whole == 0 ? "0%" : $"{100.0 * part / whole:0}%";

    internal static string Friendly(string message) =>
        message.Contains("Not logged in", StringComparison.OrdinalIgnoreCase) || message.Contains("/login", StringComparison.OrdinalIgnoreCase)
            ? "Claude Code isn't signed in. In a terminal, run: claude auth login"
            : message.Trim().Length > 0 ? message.Trim() : "unknown error";

    private const string NotFoundMessage =
        "Claude Code wasn't found. Install it (claude.ai/code) or set its path in the settings.";

    private bool ClaudeFound(out string path)
    {
        path = ClaudeCli.Find(_settings.ClaudePath) ?? "";
        return path.Length > 0;
    }

    /// <summary>
    /// After the (detailed) minutes, the short ones in the same conversation; the window and Copy minutes
    /// show the short ones, and both are saved. If it fails, the detailed minutes are all there is.
    /// </summary>
    private async Task WriteShortMinutes(int generation)
    {
        if (_claude == null || _overall == null || _recent != null) return; // no minutes were written
        _busy = true;
        _window?.SetBusy(true);
        _window?.ShowStatus("Writing the short minutes…");
        try
        {
            var reply = await _claude.SendAsync(SummaryPrompt.ShortMinutesTurn(), AnswerTimeout);
            if (generation != _generation) return;
            if (reply.IsError) throw new InvalidOperationException(reply.Text);
            var parsed = SummaryReply.Parse(reply.Text);
            var shortMinutes = parsed.Overall ?? parsed.Recent;
            if (string.IsNullOrWhiteSpace(shortMinutes)) throw new InvalidOperationException("the answer had no minutes in it");
            _detailed = _overall;
            _overall = Minutes.DropTrailingRemarks(UnclearTerms.Apply(shortMinutes, UnclearTerms.Known(_settings, _project)));
            _totalIn += reply.InputTokens;
            _totalCached += reply.CachedTokens;
            _totalOut += reply.OutputTokens;
            _window?.ShowSummary(null, _overall, _settings.SummaryRecentMinutes, DateTime.Now);
        }
        catch (Exception ex)
        {
            Log.Write($"Short minutes weren't written: {Friendly(ex.Message)}");
        }
        finally
        {
            _busy = false;
            _window?.SetBusy(false);
        }
    }

    private void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var note = $"Written by Claude ({_settings.SummaryModel}) from the live captions; may contain mistakes.";
            File.WriteAllText(path, Minutes.SummaryFile(_title, _startedAt, _project?.Name, _overall, _recent, note, Participants()));
            var detailedPath = MeetingHistory.DetailedPathFor(path);
            if (_detailed != null)
                File.WriteAllText(detailedPath, Minutes.SummaryFile(_title, _startedAt, _project?.Name, _detailed, null, note, Participants()));
            else if (File.Exists(detailedPath)) File.Delete(detailedPath); // from an earlier summary of this meeting
            Log.Write($"Meeting summary saved: {Path.GetFileName(path)}{(_detailed != null ? " (short and detailed)" : "")}");
        }
        catch (Exception ex)
        {
            Log.Write($"Meeting summary wasn't saved: {ex.Message}");
        }
    }

    private void StopClaude()
    {
        var claude = _claude;
        _claude = null;
        if (claude == null) return;
        // Ending the process waits a moment; don't hold up the UI for it.
        Task.Run(claude.Dispose);
    }

    private void SaveBounds()
    {
        if (_window == null) return;
        _settings.SummaryWindowBounds = _window.Bounds;
        _settings.Save();
    }

    public void Dispose()
    {
        _timer.Stop();
        _generation++;
        if (_window != null)
        {
            if (_window.IsVisible) SaveBounds();
            _window.AllowClose = true;
            _window.Close();
        }
        _claude?.Dispose();
        _claude = null;
    }
}
