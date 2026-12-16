using System.Windows;
using System.Windows.Controls;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Asks which language a meeting is in. Not modal and doesn't take the focus, so it never gets in the
/// way of typing in the meeting; it stays on top until answered. While it waits, <see cref="Update"/>
/// keeps the list of people current as they join.
/// </summary>
public sealed class LanguageDialog
{
    private readonly Window _window;
    private readonly TextBlock _who;
    private readonly TextBlock _note;
    private bool _closing;

    /// <param name="onDone">Called with the chosen language, or null for "Not now" / closed.</param>
    public LanguageDialog(IReadOnlyList<string> newPeople, IReadOnlyList<string> everyone, string? suggested,
        IEnumerable<string> choices, Action<string?> onDone)
    {
        var box = new ComboBox
        {
            IsEditable = true,
            ItemsSource = choices.ToList(),
            Text = suggested ?? "",
            Margin = new Thickness(0, 12, 0, 10),
            ToolTip = "Type any language exactly as Teams lists it under Meeting spoken language.",
        };
        var ok = new Button { Content = "Use this language", IsDefault = true }.Styled("PrimaryButton");
        var later = new Button { Content = "Not now", IsCancel = true };
        var buttons = WindowTheme.ButtonRow(ok, later);
        buttons.Margin = new Thickness(0, 18, 0, 0);

        _who = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        _note = new TextBlock().Styled("CaptionText");

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        panel.Children.Add(new TextBlock { Text = "Which language is this meeting in?", FontSize = 15 }.Styled("HeadingText"));
        panel.Children.Add(_who);
        panel.Children.Add(box);
        panel.Children.Add(_note);
        panel.Children.Add(new TextBlock
        {
            Text = "You're asked once per meeting: your answer also covers people who join later. " +
                   "\"Not now\" asks nothing more this meeting and remembers nothing.",
            Margin = new Thickness(0, 6, 0, 0),
        }.Styled("CaptionText"));
        panel.Children.Add(buttons);

        _window = new Window
        {
            Title = "Caption language - Teams Captions Saver",
            Content = panel,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Topmost = true,
            ShowActivated = false,
        };
        Update(newPeople, everyone);

        string? answer = null;
        ok.Click += (_, _) =>
        {
            if (box.Text.Trim().Length == 0) return;
            answer = box.Text.Trim();
            _window.Close();
        };
        later.Click += (_, _) => _window.Close();
        _window.Closed += (_, _) => onDone(_closing ? null : answer);
        _window.Show();
    }

    /// <summary>Shows who is new and who the answer will be remembered for, as people join.</summary>
    public void Update(IReadOnlyList<string> newPeople, IReadOnlyList<string> everyone)
    {
        _who.Text = newPeople.Count > 0
            ? $"New to Teams Captions Saver: {Names(newPeople)}."
            : "The people here don't share a language the app knows of.";
        _note.Text = $"The live captions switch to it, and it's remembered for everyone here " +
                     $"({Names(everyone)}), so their next meetings pick it automatically.";
    }

    /// <summary>Closes it without an answer (the meeting ended).</summary>
    public void Close()
    {
        _closing = true;
        _window.Close();
    }

    private static string Names(IReadOnlyList<string> names) =>
        names.Count <= 6 ? string.Join(", ", names) : $"{string.Join(", ", names.Take(5))} and {names.Count - 5} others";
}
