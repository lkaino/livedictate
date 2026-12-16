using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace TeamsCaptionsSaver.Desktop.Summary;

public static partial class Markdown
{
    /// <summary>
    /// The same page as <see cref="Render"/>, but in a read-only text box, so any part of it can be
    /// selected (to copy it, or to correct it). Unclear terms stay clickable.
    /// </summary>
    public static RichTextBox RenderSelectable(string markdown, double fontSize, SummaryTheme theme, ISet<int>? highlight = null,
        Action<string>? onUnclear = null)
    {
        var doc = new FlowDocument { PagePadding = new Thickness(0), FontSize = fontSize, TextAlignment = TextAlignment.Left };
        var blocks = Parse(markdown);
        double markerWidth = fontSize * 1.25;
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (b.Kind == MdKind.Heading)
            {
                bool section = b.Level >= 3;
                double size = section ? fontSize * 0.86 : fontSize * 1.08;
                var heading = Para(section ? b.Text.Replace("**", "") : b.Text, size, section ? theme.Muted : theme.Strong, theme, false, onUnclear);
                if (!section) heading.FontWeight = FontWeights.SemiBold;
                heading.Margin = new Thickness(0, i == 0 ? 0 : fontSize * (section ? 0.75 : 1.0), 0, fontSize * 0.2);
                doc.Blocks.Add(heading);
                continue;
            }

            bool isNew = highlight?.Contains(i) == true;
            var textBrush = isNew ? theme.New : b.Kind == MdKind.DoneTask || IsNoneYet(b.Text) ? theme.Faint : theme.Text;
            var p = Para(b.Text, fontSize, textBrush, theme, isNew, onUnclear);
            if (b.Kind == MdKind.Paragraph)
            {
                p.Margin = new Thickness(0, 0, 0, fontSize * 0.4);
                doc.Blocks.Add(p);
                continue;
            }

            var marker = b.Kind switch
            {
                MdKind.Task => "☐",
                MdKind.DoneTask => "☑",
                MdKind.Numbered => b.Marker,
                _ => b.Level == 0 ? "•" : "◦",
            };
            // A hanging indent: the marker sits in the margin, wrapped lines align with the text.
            p.Margin = new Thickness(b.Level * fontSize * 1.2 + markerWidth, 0, 0, fontSize * 0.25);
            p.TextIndent = -markerWidth;
            var markerText = new TextBlock { Text = marker, Width = markerWidth, FontSize = fontSize, Foreground = isNew ? theme.New : theme.Faint };
            var container = new InlineUIContainer(markerText) { BaselineAlignment = BaselineAlignment.Baseline };
            if (p.Inlines.FirstInline is { } first) p.Inlines.InsertBefore(first, container);
            else p.Inlines.Add(container);
            doc.Blocks.Add(p);
        }

        var box = new RichTextBox
        {
            Document = doc,
            IsReadOnly = true,
            IsDocumentEnabled = true, // unclear-term links click without Ctrl
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Foreground = theme.Text,
            FocusVisualStyle = null,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            SelectionBrush = new SolidColorBrush(Color.FromRgb(0x6E, 0x94, 0x60)),
            SelectionOpacity = 0.4,
            AutoWordSelection = false,
        };
        // The box doesn't scroll itself: pass the mouse wheel on to the page around it.
        box.PreviewMouseWheel += (sender, e) =>
        {
            if (e.Handled) return;
            e.Handled = true;
            var parent = VisualTreeHelper.GetParent(box) as UIElement;
            parent?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = UIElement.MouseWheelEvent, Source = sender });
        };
        return box;
    }

    private static Paragraph Para(string text, double size, Brush brush, SummaryTheme theme, bool isNew, Action<string>? onUnclear)
    {
        var p = new Paragraph
        {
            FontSize = size,
            Foreground = brush,
            LineHeight = size * 1.5,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            Margin = new Thickness(0),
        };
        AddInlines(p.Inlines, text, size, theme, isNew, onUnclear);
        return p;
    }

    /// <summary>The selected text of a summary box, trimmed (empty if nothing is selected).</summary>
    public static string SelectedText(RichTextBox box) => box.Selection.Text.Replace("\r", "").Trim();

    /// <summary>A short selection (a few words) is a term; a longer one is a passage.</summary>
    public static bool IsTerm(string selection) =>
        selection.Length is > 0 and <= 60 && !selection.Contains('\n') && selection.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 6;
}
