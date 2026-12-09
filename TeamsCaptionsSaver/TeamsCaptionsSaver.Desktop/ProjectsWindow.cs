using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Microsoft.Win32;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop;

/// <summary>
/// Edits the projects meetings are matched to: a name, title keywords, a documentation folder Claude may
/// read, and notes for Claude (people, terms).
/// </summary>
public static class ProjectsWindow
{
    public sealed class Row : System.ComponentModel.INotifyPropertyChanged
    {
        private string _docs = "";
        public string Name { get; set; } = "";
        public string Keywords { get; set; } = "";
        public string Notes { get; set; } = "";

        public string DocsFolder
        {
            get => _docs;
            set
            {
                _docs = value;
                PropertyChanged?.Invoke(this, new(nameof(DocsFolder)));
            }
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        internal Project ToProject() => new()
        {
            Name = Name.Trim(),
            Keywords = SplitKeywords(Keywords),
            DocsFolder = DocsFolder.Trim(),
            Notes = Notes.Trim(),
        };
    }

    internal static List<string> SplitKeywords(string text) =>
        text.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <param name="meetingTitle">The current meeting's title, to show which project it matches.</param>
    /// <returns>True if the projects were changed (and saved into <paramref name="projects"/>).</returns>
    public static bool Show(Window owner, List<Project> projects, string? meetingTitle)
    {
        var rows = new ObservableCollection<Row>(projects.Select(p => new Row
        {
            Name = p.Name, Keywords = string.Join(", ", p.Keywords), DocsFolder = p.DocsFolder, Notes = p.Notes,
        }));

        var grid = new DataGrid
        {
            ItemsSource = rows,
            AutoGenerateColumns = false,
            CanUserAddRows = false,
            CanUserDeleteRows = true,
            HeadersVisibility = DataGridHeadersVisibility.Column,
            SelectionMode = DataGridSelectionMode.Single,
            Height = 280,
            Margin = new Thickness(0, 8, 0, 8),
        };
        DataGridTextColumn Column(string header, string path, DataGridLength width, bool wrap = false)
        {
            var column = new DataGridTextColumn
            {
                Header = header,
                Binding = new Binding(path) { UpdateSourceTrigger = UpdateSourceTrigger.LostFocus },
                Width = width,
            };
            if (wrap)
            {
                column.ElementStyle = new Style(typeof(TextBlock)) { Setters = { new Setter(TextBlock.TextWrappingProperty, TextWrapping.Wrap) } };
                column.EditingElementStyle = new Style(typeof(TextBox))
                {
                    Setters = { new Setter(TextBox.TextWrappingProperty, TextWrapping.Wrap), new Setter(TextBox.AcceptsReturnProperty, true) },
                };
            }
            return column;
        }
        grid.Columns.Add(Column("Project", nameof(Row.Name), new DataGridLength(120)));
        grid.Columns.Add(Column("Title keywords (comma separated)", nameof(Row.Keywords), new DataGridLength(170)));
        grid.Columns.Add(Column("Documentation folder", nameof(Row.DocsFolder), new DataGridLength(200)));
        grid.Columns.Add(Column("Notes for Claude (people, terms)", nameof(Row.Notes), new DataGridLength(1, DataGridLengthUnitType.Star), wrap: true));

        var match = new TextBlock { Foreground = System.Windows.Media.Brushes.Gray, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap };
        void ShowMatch()
        {
            if (string.IsNullOrWhiteSpace(meetingTitle)) return;
            var detected = Project.Detect(meetingTitle, rows.Select(r => r.ToProject()));
            match.Text = detected == null
                ? $"The current meeting \"{meetingTitle}\" matches no project."
                : $"The current meeting \"{meetingTitle}\" matches {detected.Name}.";
        }
        grid.CellEditEnding += (_, _) => grid.Dispatcher.BeginInvoke(ShowMatch);
        ShowMatch();

        var add = new Button { Content = "Add project", Padding = new Thickness(10, 3, 10, 3) };
        var remove = new Button { Content = "Remove", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        var browse = new Button { Content = "Documentation folder…", Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(6, 0, 0, 0) };
        var save = new Button { Content = "Save", IsDefault = true, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Padding = new Thickness(10, 3, 10, 3), Margin = new Thickness(8, 0, 0, 0) };
        var buttons = new DockPanel { LastChildFill = false };
        var left = new StackPanel { Orientation = Orientation.Horizontal };
        left.Children.Add(add);
        left.Children.Add(remove);
        left.Children.Add(browse);
        DockPanel.SetDock(left, Dock.Left);
        buttons.Children.Add(left);
        var right = new StackPanel { Orientation = Orientation.Horizontal };
        right.Children.Add(save);
        right.Children.Add(cancel);
        DockPanel.SetDock(right, Dock.Right);
        buttons.Children.Add(right);

        var panel = new StackPanel { Margin = new Thickness(14) };
        panel.Children.Add(new TextBlock
        {
            Text = "A meeting belongs to the project whose keyword (or name) is in its title, e.g. \"ESPS\" matches " +
                   "\"ESPS daily\". The meeting summary then uses the project's notes, and Claude may check facts " +
                   "in its documentation folder (read only, now and then). You can also pick the project in the summary window.",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(grid);
        panel.Children.Add(match);
        panel.Children.Add(buttons);

        var window = new Window
        {
            Title = "Projects",
            Owner = owner,
            Content = panel,
            Width = 860,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        add.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            var row = new Row { Name = "New project" };
            rows.Add(row);
            grid.SelectedItem = row;
            grid.CurrentCell = new DataGridCellInfo(row, grid.Columns[0]);
            grid.BeginEdit();
        };
        remove.Click += (_, _) =>
        {
            if (grid.SelectedItem is Row row) rows.Remove(row);
            ShowMatch();
        };
        browse.Click += (_, _) =>
        {
            if (grid.SelectedItem is not Row row)
            {
                MessageBox.Show(window, "Select a project first.", "Projects");
                return;
            }
            var dialog = new OpenFolderDialog { Title = $"Documentation for {row.Name}" };
            if (row.DocsFolder.Length > 0) dialog.InitialDirectory = row.DocsFolder;
            if (dialog.ShowDialog(window) == true) row.DocsFolder = dialog.FolderName;
        };
        save.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
            window.DialogResult = true;
        };
        if (window.ShowDialog() != true) return false;

        projects.Clear();
        projects.AddRange(rows.Select(r => r.ToProject()).Where(p => p.Name.Length > 0));
        return true;
    }
}
