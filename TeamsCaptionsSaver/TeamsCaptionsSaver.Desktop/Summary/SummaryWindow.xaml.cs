using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// The live meeting summary as a plain dark markdown page: the last few minutes, then the meeting so far.
/// Everything else (project, font, text size, always on top) is in the right-click menu. Closing it only
/// hides it (and pauses the summary for the meeting).
/// </summary>
public partial class SummaryWindow : Window
{
    /// <summary>Good reading fonts to offer, if installed; the first is the default.</summary>
    public static readonly string[] FontChoices =
    [
        "Segoe UI Variable Text", "Segoe UI", "Sitka Text", "Calibri", "Bahnschrift", "Georgia", "Cambria",
        "Verdana", "Inter", "IBM Plex Sans", "Literata", "Source Serif 4", "Cascadia Code",
    ];

    private readonly SummaryTheme _theme = SummaryTheme.Dark;
    private string _recent = "", _overall = "";
    private HashSet<int> _recentNew = [], _overallNew = []; // blocks new since the update before
    private double _fontSize;
    private string _font;
    private string _status = "", _statusDetail = "";

    /// <summary>Set before closing for good (the app is shutting down); otherwise closing hides.</summary>
    public bool AllowClose { get; set; }

    public event Action? UpdateRequested;
    public event Action? CopyRequested;
    public event Action<string>? UnclearClicked;
    /// <summary>A selected term to correct (remembered for the project).</summary>
    public event Action<string>? TermCorrectionRequested;
    /// <summary>A correction in the user's words, about the selected text (may be empty).</summary>
    public event Action<string>? SuggestionRequested;
    private RichTextBox? _recentBox, _overallBox;
    private ContextMenu? _openMenu;
    public event Action? CorrectUnclearRequested;
    public event Action<bool>? TopmostChanged;
    public event Action<double>? FontSizeChanged;
    public event Action<string>? FontChanged;
    /// <summary>A project was picked from the menu: its name, or null for none.</summary>
    public event Action<string?>? ProjectPicked;
    public event Action? Hidden;

    /// <summary>Supplies the menu: project names, and the one the meeting has now.</summary>
    public Func<(IReadOnlyList<string> Names, string? Current)>? ProjectMenu { get; set; }

