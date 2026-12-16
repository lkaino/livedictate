using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Capture;
using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Summary;
using TeamsCaptionsSaver.Desktop.Transcript;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// The app's settings, in four pages. Every change is written into the <see cref="AppSettings"/> at once
/// and reported through the <c>applied</c> callback, which saves and applies them; Done only closes.
/// </summary>
public partial class SettingsWindow : Window
{
    internal static readonly int[] PeriodicSaveChoices = [0, 1, 2, 5, 10];
    internal static readonly string[] SummaryModels = ["haiku", "sonnet", "opus"];
    internal static readonly int[] SummaryRecentChoices = [2, 3, 5, 10];
    internal static readonly int[] SummaryIntervalChoices = [30, 60, 120, 300];
    internal static readonly int[] AudioPartChoices = [5, 10, 15, 30, 60];
    internal static readonly (int Channels, int Kbps, string Label)[] AudioQualityChoices =
    [
        (2, 48, "Stereo: me left, others right · 48 kbps (~21 MB/h)"),
        (2, 64, "Stereo: me left, others right · 64 kbps (~29 MB/h)"),
        (1, 24, "Mono, everyone mixed · 24 kbps (~11 MB/h)"),
        (1, 16, "Mono, everyone mixed · 16 kbps (~7 MB/h)"),
    ];

    private readonly AppSettings _settings;
    private readonly Action _applied;
    private readonly Action<Window> _editParticipantLanguages;
    private readonly Action<Window> _editProjects;
    private readonly ScrollViewer[] _pages;
    private readonly DispatcherTimer _levelTimer = new() { Interval = TimeSpan.FromMilliseconds(80) };
    private AudioLevelMonitor? _levelMonitor; // runs while the Audio page is shown
    private bool _loading;

    /// <param name="settings">The settings to show and change (changed in place).</param>
    /// <param name="applied">Called after every change: saves the settings and applies them to the app.</param>
    /// <param name="editParticipantLanguages">Opens the participant languages editor, owned by the given window.</param>
    /// <param name="editProjects">Opens the projects editor, owned by the given window.</param>
    public SettingsWindow(AppSettings settings, Action applied, Action<Window> editParticipantLanguages,
        Action<Window> editProjects)
    {
        _settings = settings;
        _applied = applied;
        _editParticipantLanguages = editParticipantLanguages;
        _editProjects = editProjects;
        InitializeComponent();
        _pages = [SavingPage, CaptionsPage, AudioPage, SummariesPage];
        _levelTimer.Tick += (_, _) => UpdateDeviceLevels();
        KeyDown += OnKeyDown;
        IsVisibleChanged += (_, _) => UpdateDeviceLevelsRunning();
        Closed += (_, _) => StopDeviceLevels();
        LoadSettings();
        Nav.SelectedIndex = 0;
    }

    /// <summary>Shows a page: 0 Saving, 1 Captions, 2 Audio, 3 Summaries.</summary>
    public int Page
    {
        get => Nav.SelectedIndex;
        set => Nav.SelectedIndex = value;
    }

