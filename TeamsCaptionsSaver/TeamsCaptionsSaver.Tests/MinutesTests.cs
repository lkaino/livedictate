using System.Text;
using TeamsCaptionsSaver.Desktop.Summary;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class MinutesTests
{
    [Fact]
    public void Markdown_HasTitleDateProjectAndSummary()
    {
        var md = Minutes.Markdown(" ESPS weekly ", new DateTime(2026, 12, 9, 14, 5, 0), "ESPS", "### Topics\n- A\n");
        Assert.Equal("# ESPS weekly\n2026-12-09 14:05 · ESPS\n\n### Topics\n- A\n", md);
    }

    [Fact]
    public void Markdown_WithoutTitleOrProject()
    {
        var md = Minutes.Markdown("", new DateTime(2026, 12, 9, 9, 0, 0), null, "- x");
        Assert.StartsWith("# Meeting\n2026-12-09 09:00\n\n", md);
    }

    [Fact]
    public void Html_RendersHeadingsListsTasksAndInline()
    {
        var html = Minutes.Html("# T\n### Topics\n- **Jori**: a <b> & c\n- `x`\n### Actions\n- [ ] **Jaakko**: do\n- [x] done\n1. one\nText");
        Assert.Equal(
            "<h1>T</h1><h3>Topics</h3><ul><li><b>Jori</b>: a &lt;b&gt; &amp; c</li><li><code>x</code></li></ul>" +
            "<h3>Actions</h3><ul><li>☐ <b>Jaakko</b>: do</li><li>☑ done</li></ul><ol><li>one</li></ol><p>Text</p>",
            html);
    }

    [Fact]
    public void ClipboardHtml_OffsetsPointAtTheFragment()
    {
        const string fragment = "<p>Päätös: ä</p>";
        var cf = Minutes.ClipboardHtml(fragment);
        var bytes = Encoding.UTF8.GetBytes(cf);
        int Offset(string name)
        {
            int i = cf.IndexOf(name + ":", StringComparison.Ordinal) + name.Length + 1;
            return int.Parse(cf.Substring(i, 10));
        }
        Assert.Equal(fragment, Encoding.UTF8.GetString(bytes, Offset("StartFragment"), Offset("EndFragment") - Offset("StartFragment")));
        Assert.StartsWith("<html>", Encoding.UTF8.GetString(bytes, Offset("StartHTML"), 6));
        Assert.Equal(bytes.Length, Offset("EndHTML"));
    }

    [Fact]
    public void Html_NestsIndentedBullets()
    {
        var html = Minutes.Html("## 1. Delay\n- Agreed\n  - Scenario A\n  - Scenario B\n- Timer runs once\n## Action items\n- [ ] **Dexter**: email");
        Assert.Equal(
            "<h2>1. Delay</h2><ul><li>Agreed<ul><li>Scenario A</li><li>Scenario B</li></ul></li><li>Timer runs once</li></ul>" +
            "<h2>Action items</h2><ul><li>☐ <b>Dexter</b>: email</li></ul>",
            html);
    }

    [Fact]
    public void Markdown_ListsParticipants()
    {
        var md = Minutes.Markdown("T", new DateTime(2026, 12, 8, 8, 16, 0), null, "x", ["Dexter", "Sakari"]);
        Assert.Equal("# T\n2026-12-08 08:16\nParticipants: Dexter, Sakari\n\nx\n", md);
    }
}
