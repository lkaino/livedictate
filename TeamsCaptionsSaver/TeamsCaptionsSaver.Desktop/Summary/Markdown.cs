using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>The few kinds of markdown block a summary uses.</summary>
public enum MdKind { Heading, Bullet, Task, DoneTask, Numbered, Paragraph }

/// <param name="Level">Heading level (1-6), or list nesting depth (0 = top).</param>
/// <param name="Marker">The number of a numbered item ("2.").</param>
public sealed record MdBlock(MdKind Kind, string Text, int Level = 0, string Marker = "");

/// <summary>Bold, italic or code text inside a block.</summary>
public sealed record MdSpan(string Text, bool Bold = false, bool Italic = false, bool Code = false);

/// <summary>
/// Reads the small part of markdown Claude writes in a summary (headings, lists, tasks, bold, italic,
/// code) and renders it in the summary window's dark style. Anything else shows as plain text.
/// </summary>
public static partial class Markdown
{
    public static List<MdBlock> Parse(string markdown)
    {
        var blocks = new List<MdBlock>();
        foreach (var raw in markdown.Replace("\r", "").Split('\n'))
        {
            if (raw.Trim().Length == 0) continue;
            int indent = raw.Length - raw.TrimStart().Length;
            var line = raw.Trim();
            int level = Math.Min(3, raw.Replace("\t", "  ")[..indent].Length / 2);

            Match m;
            if ((m = HeadingRx().Match(line)).Success)
                blocks.Add(new MdBlock(MdKind.Heading, m.Groups[2].Value.Trim().TrimEnd('#').Trim(), m.Groups[1].Length));
            else if ((m = TaskRx().Match(line)).Success)
                blocks.Add(new MdBlock(m.Groups[1].Value.Trim().Length > 0 ? MdKind.DoneTask : MdKind.Task, m.Groups[2].Value.Trim(), level));
            else if ((m = BulletRx().Match(line)).Success)
                blocks.Add(new MdBlock(MdKind.Bullet, m.Groups[1].Value.Trim(), level));
            else if ((m = NumberedRx().Match(line)).Success)
                blocks.Add(new MdBlock(MdKind.Numbered, m.Groups[2].Value.Trim(), level, m.Groups[1].Value + "."));
            else if (line.Trim('-', '*', '_').Length == 0)
                continue; // a horizontal rule
            else
                blocks.Add(new MdBlock(MdKind.Paragraph, line));
        }
        return blocks;
    }

    /// <summary>Splits text into plain, **bold**, *italic* and `code` parts.</summary>
    public static List<MdSpan> Spans(string text)
    {
        var spans = new List<MdSpan>();
        int pos = 0;
        foreach (Match m in InlineRx().Matches(text))
        {
            if (m.Index > pos) spans.Add(new MdSpan(text[pos..m.Index]));
            if (m.Groups["code"].Success) spans.Add(new MdSpan(m.Groups["code"].Value, Code: true));
            else if (m.Groups["bold"].Success) spans.Add(new MdSpan(m.Groups["bold"].Value, Bold: true));
            else spans.Add(new MdSpan(m.Groups["italic"].Value, Italic: true));
            pos = m.Index + m.Length;
        }
        if (pos < text.Length) spans.Add(new MdSpan(text[pos..]));
        return spans;
    }

    [GeneratedRegex(@"^(#{1,6})\s+(.*)$")] private static partial Regex HeadingRx();
    [GeneratedRegex(@"^[-*+]\s+\[([ xX]?)\]\s*(.*)$")] private static partial Regex TaskRx();
    [GeneratedRegex(@"^[-*+•]\s+(.*)$")] private static partial Regex BulletRx();
    [GeneratedRegex(@"^(\d{1,3})[.)]\s+(.*)$")] private static partial Regex NumberedRx();
    [GeneratedRegex(@"`(?<code>[^`]+)`|\*\*(?<bold>.+?)\*\*|__(?<bold>.+?)__|(?<![\w*])\*(?<italic>[^*\s][^*]*?)\*(?![\w*])|(?<!\w)_(?<italic>[^_\s][^_]*?)_(?!\w)")]
    private static partial Regex InlineRx();

    /// <summary>
    /// Which blocks of <paramref name="current"/> are new or reworded since <paramref name="previous"/>
    /// (by their text, ignoring formatting, case and punctuation). Headings never count, and nothing does
    /// when there was no previous text: the first summary is all new.
    /// </summary>
    public static HashSet<int> Changed(string previous, string current)
    {
        var changed = new HashSet<int>();
        if (previous.Trim().Length == 0) return changed;
        var before = Parse(previous).Where(b => b.Kind != MdKind.Heading).Select(b => Normalize(b.Text)).ToHashSet();
        var blocks = Parse(current);
        for (int i = 0; i < blocks.Count; i++)
        {
            if (blocks[i].Kind == MdKind.Heading) continue;
            var text = Normalize(blocks[i].Text);
            if (text.Length > 0 && !before.Contains(text) && !IsPlaceholder(text)) changed.Add(i);
        }
        return changed;
    }

