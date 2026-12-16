using System.IO;
using System.Text.Json;

namespace TeamsCaptionsSaver.Desktop.Models;

public sealed class AppSettings
{
    public string OutputFolder { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "Teams Transcripts");

    /// <summary>Variables: {date} {time} {title}</summary>
    public string FilenamePattern { get; set; } = "{date}_{time}_{title}";

    /// <summary>Subfolders of <see cref="OutputFolder"/>, separated by / (variables as above; empty = none).</summary>
    public string SubfolderPattern { get; set; } = "{title}/{date}";

    public bool AutoSaveOnMeetingEnd { get; set; } = true;
    public List<string> AutoSaveFormats { get; set; } = ["txt", "md", "json"];

    /// <summary>Open More &gt; Language and speech &gt; Turn on live captions when a meeting starts.</summary>
    public bool AutoEnableCaptions { get; set; } = true;

    /// <summary>
    /// Choose Teams' meeting spoken language from the participants (<see cref="ParticipantLanguages"/>),
    /// asking when someone is new. Teams applies it to everyone's captions in the meeting.
    /// </summary>
    public bool AutoCaptionLanguage { get; set; } = true;

    /// <summary>Used when the participants share several languages, as Teams names it ("Finnish (Finland)").</summary>
    public string PreferredCaptionLanguage { get; set; } = "";

    /// <summary>Languages each participant (by their Teams name) has been in meetings with.</summary>
    public Dictionary<string, List<string>> ParticipantLanguages { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Keep a running summary of the meeting with the local Claude Code CLI.</summary>
    public bool SummaryEnabled { get; set; } = false;

    /// <summary>Claude Code model: an alias (haiku, sonnet, opus) or a full model name.</summary>
    public string SummaryModel { get; set; } = "sonnet";

    /// <summary>The short-term summary covers this many minutes.</summary>
    public int SummaryRecentMinutes { get; set; } = 5;

    /// <summary>New captions are sent to Claude at most this often.</summary>
    public int SummaryIntervalSeconds { get; set; } = 60;

    public bool SummaryTopmost { get; set; } = true;

    /// <summary>How long the minutes are: "Short", "Medium" or "Detailed".</summary>
    public string MinutesLength { get; set; } = "Short";

    /// <summary>The user's own instructions for the minutes, added to Claude's (empty = none).</summary>
    public string MinutesInstructions { get; set; } = "";

    /// <summary>Where the summary window was: left, top, width, height (empty = default).</summary>
    public double[] SummaryWindowBounds { get; set; } = [];

    /// <summary>Path to claude.exe; empty = find it (PATH, ~/.local/bin, the Claude desktop app).</summary>
    public string ClaudePath { get; set; } = "";

    /// <summary>Base text size in the summary window (Ctrl + mouse wheel changes it).</summary>
    public double SummaryFontSize { get; set; } = 15;

    /// <summary>Font of the summary window (right-click > Font).</summary>
    public string SummaryFont { get; set; } = "Segoe UI Variable Text";

    /// <summary>Projects meetings are matched to by title, for the summary's documentation and notes.</summary>
    public List<Project> Projects { get; set; } = [];

    /// <summary>
    /// Projects chosen for saved meetings, by transcript file name ("" = no project). A meeting not here
    /// gets the project its title matches.
    /// </summary>
    public Dictionary<string, string> MeetingProjects { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Corrected terms for meetings without a project (Claude also gets them in every meeting).</summary>
    public List<TermFix> Terms { get; set; } = [];

    public bool AutoScroll { get; set; } = true;

    /// <summary>While a meeting is on, save the transcript every this many minutes (0 = only at the end).</summary>
    public int PeriodicSaveMinutes { get; set; } = 2;

    /// <summary>Record the meeting's audio (microphone + speaker output) next to the transcript.</summary>
    public bool RecordAudio { get; set; } = true;

    /// <summary>An <c>Audio.AudioDevices</c> choice: a special value or a device ID.</summary>
    public string MicrophoneDevice { get; set; } = ""; // AudioDevices.Auto

    /// <summary>An <c>Audio.AudioDevices</c> choice for the speaker output (what Teams plays).</summary>
    public string OutputDevice { get; set; } = ""; // AudioDevices.Auto

    /// <summary>2 = microphone left, other people right; 1 = mixed together.</summary>
    public int AudioChannels { get; set; } = 2;

    public int AudioBitrateKbps { get; set; } = 48;

    /// <summary>A new audio file is started every this many minutes.</summary>
    public int AudioPartMinutes { get; set; } = 10;

    public Dictionary<string, string> SpeakerAliases { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string AppDataFolder { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TeamsCaptionsSaver");

    private static string SettingsPath => Path.Combine(AppDataFolder, "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath), JsonOptions);
                if (loaded != null)
                {
                    // Deserialization replaces the dictionary, losing the case-insensitive comparer.
                    loaded.SpeakerAliases = new(loaded.SpeakerAliases, StringComparer.OrdinalIgnoreCase);
                    loaded.ParticipantLanguages = new(loaded.ParticipantLanguages, StringComparer.OrdinalIgnoreCase);
                    return loaded;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to load settings: {ex.Message}");
        }
        return new AppSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppDataFolder);
            File.WriteAllText(SettingsPath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            Log.Write($"Failed to save settings: {ex.Message}");
        }
    }
}