    public SummaryWindow(bool topmost, double[] bounds, double fontSize, string font)
    {
        InitializeComponent();
        _fontSize = Math.Clamp(fontSize, 11, 28);
        _font = InstalledFonts().Contains(font) ? font : FontChoices[0];
        FontFamily = Family(_font);
        Topmost = topmost;
        PlaceWindow(bounds);

        UpdateLink.MouseLeftButtonUp += (_, _) => UpdateRequested?.Invoke();
        CopyLink.MouseLeftButtonUp += (_, _) => CopyRequested?.Invoke();
        UnclearLink.MouseLeftButtonUp += (_, _) => CorrectUnclearRequested?.Invoke();
        ProjectText.MouseLeftButtonUp += (_, _) => OpenMenu(projectsOnly: true);
        MouseRightButtonUp += (_, e) =>
        {
            OpenMenu(projectsOnly: false);
            e.Handled = true;
        };
        PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.Control) return;
            Zoom(e.Delta > 0 ? 1 : -1);
            e.Handled = true;
        };
        SourceInitialized += (_, _) =>
        {
            UseDarkTitleBar(this);
            HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WatchForUserClose);
        };
        // Each time it appears, all of it is on a screen (its remembered place may not be).
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(() => WindowTheme.KeepOnScreen(this), DispatcherPriority.Loaded);
        };
        Closing += (_, e) =>
        {
            if (AllowClose) return;
            e.Cancel = true;
            if (_userClosing)
            {
                // You closed it (X, Alt+F4): it only hides.
                _userClosing = false;
                Hide();
                Hidden?.Invoke();
            }
            else
            {
                // Asked to close from outside (installer, task manager, logging off): close the app properly.
                Dispatcher.BeginInvoke(() => Application.Current.MainWindow?.Close());
            }
        };
        ShowProject(null, false);
        Redraw();
    }

    public double[] Bounds => WindowState == WindowState.Normal
        ? [Left, Top, Width, Height]
        : [RestoreBounds.Left, RestoreBounds.Top, RestoreBounds.Width, RestoreBounds.Height];

    public void ShowProject(string? name, bool detected)
    {
        ProjectText.Text = name ?? "";
        ProjectText.Visibility = name == null ? Visibility.Collapsed : Visibility.Visible;
        ProjectText.ToolTip = detected
            ? "The meeting's project, recognized from its title. Click to change it."
            : "The meeting's project. Click to change it.";
    }

    /// <summary>Shows the summary texts; null keeps what's shown (Claude didn't rewrite it this time).</summary>
    /// <summary>New lines stay green this long, then fade back to the normal colours.</summary>
    public static readonly TimeSpan HighlightFor = TimeSpan.FromSeconds(25);
    private static readonly TimeSpan FadeTime = TimeSpan.FromSeconds(2.5);

    /// <summary>The green of one section's new lines, fading out on its own timer.</summary>
    private sealed class Fade
    {
        public readonly SolidColorBrush New = new(((SolidColorBrush)SummaryTheme.Dark.New).Color);
        public readonly SolidColorBrush NewStrong = new(((SolidColorBrush)SummaryTheme.Dark.NewStrong).Color);
        public readonly System.Windows.Threading.DispatcherTimer Timer = new() { Interval = HighlightFor };
        public SummaryTheme Theme => new() { New = New, NewStrong = NewStrong };
    }

    private Fade? _recentFade, _overallFade;

    public void ShowSummary(string? recent, string? overall, int recentMinutes, DateTime? overallAt = null)
    {
        RecentHeading.Text = $"Last {recentMinutes} minutes";
        if (recent != null)
        {
            _recentNew = Markdown.Changed(_recent, recent);
            _recent = recent;
            _recentFade = StartFade(_recentFade, _recentNew.Count > 0, () => _recentNew = []);
        }
        if (overall != null)
        {
            _overallNew = Markdown.Changed(_overall, overall);
            _overall = overall;
            _overallFade = StartFade(_overallFade, _overallNew.Count > 0, () => _overallNew = []);
        }
        if (overallAt != null) OverallTime.Text = overallAt.Value.ToString("HH.mm");
        Redraw();
    }

    /// <summary>Fresh green brushes for a section that has new lines; after a while they fade to normal.</summary>
    private static Fade? StartFade(Fade? old, bool anyNew, Action done)
    {
        old?.Timer.Stop();
        if (!anyNew) return null;
        var fade = new Fade();
        fade.Timer.Tick += (_, _) =>
        {
            fade.Timer.Stop();
            var animation = new System.Windows.Media.Animation.ColorAnimation(
                ((SolidColorBrush)SummaryTheme.Dark.Text).Color, FadeTime);
            animation.Completed += (_, _) => done();
            fade.New.BeginAnimation(SolidColorBrush.ColorProperty, animation);
            fade.NewStrong.BeginAnimation(SolidColorBrush.ColorProperty,
                new System.Windows.Media.Animation.ColorAnimation(((SolidColorBrush)SummaryTheme.Dark.Strong).Color, FadeTime));
        };
        fade.Timer.Start();
        return fade;
    }

    public void Clear()
    {
        _recent = _overall = "";
        _recentNew = [];
        _overallNew = [];
        _recentFade?.Timer.Stop();
        _overallFade?.Timer.Stop();
        _recentFade = _overallFade = null;
        OverallTime.Text = "";
        Redraw();
    }

    /// <param name="status">A few words for the footer.</param>
    /// <param name="detail">More (tokens, cache) for its tooltip.</param>
    public void ShowStatus(string status, bool error = false, string detail = "")
    {
        _status = status;
        _statusDetail = detail;
        StatusText.Text = status;
        StatusText.ToolTip = detail.Length > 0 ? detail : status.Length > 40 ? status : null;
        StatusText.Foreground = error ? _theme.Error : _theme.Faint;
    }

    public void SetBusy(bool busy)
    {
        UpdateLink.Text = busy ? "Updating…" : "Update";
        UpdateLink.IsHitTestVisible = !busy;
    }

    private void Redraw()
    {
        RecentHeading.FontSize = OverallHeading.FontSize = _fontSize * 1.07;
        _recentBox = _recent.Length > 0 ? Selectable(Markdown.RenderSelectable(_recent, _fontSize * 1.04, _recentFade?.Theme ?? _theme, _recentNew, OnUnclear)) : null;
        RecentHost.Content = (object?)_recentBox ?? Placeholder("Appears after the first minute or so of captions.");
        _overallBox = _overall.Length > 0 ? Selectable(Markdown.RenderSelectable(_overall, _fontSize * 0.96, _overallFade?.Theme ?? _theme, _overallNew, OnUnclear)) : null;
        OverallHost.Content = (object?)_overallBox ?? Placeholder("Topics, decisions and actions appear here as the meeting goes on.");
        int unclear = UnclearTerms.Find(_recent, _overall).Count;
        UnclearLink.Text = unclear == 1 ? "1 unclear" : $"{unclear} unclear";
        UnclearLink.Visibility = unclear > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnUnclear(string term) => UnclearClicked?.Invoke(term);

    /// <summary>Right-click in a summary box opens the window's menu, with the selection's actions on top.</summary>
    private RichTextBox Selectable(RichTextBox box)
    {
        box.ContextMenuOpening += (_, e) =>
        {
            e.Handled = true;
            OpenMenu(projectsOnly: false);
        };
        return box;
    }

    /// <summary>The text selected in either summary box.</summary>
    private string Selection() =>
        new[] { _recentBox, _overallBox }.Select(b => b == null ? "" : Markdown.SelectedText(b)).FirstOrDefault(s => s.Length > 0) ?? "";

    private TextBlock Placeholder(string text) => new()
    {
        Text = text, FontSize = _fontSize * 0.93, Foreground = _theme.Faint, TextWrapping = TextWrapping.Wrap,
    };

    private void Zoom(int step)
    {
        var size = Math.Clamp(_fontSize + step, 11, 28);
        if (size == _fontSize) return;
        _fontSize = size;
        Redraw();
        FontSizeChanged?.Invoke(size);
    }

    // --- Right-click menu ---------------------------------------------------------------------

    private void OpenMenu(bool projectsOnly)
    {
        if (_openMenu is { IsOpen: true }) return; // a right-click in a summary box asks twice
        var menu = new ContextMenu { PlacementTarget = this };
        _openMenu = menu;
        if (projectsOnly)
        {
            menu.PlacementTarget = ProjectText;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            AddProjects(menu.Items);
            menu.IsOpen = true;
            return;
        }

        var selection = Selection();
        if (Markdown.IsTerm(selection))
        {
            var term = new MenuItem { Header = $"Correct \u201C{selection}\u201D…" };
            term.Click += (_, _) => TermCorrectionRequested?.Invoke(selection);
            menu.Items.Add(term);
        }
        var suggest = new MenuItem { Header = "Suggest a correction…" };
        suggest.Click += (_, _) => SuggestionRequested?.Invoke(selection);
        menu.Items.Add(suggest);
        if (selection.Length > 0)
        {
            var copySelection = new MenuItem { Header = "Copy", InputGestureText = "Ctrl+C" };
            copySelection.Click += (_, _) => Clipboard.SetText(selection);
            menu.Items.Add(copySelection);
        }
        menu.Items.Add(new Separator());

        var update = new MenuItem { Header = "Update now" };
        update.Click += (_, _) => UpdateRequested?.Invoke();
        menu.Items.Add(update);
        var copy = new MenuItem { Header = "Copy minutes" };
        copy.Click += (_, _) => CopyRequested?.Invoke();
        menu.Items.Add(copy);
        menu.Items.Add(new Separator());

        var project = new MenuItem { Header = "Project" };
        AddProjects(project.Items);
        menu.Items.Add(project);
        menu.Items.Add(FontMenu(menu));

        var size = new MenuItem { Header = "Text size" };
        var larger = new MenuItem { Header = "Larger    (Ctrl + wheel)", StaysOpenOnClick = true };
        larger.Click += (_, _) => Zoom(+1);
        var smaller = new MenuItem { Header = "Smaller", StaysOpenOnClick = true };
        smaller.Click += (_, _) => Zoom(-1);
        size.Items.Add(larger);
        size.Items.Add(smaller);
        menu.Items.Add(size);

        var topmost = new MenuItem { Header = "Always on top", IsChecked = Topmost };
        topmost.Click += (_, _) =>
        {
            Topmost = !Topmost;
            TopmostChanged?.Invoke(Topmost);
        };
        menu.Items.Add(topmost);
        menu.IsOpen = true;
    }

    private void AddProjects(ItemCollection items)
    {
        var (names, current) = ProjectMenu?.Invoke() ?? ([], null);
        var none = new MenuItem { Header = "No project", IsChecked = current == null };
        none.Click += (_, _) => ProjectPicked?.Invoke(null);
        items.Add(none);
        foreach (var name in names)
        {
            var item = new MenuItem { Header = name, IsChecked = name == current };
            item.Click += (_, _) => ProjectPicked?.Invoke(name);
            items.Add(item);
        }
        if (names.Count == 0)
            items.Add(new MenuItem { Header = "Add projects in Settings > Projects…", IsEnabled = false });
    }

    /// <summary>
    /// Fonts, each shown in itself. Pointing at one previews it in the summary; clicking keeps it, and
    /// closing the menu without clicking goes back to the font you had.
    /// </summary>
    private MenuItem FontMenu(ContextMenu menu)
    {
        var fonts = new MenuItem { Header = "Font" };
        var installed = InstalledFonts();
        var chosen = _font;
        foreach (var name in FontChoices.Where(installed.Contains))
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = name, FontFamily = Family(name), FontSize = 14 },
                IsChecked = name == _font,
            };
            item.MouseEnter += (_, _) => FontFamily = Family(name);
            item.Click += (_, _) =>
            {
                chosen = _font = name;
                FontFamily = Family(name);
                FontChanged?.Invoke(name);
            };
            fonts.Items.Add(item);
        }
        fonts.SubmenuClosed += (_, _) => FontFamily = Family(chosen);
        menu.Closed += (_, _) => FontFamily = Family(chosen);
        return fonts;
    }

    private static HashSet<string> InstalledFonts() =>
        Fonts.SystemFontFamilies.Select(f => f.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);

    private static FontFamily Family(string name) => new($"{name}, Segoe UI");

    // --- Window -------------------------------------------------------------------------------

    private void PlaceWindow(double[] b)
    {
        WindowStartupLocation = WindowStartupLocation.Manual;
        bool onScreen = b.Length == 4 && b[2] >= MinWidth && b[3] >= MinHeight &&
                        b[0] + 100 > SystemParameters.VirtualScreenLeft &&
                        b[1] + 50 > SystemParameters.VirtualScreenTop &&
                        b[0] + 100 < SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth &&
                        b[1] + 50 < SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight;
        if (onScreen)
        {
            (Left, Top, Width, Height) = (b[0], b[1], b[2], b[3]);
            return;
        }
        var area = SystemParameters.WorkArea;
        Height = Math.Min(Height, area.Height - 80);
        Left = area.Right - Width - 24;
        Top = area.Top + 40;
    }

    private bool _userClosing;

    /// <summary>
    /// The X button and Alt+F4 send SC_CLOSE before WM_CLOSE; a close from another program (taskkill)
    /// sends only WM_CLOSE. That's how <see cref="Closing"/> tells them apart.
    /// </summary>
    private IntPtr WatchForUserClose(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_SYSCOMMAND = 0x0112, SC_CLOSE = 0xF060;
        if (msg == WM_SYSCOMMAND && (wParam.ToInt64() & 0xFFF0) == SC_CLOSE) _userClosing = true;
        return IntPtr.Zero;
    }

    /// <summary>A dark title bar the color of the page; see <see cref="WindowTheme.UseDarkTitleBar"/>.</summary>
    internal static void UseDarkTitleBar(Window window) => WindowTheme.UseDarkTitleBar(window);
}