    private static string Normalize(string text) =>
        new string(text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>"none yet" / "nothing yet" lines are not news.</summary>
    private static bool IsPlaceholder(string normalized) => normalized is "noneyet" or "nothingyet" or "none";

    /// <summary>
    /// Renders markdown as a plain dark page. Blocks in <paramref name="highlight"/> (new since the last
    /// update) are written in soft green; nothing else marks them.
    /// </summary>
    public static StackPanel Render(string markdown, double fontSize, SummaryTheme theme, ISet<int>? highlight = null)
    {
        var panel = new StackPanel();
        var blocks = Parse(markdown);
        for (int i = 0; i < blocks.Count; i++)
        {
            var b = blocks[i];
            if (b.Kind == MdKind.Heading)
            {
                // Section headings (### Topics) are small grey labels; bigger ones are titles.
                bool section = b.Level >= 3;
                var heading = Text(section ? b.Text.Replace("**", "") : b.Text,
                    section ? fontSize * 0.86 : fontSize * 1.08, section ? theme.Muted : theme.Strong, theme, false);
                if (!section) heading.FontWeight = FontWeights.SemiBold;
                heading.Margin = new Thickness(0, i == 0 ? 0 : fontSize * (section ? 0.75 : 1.0), 0, fontSize * 0.2);
                panel.Children.Add(heading);
                continue;
            }

            bool isNew = highlight?.Contains(i) == true;
            var textBrush = isNew ? theme.New : b.Kind == MdKind.DoneTask || IsNoneYet(b.Text) ? theme.Faint : theme.Text;
            if (b.Kind == MdKind.Paragraph)
            {
                var p = Text(b.Text, fontSize, textBrush, theme, isNew);
                p.Margin = new Thickness(0, 0, 0, fontSize * 0.4);
                panel.Children.Add(p);
                continue;
            }

            var marker = b.Kind switch
            {
                MdKind.Task => "☐",
                MdKind.DoneTask => "☑",
                MdKind.Numbered => b.Marker,
                _ => b.Level == 0 ? "•" : "◦",
            };
            var row = new Grid { Margin = new Thickness(b.Level * fontSize * 1.2, 0, 0, fontSize * 0.25) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(fontSize * 1.25) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var markerText = new TextBlock
            {
                Text = marker, FontSize = fontSize, Foreground = isNew ? theme.New : theme.Faint,
                LineHeight = fontSize * 1.5, LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            };
            var body = Text(b.Text, fontSize, textBrush, theme, isNew);
            Grid.SetColumn(body, 1);
            row.Children.Add(markerText);
            row.Children.Add(body);
            panel.Children.Add(row);
        }
        return panel;
    }

    private static bool IsNoneYet(string text) => IsPlaceholder(Normalize(text));

    private static TextBlock Text(string text, double size, Brush brush, SummaryTheme theme, bool isNew)
    {
        var block = new TextBlock
        {
            FontSize = size,
            Foreground = brush,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = size * 1.5,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
        };
        foreach (var span in Spans(text))
        {
            var run = new Run(span.Text);
            if (span.Bold)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.Foreground = isNew ? theme.NewStrong : theme.Strong;
            }
            if (span.Italic) run.FontStyle = FontStyles.Italic;
            if (span.Code)
            {
                run.FontFamily = new FontFamily("Cascadia Mono, Consolas");
                run.Background = theme.CodeBackground;
                run.FontSize = size * 0.9;
            }
            block.Inlines.Add(run);
        }
        return block;
    }
}

/// <summary>The summary window's dark colors.</summary>
public sealed class SummaryTheme
{
    private static SolidColorBrush B(uint rgb) =>
        Frozen(new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb)));

    private static SolidColorBrush Frozen(SolidColorBrush b)
    {
        b.Freeze();
        return b;
    }

    public Brush Window { get; } = B(0x161616);
    public Brush Text { get; } = B(0xD4D4D4);
    public Brush Strong { get; } = B(0xF2F2F2);
    public Brush Muted { get; } = B(0x7A7A7A);
    public Brush Faint { get; } = B(0x565656);
    public Brush New { get; } = B(0x9FCF8A);
    public Brush NewStrong { get; } = B(0xC4E6B4);
    public Brush Error { get; } = B(0xD98880);
    public Brush CodeBackground { get; } = B(0x262626);

    public static SummaryTheme Dark { get; } = new();
}
