using System.Windows;
using System.Windows.Controls;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>Small prompt for renaming (aliasing) a speaker.</summary>
public static class RenameDialog
{
    /// <returns>The new name, "" to clear the alias, or null if cancelled.</returns>
    public static string? Ask(Window owner, string originalName, string currentName)
    {
        var box = new TextBox { Text = currentName, Margin = new Thickness(0, 10, 0, 6) };
        var ok = new Button { Content = "Rename", IsDefault = true, MinWidth = 84 }.Styled("PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        panel.Children.Add(new TextBlock
        {
            Text = $"Show \"{originalName}\" as",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock { Text = "Leave it empty to show the original name again.", Margin = new Thickness(0, 0, 0, 18) }
            .Styled("CaptionText"));
        panel.Children.Add(WindowTheme.ButtonRow(ok, cancel));

        var window = new Window
        {
            Title = "Rename speaker",
            Owner = owner,
            Content = panel,
            Width = 400,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        ok.Click += (_, _) => window.DialogResult = true;
        window.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };

        return window.ShowDialog() == true ? box.Text.Trim() : null;
    }
}
