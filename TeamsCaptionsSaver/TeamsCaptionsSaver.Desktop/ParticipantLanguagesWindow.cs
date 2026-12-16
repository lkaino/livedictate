using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Shows the languages stored for each participant and lets you correct them: search, edit a person's
/// languages (separated by ";"), add a language to everyone selected, or remove people.
/// </summary>
public static class ParticipantLanguagesWindow
{
    /// <summary>Separator between languages; not "," because Teams names contain commas ("Chinese (Simplified, China)").</summary>
    private const string Separator = "; ";

    public sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        private string _languages = "";
        public string Person { get; init; } = "";
        public string Here { get; init; } = "";

        public string Languages
        {
            get => _languages;
            set
            {
                _languages = value;
                PropertyChanged?.Invoke(this, new(nameof(Languages)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        public List<string> LanguageList() =>
            Languages.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>True when a row matches the search: any word in the person's name or languages.</summary>
    internal static bool Matches(Row row, string search) =>
        search.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
            row.Person.Contains(word, StringComparison.OrdinalIgnoreCase) ||
            row.Languages.Contains(word, StringComparison.OrdinalIgnoreCase));

    /// <param name="present">People in the current meeting, marked in the list and shown first.</param>
    /// <returns>True if the stored languages were changed (and saved into <paramref name="languages"/>).</returns>
    /// <param name="choices">Languages to offer for "Add to selected".</param>
    public static bool Show(Window owner, Dictionary<string, List<string>> languages, IReadOnlyCollection<string> present,
        IEnumerable<string> choices)
    {
        var here = present.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rows = new ObservableCollection<Row>(languages
            .Select(p => new Row
            {
                Person = p.Key,
                Languages = string.Join(Separator, p.Value),
                Here = here.Contains(p.Key) ? "✓" : "",
            })
            .OrderBy(r => r.Here.Length == 0)
            .ThenBy(r => r.Person, StringComparer.OrdinalIgnoreCase));

        var view = CollectionViewSource.GetDefaultView(rows);
        var search = new TextBox
        {
            Tag = "Search people or languages", // the theme shows Tag as the placeholder
            Margin = new Thickness(0, 14, 0, 0),
            ToolTip = "Search by name or language, e.g. \"jori\" or \"finnish\". Several words must all match.",
        };
        var shown = new TextBlock { Margin = new Thickness(2, 6, 0, 0), Visibility = Visibility.Collapsed }.Styled("FaintText");
        void Refilter()
        {
            view.Filter = search.Text.Trim().Length == 0 ? null : o => Matches((Row)o, search.Text);
            int count = view.Cast<object>().Count();
            shown.Text = search.Text.Trim().Length == 0 ? "" : $"Showing {count} of {rows.Count}";
            shown.Visibility = shown.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        search.TextChanged += (_, _) => Refilter();

        var grid = new DataGrid
        {
            ItemsSource = view,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Extended,
            Height = 320,
        };
        grid.Columns.Add(new DataGridTextColumn { Header = "Person", Binding = new Binding(nameof(Row.Person)), IsReadOnly = true, Width = new DataGridLength(180) });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "In this meeting", Binding = new Binding(nameof(Row.Here)), IsReadOnly = true, Width = DataGridLength.Auto,
        });
        grid.Columns.Add(new DataGridTextColumn
        {
            Header = "Languages (double-click to edit, separate with ;)",
            Binding = new Binding(nameof(Row.Languages)) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
            Width = new DataGridLength(1, DataGridLengthUnitType.Star),
        });

        var addBox = new ComboBox { IsEditable = true, Width = 180, ItemsSource = choices.ToList(), ToolTip = "A language to add to everyone selected" };
        var add = new Button { Content = "Add to selected" };
        var remove = new Button { Content = "Remove selected" };
        var save = new Button { Content = "Save", IsDefault = true, MinWidth = 84 }.Styled("PrimaryButton");
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 84 };
        var buttons = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 18, 0, 0) };
        var left = WindowTheme.ButtonRow(HorizontalAlignment.Left, remove, addBox, add);
        DockPanel.SetDock(left, Dock.Left);
        buttons.Children.Add(left);
        var right = WindowTheme.ButtonRow(save, cancel);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);

        var panel = new StackPanel { Margin = WindowTheme.DialogPadding };
        panel.Children.Add(new TextBlock
        {
            Text = rows.Count == 0
                ? "No languages stored yet. They're added when you answer the caption language question in a meeting."
                : $"{rows.Count} people. The caption language is chosen from what everyone in a meeting knows. " +
                  "Remove a person to be asked about them again.",
        }.Styled("CaptionText"));
        panel.Children.Add(search);
        panel.Children.Add(shown);
        panel.Children.Add(new Border { Child = grid, Padding = new Thickness(4, 2, 4, 4), Margin = new Thickness(0, 8, 0, 0) }.Styled("CardBorder"));
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = "Participant languages",
            Owner = owner,
            Content = panel,
            Width = 720,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        remove.Click += (_, _) =>
        {
            foreach (var row in grid.SelectedItems.Cast<Row>().ToList()) rows.Remove(row);
            Refilter();
        };
        add.Click += (_, _) =>
        {
            var language = ((addBox.SelectedItem as string) ?? addBox.Text).Trim();
            if (language.Length == 0) return;
            grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            foreach (var row in grid.SelectedItems.Cast<Row>())
            {
                var list = row.LanguageList();
                if (list.Contains(language, StringComparer.OrdinalIgnoreCase)) continue;
                list.Add(language);
                row.Languages = string.Join(Separator, list);
            }
        };
        window.Loaded += (_, _) => search.Focus();
        save.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            window.DialogResult = true;
        };
        if (window.ShowDialog() != true) return false;

        var edited = rows.ToDictionary(r => r.Person, r => r.LanguageList(), StringComparer.OrdinalIgnoreCase);
        foreach (var person in edited.Where(p => p.Value.Count == 0).Select(p => p.Key).ToList()) edited.Remove(person);

        bool changed = edited.Count != languages.Count ||
                       edited.Any(p => !languages.TryGetValue(p.Key, out var old) || !old.SequenceEqual(p.Value));
        if (!changed) return false;
        languages.Clear();
        foreach (var (person, langs) in edited) languages[person] = langs;
        return true;
    }
}
