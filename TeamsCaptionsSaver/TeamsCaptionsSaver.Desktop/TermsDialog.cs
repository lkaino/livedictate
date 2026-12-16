using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.IO;
using System.Windows.Input;
using System.Windows.Threading;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Models;
using TeamsCaptionsSaver.Desktop.Summary;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Corrects terms Claude couldn't make out from the captions, and edits the remembered corrections.
/// </summary>
public static class TermsDialog
{
    /// <summary>
    /// Asks what was meant by each unclear term. Returns the ones the user filled in (empty ones are
    /// left out), or null if cancelled.
    /// </summary>
    /// <param name="where">Where the corrections are remembered, e.g. "the project ESPS".</param>
    /// <param name="intro">The line above the terms; by default it says Claude couldn't make them out.</param>
    /// <param name="audio">The meeting's captions and recording: each term lists where it was said, to listen to.</param>
    public static List<TermFix>? Ask(Window? owner, IReadOnlyList<string> heard, string where, string? intro = null,
        MeetingAudio? audio = null)
    {
        if (heard.Count == 0) return [];
        var boxes = new List<(string Heard, TextBox Box)>();
        var listener = audio is { HasAudio: true } ? new Listener() : null;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Auto), MaxWidth = 240 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int i = 0; i < heard.Count; i++)
        {
            int row = grid.RowDefinitions.Count;
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var label = new TextBlock
            {
                Text = heard[i], VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, i == 0 ? 0 : 14, 0, 0), ToolTip = "As the captions had it",
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "WarningBrush");
            var box = new TextBox { Tag = "What was meant", Margin = new Thickness(0, i == 0 ? 0 : 14, 0, 0) };
            Grid.SetRow(label, row);
            Grid.SetRow(box, row);
            Grid.SetColumn(box, 2);
            grid.Children.Add(label);
            grid.Children.Add(box);
            boxes.Add((heard[i], box));

            if (listener != null)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var places = listener.Places(audio!.Find(heard[i]));
                Grid.SetRow(places, row + 1);
                Grid.SetColumnSpan(places, 3);
                grid.Children.Add(places);
            }
        }

        intro ??= heard.Count == 1
            ? "Claude couldn't make this out from the captions. Write what was meant:"
            : "Claude couldn't make these out from the captions. Write what was meant (leave a box empty to skip it):";
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 84 }.Styled("PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        panel.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) });
        panel.Children.Add(new ScrollViewer { Content = grid, MaxHeight = listener != null ? 420 : 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        if (listener != null) panel.Children.Add(listener.Bar);
        else if (audio != null)
            panel.Children.Add(new TextBlock { Text = "No audio was recorded in this meeting, so there's nothing to listen to.", Margin = new Thickness(0, 12, 0, 0) }.Styled("CaptionText"));
        panel.Children.Add(new TextBlock
        {
            Text = $"Remembered for {where}: the summary is fixed now, and Claude gets the correct form in later summaries.",
            Margin = new Thickness(0, 14, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        }.Styled("CaptionText"));
        var buttons = WindowTheme.ButtonRow(save, cancel);
        buttons.Margin = new Thickness(0, 18, 0, 0);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = heard.Count == 1 ? "Correct a term" : "Correct unclear terms",
            Owner = owner,
            Content = panel,
            Width = listener != null ? 640 : 520,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
        };
        save.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => Keyboard.Focus(boxes[0].Box);
        window.Closed += (_, _) => listener?.Dispose();
        if (window.ShowDialog() != true) return null;
        return boxes.Where(b => b.Box.Text.Trim().Length > 0)
            .Select(b => new TermFix { Heard = b.Heard, Correct = b.Box.Text.Trim() }).ToList();
    }

    /// <summary>
    /// Asks for a correction to the summary in the user's own words ("Toni proposed this, not Jori").
    /// Returns it, or null if cancelled.
    /// </summary>
    /// <param name="quote">The selected part of the summary the correction is about (may be empty).</param>
    public static string? Suggest(Window? owner, string quote)
    {
        var box = new TextBox
        {
            Tag = "What's wrong, and what should it say?",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 84,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var save = new Button { Content = "Correct", IsDefault = true, MinWidth = 84 }.Styled("PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        if (quote.Length > 0)
        {
            panel.Children.Add(new TextBlock { Text = "About this part of the summary:", Margin = new Thickness(0, 0, 0, 6) }.Styled("CaptionText"));
            var quoted = new TextBlock
            {
                Text = quote.Length > 400 ? quote[..400] + "…" : quote,
                TextWrapping = TextWrapping.Wrap,
                FontStyle = FontStyles.Italic,
            };
            panel.Children.Add(new Border { Child = quoted, Margin = new Thickness(0, 0, 0, 14) }.Styled("CardBorder"));
        }
        panel.Children.Add(new TextBlock
        {
            Text = "Write the correction as you'd tell a colleague, e.g. \"Toni proposed this, not Jori\" or \"this was decided: we drop option 2\".",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = "Claude rewrites the summary with it. It applies to this meeting only; for a misheard word, use Correct this term instead, which is remembered for the project.",
            Margin = new Thickness(0, 12, 0, 0),
        }.Styled("CaptionText"));
        var buttons = WindowTheme.ButtonRow(save, cancel);
        buttons.Margin = new Thickness(0, 18, 0, 0);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = "Suggest a correction",
            Owner = owner,
            Content = panel,
            Width = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
        };
        save.IsDefault = false; // Enter makes a new line in the box; Ctrl+Enter or the button sends
        save.Click += (_, _) => window.DialogResult = true;
        box.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
            {
                window.DialogResult = true;
                e.Handled = true;
            }
        };
        box.TextChanged += (_, _) => save.IsEnabled = box.Text.Trim().Length > 0;
        save.IsEnabled = false;
        window.Loaded += (_, _) => Keyboard.Focus(box);
        return window.ShowDialog() == true && box.Text.Trim().Length > 0 ? box.Text.Trim() : null;
    }

    /// <summary>
    /// The places a term was said (a play button each, shortest clip first) and one player for them all,
    /// with a scrubber to find the spot in the clip.
    /// </summary>
    private sealed class Listener : IDisposable
    {
        private const int MaxPlaces = 12;
        private const string PlayIcon = "\uE768", PauseIcon = "\uE769"; // Segoe Fluent Icons
        private readonly ClipPlayer _player = new();
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(80) };
        private readonly Button _playPause = new Button { Content = PlayIcon, Width = 32, Height = 28, ToolTip = "Play / pause" }.Styled("IconButton");
        private readonly Slider _slider = new() { Minimum = 0, Maximum = 1, VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title = new TextBlock { Text = "Click play next to a place to listen", TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap }.Styled("CaptionText");
        private readonly TextBlock _time = new TextBlock { Text = "", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0), MinWidth = 76, TextAlignment = TextAlignment.Right }.Styled("CaptionText");
        private Button? _current;
        private bool _moving; // the timer is moving the slider, not the user

        public Border Bar { get; }

        public Listener()
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var middle = new StackPanel { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            middle.Children.Add(_title);
            middle.Children.Add(_slider);
            Grid.SetColumn(middle, 1);
            Grid.SetColumn(_time, 2);
            row.Children.Add(_playPause);
            row.Children.Add(middle);
            row.Children.Add(_time);
            Bar = new Border { Child = row, Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(8, 6, 12, 6) }.Styled("CardBorder");
            _playPause.IsEnabled = false;
            _slider.IsEnabled = false;

            _playPause.Click += (_, _) =>
            {
                if (_player.IsPlaying) _player.Pause();
                else _player.Play();
            };
            _slider.ValueChanged += (_, _) =>
            {
                if (_moving || !_player.IsLoaded) return;
                _player.Position = TimeSpan.FromSeconds(_slider.Value);
                ShowTime();
            };
            _player.StateChanged += () =>
            {
                _playPause.Content = _player.IsPlaying ? PauseIcon : PlayIcon;
                if (_player.IsPlaying) _timer.Start();
                else
                {
                    _timer.Stop();
                    Follow();
                }
            };
            _timer.Tick += (_, _) => Follow();
        }

        /// <summary>The list of places for one term, to go under it.</summary>
        public FrameworkElement Places(List<TermClip> clips)
        {
            var list = new StackPanel { Margin = new Thickness(0, 6, 0, 0) };
            if (clips.Count == 0)
            {
                list.Children.Add(new TextBlock { Text = "Not found in the captions as written here.", Margin = new Thickness(2, 0, 0, 0) }.Styled("CaptionText"));
                return list;
            }
            foreach (var clip in clips.Take(MaxPlaces))
            {
                var line = new Grid { Margin = new Thickness(0, 1, 0, 1) };
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var play = new Button { Content = PlayIcon, Width = 28, Height = 24, FontSize = 11, ToolTip = "Listen" }.Styled("IconButton");
                var length = new TextBlock { Text = clip.LengthText, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), ToolTip = "Length of the clip" };
                length.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                var when = new TextBlock
                {
                    Text = $"{clip.At:HH:mm:ss} · {Short(clip.Speaker)}", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
                    TextWrapping = TextWrapping.NoWrap,
                }.Styled("CaptionText");
                var said = new TextBlock
                {
                    Text = clip.Caption, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
                    TextWrapping = TextWrapping.NoWrap, ToolTip = clip.Caption,
                }.Styled("CaptionText");
                Grid.SetColumn(length, 1);
                Grid.SetColumn(when, 2);
                Grid.SetColumn(said, 3);
                line.Children.Add(play);
                line.Children.Add(length);
                line.Children.Add(when);
                line.Children.Add(said);
                play.Click += async (_, _) => await Load(play, clip);
                list.Children.Add(line);
            }
            if (clips.Count > MaxPlaces)
                list.Children.Add(new TextBlock { Text = $"and {clips.Count - MaxPlaces} more (the longest clips) not shown", Margin = new Thickness(2, 2, 0, 0) }.Styled("CaptionText"));
            return list;
        }

        private static string Short(string speaker) => speaker.Trim().Length > 0 ? speaker.Trim().Split(' ')[0] : "?";

        private async Task Load(Button play, TermClip clip)
        {
            if (_current != null) _current.ClearValue(Control.ForegroundProperty);
            _current = play;
            play.SetResourceReference(Control.ForegroundProperty, "AccentBrush");
            _title.Text = $"{clip.Speaker}, {clip.At:HH:mm:ss}: loading…";
            _playPause.IsEnabled = _slider.IsEnabled = false;
            try
            {
                if (!await _player.LoadAsync(clip.AudioPath, clip.From, clip.Length))
                {
                    if (_current == play) _title.Text = $"{clip.Speaker}, {clip.At:HH:mm:ss}: no audio there";
                    return;
                }
            }
            catch (Exception ex)
            {
                _title.Text = $"Couldn't play it: {ex.Message}";
                Log.Write($"Playing {Path.GetFileName(clip.AudioPath)} at {clip.From} failed: {ex.Message}");
                return;
            }
            _title.Text = $"{clip.Speaker}, {clip.At:HH:mm:ss}";
            _moving = true;
            _slider.Maximum = Math.Max(0.1, _player.Length.TotalSeconds);
            _slider.Value = 0;
            _moving = false;
            _playPause.IsEnabled = _slider.IsEnabled = true;
            ShowTime();
        }

        /// <summary>Moves the scrubber with the playback, unless you're dragging it.</summary>
        private void Follow()
        {
            if (!_player.IsLoaded) return;
            if (!_slider.IsMouseCaptureWithin)
            {
                _moving = true;
                _slider.Value = Math.Min(_slider.Maximum, _player.Position.TotalSeconds);
                _moving = false;
            }
            ShowTime();
        }

        private void ShowTime() =>
            _time.Text = $"{_player.Position:m\\:ss} / {_player.Length:m\\:ss}";

        public void Dispose()
        {
            _timer.Stop();
            _player.Dispose();
        }
    }

    public sealed class Row
    {
        public string Heard { get; set; } = "";
        public string Correct { get; set; } = "";
    }

    /// <summary>Edits a list of remembered corrections in place. Returns true if saved.</summary>
    public static bool Edit(Window? owner, List<TermFix> terms, string title, string intro)
    {
        var rows = new ObservableCollection<Row>(terms.Select(t => new Row { Heard = t.Heard, Correct = t.Correct }));
        var grid = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserAddRows = true,
            CanUserDeleteRows = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Single,
            Height = 280,
        };
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Captions have", Binding = new Binding(nameof(Row.Heard)), Width = new DataGridLength(1, DataGridLengthUnitType.Star),
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Meant", Binding = new Binding(nameof(Row.Correct)), Width = new DataGridLength(1, DataGridLengthUnitType.Star),
        });

        var remove = new Button { Content = "Remove" };
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 84 }.Styled("PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };
        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 18, 0, 0) };
        var left = WindowTheme.ButtonRow(HorizontalAlignment.Left, remove);
        DockPanel.SetDock(left, Dock.Left);
        buttons.Children.Add(left);
        var right = WindowTheme.ButtonRow(save, cancel);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        panel.Children.Add(new TextBlock { Text = intro, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 14) }.Styled("CaptionText"));
        panel.Children.Add(new Border { Child = grid, Padding = new Thickness(4, 2, 4, 4) }.Styled("CardBorder"));
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = title,
            Owner = owner,
            Content = panel,
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = false,
        };
        remove.Click += (_, _) =>
        {
            if (grid.SelectedItem is Row row) rows.Remove(row);
        };
        save.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            window.DialogResult = true;
        };
        if (window.ShowDialog() != true) return false;
        terms.Clear();
        terms.AddRange(rows.Where(r => r.Heard.Trim().Length > 0 && r.Correct.Trim().Length > 0)
            .Select(r => new TermFix { Heard = r.Heard.Trim(), Correct = r.Correct.Trim() }));
        return true;
    }
}
