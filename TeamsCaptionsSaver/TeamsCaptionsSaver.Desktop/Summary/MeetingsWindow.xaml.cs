using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// The saved meetings, newest first, and the summary of the one selected. A meeting without a summary
/// can be summarized from its transcript.
/// </summary>
public partial class MeetingsWindow : Window
{
    private static MeetingsWindow? _open;

    private readonly AppSettings _settings;
    private readonly HashSet<string> _summarizing = new(StringComparer.OrdinalIgnoreCase); // transcript paths
    private List<MeetingRow> _rows = [];
    private ICollectionView? _view;
    private MeetingRow? _shown;
    private SavedSummary? _summary;

    /// <summary>Opens the window, or brings it to the front and refreshes the list if it's open already.</summary>
    internal static void Show(Window? owner, AppSettings settings)
    {
        if (_open != null)
        {
            if (_open.WindowState == WindowState.Minimized) _open.WindowState = WindowState.Normal;
            _open.Activate();
            _open.Load();
            return;
        }
        _open = new MeetingsWindow(settings);
        if (owner is { IsVisible: true })
        {
            _open.Left = owner.Left + 40;
            _open.Top = owner.Top + 40;
        }
        else _open.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        _open.Closed += (_, _) => _open = null;
        ((Window)_open).Show();
        _open.Load();
    }

    private MeetingsWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;
        SourceInitialized += (_, _) => SummaryWindow.UseDarkTitleBar(this);
        SummaryHost.FontFamily = new FontFamily($"{settings.SummaryFont}, Segoe UI");