    private void LoadSettings()
    {
        // Setting a combo box's selection raises SelectionChanged, which would save half-loaded settings.
        _loading = true;
        FolderBox.Text = _settings.OutputFolder;
        PatternBox.Text = _settings.FilenamePattern;
        SubfolderBox.Text = _settings.SubfolderPattern;
        AutoSaveBox.IsChecked = _settings.AutoSaveOnMeetingEnd;
        AutoEnableBox.IsChecked = _settings.AutoEnableCaptions;
        AutoScrollBox.IsChecked = _settings.AutoScroll;
        AutoLanguageBox.IsChecked = _settings.AutoCaptionLanguage;
        PreferredLanguageBox.ItemsSource = SpokenLanguage.Choices;
        PreferredLanguageBox.Text = _settings.PreferredCaptionLanguage;
        SummaryEnabledBox.IsChecked = _settings.SummaryEnabled;
        SummaryModelBox.ItemsSource = SummaryModels;
        SummaryModelBox.Text = _settings.SummaryModel;
        SummaryRecentBox.ItemsSource = SummaryRecentChoices.Select(m => $"{m} min").ToList();
        SummaryRecentBox.SelectedIndex = NearestIndex(SummaryRecentChoices, _settings.SummaryRecentMinutes);
        SummaryIntervalBox.ItemsSource = SummaryIntervalChoices.Select(s => s < 60 ? $"{s} s" : $"{s / 60} min").ToList();
        SummaryIntervalBox.SelectedIndex = NearestIndex(SummaryIntervalChoices, _settings.SummaryIntervalSeconds);
        MinutesLengthBox.ItemsSource = SummaryPrompt.MinutesLengths;
        MinutesLengthBox.SelectedIndex = Math.Max(0, Array.FindIndex(SummaryPrompt.MinutesLengths,
            l => string.Equals(l, _settings.MinutesLength, StringComparison.OrdinalIgnoreCase)));
        MinutesInstructionsBox.Text = _settings.MinutesInstructions;

        foreach (var (ext, label) in TranscriptExporter.Formats)
        {
            var box = new CheckBox
            {
                Content = ext.ToUpperInvariant(),
                ToolTip = label,
                Tag = ext,
                Margin = new Thickness(0, 4, 14, 4),
                IsChecked = _settings.AutoSaveFormats.Contains(ext, StringComparer.OrdinalIgnoreCase),
            };
            box.Click += OnSettingChanged;
            FormatsPanel.Children.Add(box);
        }

        PeriodicSaveBox.ItemsSource = PeriodicSaveChoices.Select(m => m switch
        {
            0 => "Only at the end",
            1 => "Every minute",
            _ => $"Every {m} minutes",
        }).ToList();
        PeriodicSaveBox.SelectedIndex = NearestIndex(PeriodicSaveChoices, _settings.PeriodicSaveMinutes);

        RecordAudioBox.IsChecked = _settings.RecordAudio;
        AudioQualityBox.ItemsSource = AudioQualityChoices.Select(q => q.Label).ToList();
        int quality = Array.FindIndex(AudioQualityChoices,
            q => q.Channels == _settings.AudioChannels && q.Kbps == _settings.AudioBitrateKbps);
        AudioQualityBox.SelectedIndex = quality >= 0 ? quality : 0;
        AudioPartBox.ItemsSource = AudioPartChoices.Select(m => $"{m} min").ToList();
        AudioPartBox.SelectedIndex = NearestIndex(AudioPartChoices, _settings.AudioPartMinutes);
        LoadDeviceLists();

        _loading = false;
        UpdateExample();
    }

    internal static int NearestIndex(int[] choices, int value) =>
        Array.IndexOf(choices, choices.MinBy(c => Math.Abs(c - value)));

    /// <summary>Fills the device lists, keeping the saved choice even if that device is unplugged right now.</summary>
    private void LoadDeviceLists()
    {
        static void Fill(ComboBox box, List<AudioDeviceOption> options, string selectedId)
        {
            if (options.All(o => o.Id != selectedId))
                options.Add(new AudioDeviceOption(selectedId, "(not connected) saved device"));
            box.ItemsSource = options;
            box.SelectedItem = options.First(o => o.Id == selectedId);
        }

        bool wasLoading = _loading;
        _loading = true;
        Fill(MicrophoneBox, AudioDevices.MicrophoneOptions(), _settings.MicrophoneDevice);
        Fill(OutputBox, AudioDevices.OutputOptions(), _settings.OutputDevice);
        _loading = wasLoading;
    }

    private void OnDevicesDropDownOpened(object? sender, EventArgs e) => LoadDeviceLists();

    // --- Applying changes ---------------------------------------------------------------------

    private void OnSettingChanged(object sender, RoutedEventArgs e) => Apply();

