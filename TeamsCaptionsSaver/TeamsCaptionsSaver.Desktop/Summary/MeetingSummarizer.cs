using System.IO;
using System.Text;
using System.Windows.Threading;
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
    private bool _inMeeting;
    private bool _active; // summarizing this meeting (on, and the window not closed)
    private bool _busy;
    private DateTime _lastUpdate = DateTime.MinValue;
    private DateTime _lastOverall = DateTime.MinValue;
    private DateTime _retryAt = DateTime.MinValue;
    private string? _recent, _overall;
    private string _title = "";
    private Project? _project;
    private bool _projectDetected;
    private string? _sessionKey; // what the Claude conversation was started with: model, project
    private int _generation; // bumped per meeting, so a late answer from the last one is dropped
    private int _totalIn, _totalCached, _totalOut, _updates;

    public MeetingSummarizer(AppSettings settings, Func<string?> meetingLanguage)
    {
        _settings = settings;
        _meetingLanguage = meetingLanguage;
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
        _project = Project.Detect(title, _settings.Projects);
        _projectDetected = _project != null;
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
    /// then the Claude conversation ends.
    /// </summary>
    public async void MeetingEnded(string? savePath)
    {
        _inMeeting = false;
        if (!_active) return;
        _active = false;
        int generation = _generation;
        // Wait for an update that's under way, then the final one.
        while (_busy) await Task.Delay(500);
        if (generation != _generation) return;
        if (_feed.HasSentAnything || _entries.Count > 0) await Update(overall: true, everything: true, manual: false);
        if (generation != _generation) return;
        StopClaude();
        _window?.ShowStatus("Meeting ended", detail: Totals());
        if (savePath != null && (_overall != null || _recent != null)) Save(savePath);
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

    private async Task Update(bool overall, bool everything, bool manual)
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
                _claude = ClaudeSession.Start(path, model, SummaryPrompt.System(language, _project), docs);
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
            var reply = await _claude.SendAsync(
                SummaryPrompt.Turn(captions, now, _settings.SummaryRecentMinutes, overall, lookupsAllowed: overall && docs != null),
                AnswerTimeout);
            if (generation != _generation) return;
            if (reply.IsError) throw new InvalidOperationException(reply.Text);

            var parsed = SummaryReply.Parse(reply.Text);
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

    private static string Friendly(string message) =>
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

    private void Save(string path)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"# Summary: {_title}").AppendLine();
            if (_project != null) sb.AppendLine($"Project: {_project.Name}").AppendLine();
            if (_overall != null) sb.AppendLine("## The meeting").AppendLine().AppendLine(_overall).AppendLine();
            if (_recent != null) sb.AppendLine("## The last minutes").AppendLine().AppendLine(_recent).AppendLine();
            sb.AppendLine($"_Written by Claude ({_settings.SummaryModel}) from the live captions; may contain mistakes._");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, sb.ToString());
            Log.Write($"Meeting summary saved: {Path.GetFileName(path)}");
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