        SearchBox.TextChanged += (_, _) => _view?.Refresh();
        MeetingList.SelectionChanged += (_, _) => ShowMeeting(MeetingList.SelectedItem as MeetingRow);
        CopyLink.MouseLeftButtonUp += (_, _) => CopyMinutes();
        SummarizeLink.MouseLeftButtonUp += (_, _) => Summarize();
        SummarizeButton.MouseLeftButtonUp += (_, _) => Summarize();
        SummarizeButton.MouseEnter += (_, _) => SummarizeButton.Background = new SolidColorBrush(Color.FromRgb(0x2C, 0x2C, 0x2C));
        SummarizeButton.MouseLeave += (_, _) => SummarizeButton.Background = new SolidColorBrush(Color.FromRgb(0x23, 0x23, 0x23));
        TranscriptLink.MouseLeftButtonUp += (_, _) => OpenTranscript();
        FolderLink.MouseLeftButtonUp += (_, _) => ShowInFolder();
        ProjectLink.MouseLeftButtonUp += (_, _) => ShowProjectMenu();
        UnclearLink.MouseLeftButtonUp += (_, _) => CorrectTerms(UnclearTerms.Find(_summary?.Body));
        ShortLink.MouseLeftButtonUp += (_, _) => ShowVersion(detailed: false);
        DetailedLink.MouseLeftButtonUp += (_, _) => ShowVersion(detailed: true);
        PreviewKeyDown += OnKey;
        ShowMeeting(null);
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.Text.Length > 0)
        {
            SearchBox.Text = "";
            e.Handled = true;
        }
        else if (e.Key == Key.Down && SearchBox.IsKeyboardFocused && MeetingList.Items.Count > 0)
        {
            MeetingList.SelectedIndex = Math.Max(0, MeetingList.SelectedIndex);
            (MeetingList.ItemContainerGenerator.ContainerFromIndex(MeetingList.SelectedIndex) as UIElement)?.Focus();
            e.Handled = true;
        }
    }

    /// <summary>Reads the transcripts folder again (in the background), keeping the selection.</summary>
    private async void Load()
    {
        var folder = _settings.OutputFolder;
        CountText.Text = "Looking for meetings…";
        var selected = (MeetingList.SelectedItem as MeetingRow)?.Meeting.TranscriptPath;
        var rows = await Task.Run(() => MeetingHistory.Find(folder).Select(m => new MeetingRow(m, DateTime.Today)).ToList());
        _rows = rows;
        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(MeetingRow.Group)));
        _view.Filter = o => Matches((MeetingRow)o, SearchBox.Text);
        MeetingList.ItemsSource = _view;
        ShowCount();
        MeetingList.SelectedItem = rows.FirstOrDefault(r => r.Meeting.TranscriptPath == selected) ?? rows.FirstOrDefault();
        if (MeetingList.SelectedItem != null) MeetingList.ScrollIntoView(MeetingList.SelectedItem);
    }

    private void ShowCount() => CountText.Text = _rows.Count switch
    {
        0 => $"No saved meetings in {_settings.OutputFolder}",
        1 => "1 meeting",
        _ => $"{_rows.Count} meetings · {_rows.Count(r => r.HasSummary)} summarized",
    };

    /// <summary>Every word of the search in the title, the date or the summary.</summary>
    internal static bool Matches(MeetingRow row, string search) =>
        search.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => row.SearchText.Contains(word, StringComparison.CurrentCultureIgnoreCase));

    private void ShowMeeting(MeetingRow? row)
    {
        _shown = row;
        _summary = null;
        SummaryHost.Content = null;
        NoteText.Text = "";
        StatusText.Text = "";
        StatusText.Foreground = (Brush)FindResource("Faint");
        Actions.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        if (row == null)
        {
            TitleText.Text = "";
            InfoText.Text = "";
            ProjectLink.Text = "";
            EmptyPanel.Visibility = Visibility.Collapsed;
            return;
        }

        var m = row.Meeting;
        TitleText.Text = m.Title;
        var info = new List<string> { m.StartedAt.ToString("dddd d MMMM yyyy, HH:mm", CultureInfo.InvariantCulture) };
        if (m.Duration is { } d) info.Add(Length(d));
        if (m.Speakers > 0) info.Add(m.Speakers == 1 ? "1 speaker" : $"{m.Speakers} speakers");
        InfoText.ToolTip = m.Speakers > 0 ? string.Join(", ", m.Participants) : null;

        if (m.HasSummary)
        {
            try
            {
                _summary = MeetingHistory.ParseSummaryFile(File.ReadAllText(ShownPath(m)));
            }
            catch (IOException ex)
            {
                StatusText.Text = $"Couldn't read the summary: {ex.Message}";
            }
        }
        InfoText.Text = string.Join("  ·  ", info);
        ShowProject(m);
        bool both = m.HasSummary && m.HasDetailed;
        VersionPanel.Visibility = both ? Visibility.Visible : Visibility.Collapsed;
        bool detailedShown = both && _settings.MinutesShowDetailed;
        foreach (var (link, active) in new[] { (ShortLink, !detailedShown), (DetailedLink, detailedShown) })
        {
            link.Foreground = active ? ActiveVersion : InactiveVersion;
            link.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
        }

        bool busy = _summarizing.Contains(m.TranscriptPath);
        if (_summary is { Body.Length: > 0 })
        {
            var box = Markdown.RenderSelectable(_summary.Body, _settings.SummaryFontSize, SummaryTheme.Dark,
                onUnclear: term => CorrectTerms([term]));
            box.ContextMenuOpening += (_, e) =>
            {
                e.Handled = true;
                ShowSelectionMenu(box);
            };
            SummaryHost.Content = box;
            NoteText.Text = _summary.Note ?? "";
            EmptyPanel.Visibility = Visibility.Collapsed;
        }
        else
        {
            EmptyPanel.Visibility = Visibility.Visible;
            EmptyText.Text = busy ? "Summarizing…" : "No summary yet.";
            SummarizeButton.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            var model = _settings.SummaryModel.Trim().Length > 0 ? _settings.SummaryModel.Trim() : "sonnet";
            CostText.Text = busy
                ? "Claude Code is reading the transcript. You can look at other meetings meanwhile."
                : $"Reads the transcript ({m.Turns:N0} turns) with the local Claude Code ({model}); takes about a minute.";
        }
        CopyLink.Visibility = _summary is { Body.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        int unclear = UnclearTerms.Find(_summary?.Body).Count;
        UnclearLink.Text = unclear == 1 ? "Correct 1 unclear term" : $"Correct {unclear} unclear terms";
        UnclearLink.Visibility = unclear > 0 ? Visibility.Visible : Visibility.Collapsed;
        SummarizeLink.Visibility = _summary is { Body.Length: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        SummarizeLink.IsEnabled = !busy;
        SummarizeLink.Text = busy ? "Summarizing…" : "Summarize again";
        Scroller.ScrollToTop();
    }

    private static readonly Brush ActiveVersion = Frozen(0xE6, 0xE6, 0xE6), InactiveVersion = Frozen(0x7A, 0x7A, 0x7A);

    private static SolidColorBrush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>The summary file shown: the detailed minutes if chosen and there are any, else the short ones.</summary>
    private string ShownPath(PastMeeting m) => _settings.MinutesShowDetailed && m.HasDetailed ? m.DetailedPath : m.SummaryPath;

    /// <summary>Every summary file of the meeting (short, and detailed if there is one).</summary>
    private static IEnumerable<string> SummaryFiles(PastMeeting m) =>
        new[] { m.SummaryPath, m.DetailedPath }.Where(File.Exists);

    private void ShowVersion(bool detailed)
    {
        if (_settings.MinutesShowDetailed == detailed) return;
        _settings.MinutesShowDetailed = detailed;
        _settings.Save();
        if (_shown is { } row) ShowMeeting(row);
    }

    /// <summary>"Project ESPS · from the title · with documentation ▾"</summary>
    private void ShowProject(PastMeeting m)
    {
        var project = MeetingHistory.ProjectFor(m, _settings, out bool chosen);
        var parts = new List<string> { project != null ? $"Project {project.Name}" : "No project" };
        if (project != null && !chosen) parts.Add("from the title");
        if (SummaryPrompt.HasDocs(project)) parts.Add("with documentation");
        ProjectLink.Text = string.Join("  ·  ", parts) + "  ▾";
    }

    private void ShowProjectMenu()
    {
        if (_shown is not { } row) return;
        var m = row.Meeting;
        var current = MeetingHistory.ProjectFor(m, _settings, out bool chosen);
        var detected = Project.Detect(m.Title, _settings.Projects);
        var menu = new ContextMenu { PlacementTarget = ProjectLink, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        MenuItem Item(string header, bool isChecked, Action click)
        {
            var item = new MenuItem { Header = header, IsChecked = isChecked };
            item.Click += (_, _) => click();
            menu.Items.Add(item);
            return item;
        }

        Item(detected != null ? $"From the title ({detected.Name})" : "From the title (none matches)", !chosen, () => SetProject(m, null));
        if (_settings.Projects.Count > 0) menu.Items.Add(new Separator());
        foreach (var p in _settings.Projects)
            Item(p.Name, chosen && current == p, () => SetProject(m, p.Name));
        Item("No project", chosen && current == null, () => SetProject(m, ""));
        menu.Items.Add(new Separator());
        Item("Edit projects…", false, () =>
        {
            if (!ProjectsWindow.Show(this, _settings.Projects, m.Title)) return;
            _settings.Save();
            Log.Write($"Projects edited ({_settings.Projects.Count}).");
            ShowMeeting(_shown);
        });
        menu.IsOpen = true;
    }

    /// <param name="name">A project, "" for none, or null to go by the title.</param>
    private void SetProject(PastMeeting m, string? name)
    {
        var before = MeetingHistory.ProjectFor(m, _settings, out _);
        if (name == null) _settings.MeetingProjects.Remove(m.Key);
        else _settings.MeetingProjects[m.Key] = name;
        _settings.Save();
        var after = MeetingHistory.ProjectFor(m, _settings, out _);
        if (_shown?.Meeting != m) return;
        ShowProject(m);
        if (after != before && _summary is { Body.Length: > 0 })
            StatusText.Text = "Summarize again to use the project's notes and documentation";
    }

    private async void Summarize()
    {
        if (_shown is not { } row || !_summarizing.Add(row.Meeting.TranscriptPath)) return;
        ShowMeeting(row);
        string? error = null;
        try
        {
            var project = MeetingHistory.ProjectFor(row.Meeting, _settings, out _);
            await TranscriptSummarizer.SummarizeAsync(_settings, row.Meeting, project);
            row.SummaryChanged();
            ShowCount();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Write($"Summarizing {Path.GetFileName(row.Meeting.TranscriptPath)} failed: {ex.Message}");
        }
        finally
        {
            _summarizing.Remove(row.Meeting.TranscriptPath);
        }
        if (_shown != row) return;
        ShowMeeting(row);
        if (error != null)
        {
            StatusText.Text = $"Failed: {error}";
            StatusText.ToolTip = error;
            StatusText.Foreground = SummaryTheme.Dark.Error;
        }
        else StatusText.Text = "Summary saved next to the transcript";
    }

    /// <summary>
    /// Asks what the unclear terms mean, remembers the answers for the meeting's project and fixes them in
    /// the saved summary.
    /// </summary>
    private void CorrectTerms(IReadOnlyList<string> heard, bool selected = false)
    {
        if (_shown is not { } row || heard.Count == 0) return;
        var project = MeetingHistory.ProjectFor(row.Meeting, _settings, out _);
        var fixes = TermsDialog.Ask(this, heard, UnclearTerms.WhereFor(project),
            selected ? "What should this say? It's corrected wherever it appears in the summary:" : null,
            MeetingHistory.LoadAudio(row.Meeting.TranscriptPath));
        if (fixes is not { Count: > 0 }) return;
        UnclearTerms.Remember(UnclearTerms.ListFor(_settings, project), fixes);
        _settings.Save();
        Log.Write($"Corrected {fixes.Count} term(s) for {UnclearTerms.WhereFor(project)}: " +
                  string.Join(", ", fixes.Select(f => $"{f.Heard} -> {f.Correct}")));
        try
        {
            foreach (var path in SummaryFiles(row.Meeting))
                File.WriteAllText(path, UnclearTerms.ApplyEverywhere(File.ReadAllText(path), fixes));
            row.SummaryChanged();
        }
        catch (IOException ex)
        {
            StatusText.Text = $"Remembered, but the summary file couldn't be updated: {ex.Message}";
            return;
        }
        ShowMeeting(row);
        StatusText.Text = fixes.Count == 1 ? "Term corrected" : $"{fixes.Count} terms corrected";
    }

    /// <summary>Right-click in the summary: correct the selected term, suggest a correction, copy.</summary>
    private void ShowSelectionMenu(System.Windows.Controls.RichTextBox box)
    {
        var selection = Markdown.SelectedText(box);
        var menu = new ContextMenu { PlacementTarget = box };
        if (Markdown.IsTerm(selection))
        {
            var term = new MenuItem { Header = $"Correct \u201C{selection}\u201D…" };
            term.Click += (_, _) => CorrectTerms([selection], selected: true);
            menu.Items.Add(term);
        }
        var suggest = new MenuItem { Header = "Suggest a correction…", IsEnabled = _shown != null && !_summarizing.Contains(_shown.Meeting.TranscriptPath) };
        suggest.Click += (_, _) => Suggest(selection);
        menu.Items.Add(suggest);
        if (selection.Length > 0)
        {
            menu.Items.Add(new Separator());
            var copy = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
            copy.Click += (_, _) => Clipboard.SetText(selection);
            menu.Items.Add(copy);
        }
        menu.IsOpen = true;
    }

    /// <summary>A correction in the user's words: Claude rewrites the saved summary with it.</summary>
    private async void Suggest(string quote)
    {
        if (_shown is not { } row || _summary is not { Body.Length: > 0 } summary) return;
        var note = TermsDialog.Suggest(this, quote);
        if (note == null || !_summarizing.Add(row.Meeting.TranscriptPath)) return;
        StatusText.Foreground = (Brush)FindResource("Faint");
        StatusText.Text = "Applying your correction…";
        SummarizeLink.IsEnabled = false;
        string? error = null;
        try
        {
            // The short and the detailed minutes both get the correction, at the same time.
            var item = new SummaryNote(quote, note);
            var participants = row.Meeting.Participants.Count > 0 ? row.Meeting.Participants : null;
            await Task.WhenAll(SummaryFiles(row.Meeting).ToList().Select(async path =>
            {
                var saved = MeetingHistory.ParseSummaryFile(await File.ReadAllTextAsync(path));
                if (saved.Body.Length == 0) return;
                var revised = await SummaryReviser.ReviseAsync(_settings, saved.Body, item);
                var noteLine = saved.Note?.Contains("Corrected by the user", StringComparison.Ordinal) == true
                    ? saved.Note
                    : (saved.Note ?? "Written by Claude; may contain mistakes.").TrimEnd('.') + ". Corrected by the user.";
                await File.WriteAllTextAsync(path,
                    Minutes.SummaryFile(row.Meeting.Title, row.Meeting.StartedAt, saved.Project, revised, null, noteLine, participants));
            }));
            row.SummaryChanged();
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Write($"Correcting the summary failed: {ex.Message}");
        }
        finally
        {
            _summarizing.Remove(row.Meeting.TranscriptPath);
        }
        if (_shown != row) return;
        ShowMeeting(row);
        if (error != null)
        {
            StatusText.Text = $"Couldn't apply the correction: {error}";
            StatusText.Foreground = SummaryTheme.Dark.Error;
        }
        else StatusText.Text = "Correction applied";
    }

    private void CopyMinutes()
    {
        if (_shown is not { } row || _summary is not { Body.Length: > 0 } summary) return;
        var participants = row.Meeting.Participants.Count > 0 ? row.Meeting.Participants : null;
        var markdown = Minutes.Markdown(row.Meeting.Title, row.Meeting.StartedAt, summary.Project, summary.Body, participants);
        StatusText.Text = Minutes.CopyToClipboard(markdown) ? "Minutes copied" : "Couldn't copy: the clipboard is busy. Try again.";
    }

    private void OpenTranscript()
    {
        if (_shown is not { } row) return;
        var json = row.Meeting.TranscriptPath;
        var path = new[] { ".md", ".txt" }.Select(ext => Path.ChangeExtension(json, ext)).FirstOrDefault(File.Exists) ?? json;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Couldn't open the transcript: {ex.Message}";
        }
    }

    private void ShowInFolder()
    {
        if (_shown is not { } row) return;
        var path = row.HasSummary ? row.Meeting.SummaryPath : row.Meeting.TranscriptPath;
        Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    internal static string Length(TimeSpan d) =>
        d.TotalMinutes < 1 ? "under a minute"
        : d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min"
        : $"{(int)Math.Round(d.TotalMinutes)} min";
}

/// <summary>A meeting in the list.</summary>
internal sealed class MeetingRow : INotifyPropertyChanged
{
    public MeetingRow(PastMeeting meeting, DateTime today)
    {
        Meeting = meeting;
        HasSummary = meeting.HasSummary;
        var start = meeting.StartedAt;
        var line = start.ToString("ddd d MMM · HH:mm", CultureInfo.InvariantCulture);
        if (meeting.Duration is { } d) line += " · " + MeetingsWindow.Length(d);
        Line = line;
        Group = GroupOf(start.Date, today);
        SearchText = $"{meeting.Title} {start:yyyy-MM-dd} {start.ToString("dddd d MMMM", CultureInfo.InvariantCulture)} {SummaryText()}";
    }

    public PastMeeting Meeting { get; }
    public string Title => Meeting.Title;
    public string Line { get; }
    public string Group { get; }
    public bool HasSummary { get; private set; }
    public Visibility SummaryDot => HasSummary ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>The title, the date and the summary's text, for the search.</summary>
    public string SearchText { get; private set; }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void SummaryChanged()
    {
        HasSummary = Meeting.HasSummary;
        SearchText = $"{Meeting.Title} {Meeting.StartedAt:yyyy-MM-dd} {SummaryText()}";
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SummaryDot)));
    }

    private string SummaryText()
    {
        try
        {
            return File.Exists(Meeting.SummaryPath) ? File.ReadAllText(Meeting.SummaryPath) : "";
        }
        catch (IOException)
        {
            return "";
        }
    }

    /// <summary>"Today", "Yesterday", "This week", then the month: "November 2026".</summary>
    internal static string GroupOf(DateTime day, DateTime today)
    {
        if (day >= today) return "Today";
        if (day == today.AddDays(-1)) return "Yesterday";
        if (day > today.AddDays(-7)) return "This week";
        return day.ToString("MMMM yyyy", CultureInfo.InvariantCulture);
    }
}
