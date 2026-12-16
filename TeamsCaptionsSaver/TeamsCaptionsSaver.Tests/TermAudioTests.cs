using System.IO;
using TeamsCaptionsSaver.Desktop.Audio;
using TeamsCaptionsSaver.Desktop.Summary;
using Xunit;

namespace TeamsCaptionsSaver.Tests;

public class TermAudioTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "TermAudioTests-" + Guid.NewGuid().ToString("N"));
    private readonly List<AudioPart> _parts;
    private static readonly DateTime T0 = new(2026, 12, 11, 13, 0, 0);

    public TermAudioTests()
    {
        Directory.CreateDirectory(_folder);
        _parts = [Part("a_13-00-00.ogg", T0), Part("a_13-10-00.ogg", T0.AddMinutes(10))];
    }

    private AudioPart Part(string name, DateTime start)
    {
        var path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, []);
        return new AudioPart(path, start);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static CaptionBlock Caption(double startMin, double seconds, string text, string speaker = "Toni Enberg") =>
        new(T0.AddMinutes(startMin), T0.AddMinutes(startMin).AddSeconds(seconds), speaker, text);

    [Fact]
    public void Find_EveryPlaceShortestFirst_WithLooseEndings()
    {
        var captions = new[]
        {
            Caption(2, 20, "Sitten puhuttiin temple tsekkeristä pitkään ja sen säännöistä."),
            Caption(12, 3, "Temple tsekkeri on nyt ajossa."),
            Caption(5, 4, "Ei mitään tekemistä tämän kanssa."),
        };
        var clips = TermAudio.Find("temple tsekkeristä", captions, _parts);
        Assert.Equal(2, clips.Count);
        // The 3 s caption at 13:12: 1 s before, 2 s after, and the 2 s caption lag; at least 4 s long.
        Assert.Equal(T0.AddMinutes(12), clips[0].At);
        Assert.Equal(_parts[1].Path, clips[0].AudioPath);
        Assert.Equal(TimeSpan.FromSeconds(120 - 3), clips[0].From);
        Assert.Equal(TimeSpan.FromSeconds(6), clips[0].Length);
        Assert.Equal("6 s", clips[0].LengthText);
        Assert.Equal(_parts[0].Path, clips[1].AudioPath);
        Assert.Equal(TimeSpan.FromSeconds(23), clips[1].Length);
    }

    [Fact]
    public void Find_LongCaptionGivesAWindowAroundTheTerm()
    {
        var text = string.Concat(Enumerable.Repeat("aaaa ", 60)) + "watchdog " + string.Concat(Enumerable.Repeat("bbbb ", 60));
        var clips = TermAudio.Find("watchdog", [Caption(3, 60, text)], _parts);
        var clip = Assert.Single(clips);
        Assert.Equal(TimeSpan.FromSeconds(16), clip.Length);
        // The term is about halfway through a minute-long caption: around 13:03:30.
        Assert.InRange(clip.From.TotalSeconds, 180 + 30 - 2 - 8 - 1, 180 + 30 - 2 - 8 + 1);
        Assert.StartsWith("…", clip.Caption);
    }

    [Fact]
    public void Find_SkipsRepeatsCaptionsBeforeTheRecordingAndOtherWords()
    {
        var captions = new[]
        {
            Caption(4, 5, "Danfossin kirjallis ACP hen."),
            Caption(6, 5, "Danfossin kirjallis ACP hen."), // the same caption shown again
            Caption(-5, 5, "kirjallis ACP ennen nauhoitusta"),
            Caption(7, 5, "kirjallinen raportti"),
        };
        var clip = Assert.Single(TermAudio.Find("kirjallis ACP", captions, _parts));
        Assert.Equal(T0.AddMinutes(4), clip.At);
        Assert.Empty(TermAudio.Find("anything", captions, []));
    }

    [Fact]
    public void Find_ClipStaysInItsFile()
    {
        var clip = Assert.Single(TermAudio.Find("watchdog", [Caption(9.9, 10, "the watchdog resets")], _parts));
        Assert.Equal(_parts[0].Path, clip.AudioPath);
        Assert.Equal(T0.AddMinutes(10) - T0.AddMinutes(9.9).AddSeconds(-3), clip.Length);
    }

    [Theory]
    [InlineData("tsekkeri", "tsekkeristä", true)]
    [InlineData("watchdog", "watchdg", true)]
    [InlineData("sami", "samin", true)]
    [InlineData("acp", "acp", true)]
    [InlineData("acp", "abc", false)]
    [InlineData("kirjallis", "kirjallinen", true)]
    [InlineData("kanava", "kanta", false)]
    public void Similar_LooseOnEndingsOnly(string a, string b, bool expected) => Assert.Equal(expected, TermAudio.Similar(a, b));
}