    /// <summary>Writes every control into the settings, then lets the app save and apply them.</summary>
    private void Apply()
    {
        if (_loading) return;
        if (!string.IsNullOrWhiteSpace(FolderBox.Text)) _settings.OutputFolder = FolderBox.Text.Trim();
        if (!string.IsNullOrWhiteSpace(PatternBox.Text)) _settings.FilenamePattern = PatternBox.Text.Trim();
        _settings.SubfolderPattern = SubfolderBox.Text.Trim(); // empty = everything in the main folder
        _settings.AutoSaveOnMeetingEnd = AutoSaveBox.IsChecked == true;
        _settings.AutoEnableCaptions = AutoEnableBox.IsChecked == true;
        _settings.AutoScroll = AutoScrollBox.IsChecked == true;
        _settings.AutoCaptionLanguage = AutoLanguageBox.IsChecked == true;
        // A picked item arrives before the text box shows it; typing clears the selection.
        _settings.PreferredCaptionLanguage = ((PreferredLanguageBox.SelectedItem as string) ?? PreferredLanguageBox.Text).Trim();
        _settings.AutoSaveFormats = FormatsPanel.Children.OfType<CheckBox>()
            .Where(b => b.IsChecked == true).Select(b => (string)b.Tag).ToList();
        _settings.SummaryEnabled = SummaryEnabledBox.IsChecked == true;
        var model = ((SummaryModelBox.SelectedItem as string) ?? SummaryModelBox.Text).Trim();
        if (model.Length > 0) _settings.SummaryModel = model;
        if (SummaryRecentBox.SelectedIndex >= 0) _settings.SummaryRecentMinutes = SummaryRecentChoices[SummaryRecentBox.SelectedIndex];
        if (SummaryIntervalBox.SelectedIndex >= 0) _settings.SummaryIntervalSeconds = SummaryIntervalChoices[SummaryIntervalBox.SelectedIndex];
        if (MinutesLengthBox.SelectedIndex >= 0) _settings.MinutesLength = SummaryPrompt.MinutesLengths[MinutesLengthBox.SelectedIndex];
        _settings.MinutesInstructions = MinutesInstructionsBox.Text.Trim();
        if (PeriodicSaveBox.SelectedIndex >= 0) _settings.PeriodicSaveMinutes = PeriodicSaveChoices[PeriodicSaveBox.SelectedIndex];
        _settings.RecordAudio = RecordAudioBox.IsChecked == true;
        if (AudioQualityBox.SelectedIndex >= 0)
            (_settings.AudioChannels, _settings.AudioBitrateKbps, _) = AudioQualityChoices[AudioQualityBox.SelectedIndex];
        if (AudioPartBox.SelectedIndex >= 0) _settings.AudioPartMinutes = AudioPartChoices[AudioPartBox.SelectedIndex];
        if (MicrophoneBox.SelectedItem is AudioDeviceOption mic) _settings.MicrophoneDevice = mic.Id;
        if (OutputBox.SelectedItem is AudioDeviceOption output) _settings.OutputDevice = output.Id;
        _applied();
    }

    private void OnPatternTextChanged(object sender, TextChangedEventArgs e) => UpdateExample();

