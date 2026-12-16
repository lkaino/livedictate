using System.Net;
using System.Text;
using System.Windows;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>
/// Minutes of the meeting from its summary, for the clipboard: formatted (HTML) for Outlook, Teams and
/// Word, and markdown for everything else.
/// </summary>
public static class Minutes
{
    public static string Markdown(string title, DateTime startedAt, string? project, string overall,
        IReadOnlyCollection<string>? participants = null)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(title.Trim().Length > 0 ? title.Trim() : "Meeting").Append('\n');
        sb.Append(startedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        if (project != null) sb.Append(" · ").Append(project);
        sb.Append('\n');
        if (participants is { Count: > 0 }) sb.Append("Participants: ").Append(string.Join(", ", participants)).Append('\n');
        sb.Append('\n').Append(overall.Trim()).Append('\n');
        return sb.ToString();
    }

    /// <summary>A summary file: the minutes, the live summary's last minutes (if any) and a closing note.</summary>
    /// <summary>
    /// Drops what Claude sometimes writes after the minutes, set apart by an empty line or a rule: a remark
    /// about its lookups or the bracketed terms, which isn't part of the minutes.
    /// </summary>
    public static string DropTrailingRemarks(string minutes)
    {
        var lines = minutes.Replace("\r\n", "\n").TrimEnd().Split('\n');
        if (!lines.Any(l => l.StartsWith("## "))) return minutes.TrimEnd();
        int last = Array.FindLastIndex(lines, IsStructure);
        if (last < 0 || last == lines.Length - 1) return minutes.TrimEnd();
        var gap = lines[last + 1].Trim();
        var tail = string.Join("\n", lines[(last + 1)..]).Trim();
        if ((gap.Length > 0 && gap != "---") || tail.Length > 800) return minutes.TrimEnd();
        return string.Join("\n", lines[..(last + 1)]).TrimEnd();
    }

    private static bool IsStructure(string line)
    {
        var t = line.TrimStart();
        return t.StartsWith("- ") || t.StartsWith("* ") || t.StartsWith('#') || (t.Length > 2 && char.IsDigit(t[0]) && t.Contains(". "));
    }

    public static string SummaryFile(string title, DateTime startedAt, string? project, string? overall, string? recent, string note,
        IReadOnlyCollection<string>? participants = null)
    {
        var sb = new StringBuilder();
        if (overall != null) sb.Append(Markdown(title, startedAt, project, overall, participants)).Append('\n');
        else sb.Append("# ").Append(title).Append("\n\n");
        if (recent != null) sb.Append("## The last minutes\n\n").Append(recent.Trim()).Append("\n\n");
        sb.Append('_').Append(note).Append("_\n");
        return sb.ToString();
    }

    /// <summary>The markdown as simple HTML: headings, lists, tasks, bold, italic and code.</summary>
    public static string Html(string markdown)
    {
        var sb = new StringBuilder();
        // Open lists, outermost first; each one's last item stays open so a deeper list nests inside it.
        var lists = new List<string>();
        void CloseList()
        {
            while (lists.Count > 0) Close();
        }
        void Close()
        {
            sb.Append("</li></").Append(lists[^1]).Append('>');
            lists.RemoveAt(lists.Count - 1);
        }
        void Item(string kind, int level)
        {
            while (lists.Count > level + 1) Close();
            if (lists.Count == level + 1)
            {
                if (lists[^1] == kind) sb.Append("</li>");
                else Close();
            }
            while (lists.Count < level + 1)
            {
                sb.Append('<').Append(kind).Append('>');
                lists.Add(kind);
            }
            sb.Append("<li>");
        }

        foreach (var b in Summary.Markdown.Parse(markdown))
        {
            var text = Inline(b.Text);
            switch (b.Kind)
            {
                case MdKind.Heading:
                    CloseList();
                    int level = Math.Clamp(b.Level, 1, 6);
                    sb.Append($"<h{level}>{text}</h{level}>");
                    break;
                case MdKind.Bullet:
                    Item("ul", b.Level);
                    sb.Append(text);
                    break;
                case MdKind.Task:
                case MdKind.DoneTask:
                    Item("ul", b.Level);
                    sb.Append(b.Kind == MdKind.DoneTask ? "☑ " : "☐ ").Append(text);
                    break;
                case MdKind.Numbered:
                    Item("ol", b.Level);
                    sb.Append(text);
                    break;
                default:
                    CloseList();
                    sb.Append("<p>").Append(text).Append("</p>");
                    break;
            }
        }
        CloseList();
        return sb.ToString();
    }

    private static string Inline(string text)
    {
        var sb = new StringBuilder();
        foreach (var span in Summary.Markdown.Spans(text))
        {
            var t = WebUtility.HtmlEncode(span.Text);
            if (span.Code) t = $"<code>{t}</code>";
            if (span.Bold) t = $"<b>{t}</b>";
            if (span.Italic) t = $"<i>{t}</i>";
            sb.Append(t);
        }
        return sb.ToString();
    }

    /// <summary>
    /// The Windows clipboard's HTML format: a header with byte offsets of the HTML and of the fragment
    /// that gets pasted.
    /// </summary>
    internal static string ClipboardHtml(string fragment)
    {
        const string header = "Version:0.9\r\nStartHTML:{0:D10}\r\nEndHTML:{1:D10}\r\nStartFragment:{2:D10}\r\nEndFragment:{3:D10}\r\n";
        const string start = "<html><body><!--StartFragment-->";
        const string end = "<!--EndFragment--></body></html>";
        int headerLength = string.Format(header, 0, 0, 0, 0).Length;
        int startHtml = headerLength;
        int startFragment = startHtml + Encoding.UTF8.GetByteCount(start);
        int endFragment = startFragment + Encoding.UTF8.GetByteCount(fragment);
        int endHtml = endFragment + Encoding.UTF8.GetByteCount(end);
        return string.Format(header, startHtml, endHtml, startFragment, endFragment) + start + fragment + end;
    }

    /// <returns>False if the clipboard was busy (another program had it open).</returns>
    public static bool CopyToClipboard(string markdown)
    {
        markdown = UnclearTerms.Plain(markdown);
        var data = new DataObject();
        data.SetData(DataFormats.UnicodeText, markdown);
        data.SetData(DataFormats.Html, ClipboardHtml(Html(markdown)));
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(data, copy: true);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(60);
            }
        }
        return false;
    }
}