    /// <summary>Shows where a meeting called "Weekly sync" starting now would be saved with the patterns typed.</summary>
    private void UpdateExample()
    {
        if (_loading || ExamplePath == null) return;
        try
        {
            var session = new TranscriptSession(name => name) { Title = "Weekly sync" };
            var folder = FolderBox.Text.Trim().Length > 0 ? FolderBox.Text.Trim() : _settings.OutputFolder;
            var pattern = PatternBox.Text.Trim().Length > 0 ? PatternBox.Text.Trim() : _settings.FilenamePattern;
            var ext = FormatsPanel.Children.OfType<CheckBox>().FirstOrDefault(b => b.IsChecked == true)?.Tag as string ?? "txt";
            ExamplePath.Text = Path.Combine(folder, TranscriptExporter.BuildSubfolder(SubfolderBox.Text.Trim(), session),
                $"{TranscriptExporter.BuildFileName(pattern, session)}.{ext}");
        }
        catch (Exception)
        {
            ExamplePath.Text = "(not a valid path)";
        }
    }

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = _settings.OutputFolder };
        if (dialog.ShowDialog(this) != true) return;
        FolderBox.Text = dialog.FolderName;
        Apply();
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        Apply();
        try
        {
            Directory.CreateDirectory(_settings.OutputFolder);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_settings.OutputFolder}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Log.Write($"Couldn't open the save folder: {ex.Message}");
        }
    }

    private void OnParticipantLanguagesClick(object sender, RoutedEventArgs e) => _editParticipantLanguages(this);

    private void OnProjectsClick(object sender, RoutedEventArgs e) => _editProjects(this);

    private void OnTermsClick(object sender, RoutedEventArgs e)
    {
        if (!TermsDialog.Edit(this, _settings.Terms, "Corrected terms",
                "Terms speech recognition gets wrong, for meetings without a project; Claude gets them in every " +
                "meeting. Each project has its own list (Projects > Corrected terms…). Click an unclear term in a " +
                "summary to add one."))
            return;
        _applied();
    }

    // --- Pages and closing --------------------------------------------------------------------

    private void OnNavChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_pages == null) return; // during InitializeComponent
        if (Nav.SelectedIndex < 0)
        {
            Nav.SelectedIndex = e.RemovedItems.Count > 0 ? Nav.Items.IndexOf(e.RemovedItems[0]) : 0;
            return;
        }
        for (int i = 0; i < _pages.Length; i++)
            _pages[i].Visibility = i == Nav.SelectedIndex ? Visibility.Visible : Visibility.Collapsed;
        _pages[Nav.SelectedIndex].ScrollToTop();

        UpdateDeviceLevelsRunning();
    }

    /// <summary>The level bars only run while the Audio page is on screen: the monitor opens every microphone.</summary>
    private void UpdateDeviceLevelsRunning()
    {
        if (IsVisible && Nav.SelectedIndex >= 0 && _pages[Nav.SelectedIndex] == AudioPage) StartDeviceLevels();
        else StopDeviceLevels();
    }

    private void OnDoneClick(object sender, RoutedEventArgs e) => Close();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        // An open drop-down handles Esc itself (closing the list), so this is only Esc on the window.
        if (e.Key != Key.Escape || e.Handled) return;
        e.Handled = true;
        Close();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        // A text box still being edited hasn't lost the focus yet.
        Apply();
    }

    // --- Device level bars --------------------------------------------------------------------

    private void StartDeviceLevels()
    {
        _levelMonitor ??= new AudioLevelMonitor();
        _levelTimer.Start();
    }

    private void StopDeviceLevels()
    {
        _levelTimer.Stop();
        _levelMonitor?.Dispose();
        _levelMonitor = null;
        foreach (var option in DeviceOptions(MicrophoneBox).Concat(DeviceOptions(OutputBox))) option.Level = 0;
    }

    private void UpdateDeviceLevels()
    {
        if (_levelMonitor?.Levels is not { } levels) return;
        foreach (var (box, output) in new[] { (MicrophoneBox, false), (OutputBox, true) })
            foreach (var option in DeviceOptions(box))
            {
                var peak = levels.GetValueOrDefault(AudioLevelMonitor.Key(output, option.Id));
                // Jump up at once, fall back gently, so short sounds are still visible.
                option.Level = Math.Max(MeterLevel(peak), option.Level - 0.05);
            }
    }

    private static IEnumerable<AudioDeviceOption> DeviceOptions(ComboBox box) =>
        box.ItemsSource as IEnumerable<AudioDeviceOption> ?? [];

    /// <summary>Peak amplitude to bar length on a decibel scale: -60 dB or quieter is empty, 0 dB full.</summary>
    internal static double MeterLevel(float peak) =>
        peak <= 0.001f ? 0 : Math.Clamp((20 * Math.Log10(peak) + 60) / 60, 0, 1);
}
