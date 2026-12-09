using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Capture;

public sealed record CaptureSnapshot(
    bool TeamsRunning,
    bool InMeeting,
    bool CaptionsVisible,
    string MeetingTitle,
    IReadOnlyList<ParsedCaption> Captions,
    int MeetingKey = 0,
    IReadOnlyList<string>? Participants = null);

/// <summary>
/// Reads live captions from the Microsoft Teams desktop client (new Teams, ms-teams.exe) through
/// Windows UI Automation. Teams renders its UI in WebView2, which exposes the page's accessibility
/// tree to UIA - so we can see the caption elements of the Teams page,
/// including the real speaker names Teams attaches to each caption.
/// </summary>
public sealed class TeamsCaptionReader : IDisposable
{
    private const string HangupButtonId = "hangup-button";
    private const string MoreButtonId = "callingButtons-showMoreBtn";
    private const string LanguageSpeechMenuId = "LanguageSpeechMenuControl-id";
    private const string CaptionsMenuItemId = "closed-captions-button";
    private const string CaptionsPanelDismissId = "captions-panel-dismiss-button";
    private const string CaptionSettingsButtonId = "captions-settings-menu-trigger-button-non-overflow";

    /// <summary>Button names that confirm a change in a Teams dialog (English and Finnish Teams).</summary>
    private static readonly string[] ConfirmNames =
        ["Confirm", "Change", "Update", "Save", "Apply", "Yes", "OK", "Vahvista", "Muuta", "Päivitä", "Tallenna", "Käytä", "Kyllä"];

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(1000);
    private static readonly TimeSpan WindowRefreshInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan FullScanInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan IdleFullScanInterval = TimeSpan.FromSeconds(6);

    /// <summary>
    /// How often to rescan while following a meeting, to notice it being put on hold or another
    /// meeting being joined (the followed meeting's Leave button and captions stay alive meanwhile).
    /// </summary>
    private static readonly TimeSpan MeetingCheckInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoEnableDelay = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AutoEnableRetry = TimeSpan.FromSeconds(20);
    private const int MaxAutoEnableAttempts = 3;
    private static readonly TimeSpan LanguageRetry = TimeSpan.FromSeconds(30);
    private const int MaxLanguageAttempts = 3;

    /// <summary>
    /// Teams rebuilds the captions panel when the spoken language changes. Meanwhile the captions look
    /// "off", and auto-enable would press the Captions toggle - turning them off for real. So it waits.
    /// </summary>
    private static readonly TimeSpan CaptionsRebuildGrace = TimeSpan.FromSeconds(15);
    private DateTime _captionsRebuiltAt = DateTime.MinValue;

    private readonly CacheRequest _subtreeRequest;
    private CancellationTokenSource? _cts;
    private Thread? _thread;

    private List<(IntPtr Hwnd, AutomationElement Root, string WindowTitle)> _documents = [];
    private DateTime _lastWindowRefresh = DateTime.MinValue;
    private DateTime _lastFullScan = DateTime.MinValue;

    private AutomationElement? _hangupButton;
    private AutomationElement? _captionsContainer;
    private AutomationElement? _meetingDocument;
    private IntPtr _meetingWindow;
    private string _meetingTitle = "";

    /// <summary>Changes whenever we start following a different meeting (e.g. one was put on hold).</summary>
    private int _meetingKey;

    /// <summary>People shown in the followed meeting's video tiles at the last scan.</summary>
    private IReadOnlyList<string> _participants = [];

    /// <summary>Key (RuntimeId) of <see cref="_hangupButton"/>, so a rescan doesn't look it up again.</summary>
    private string? _hangupKey;
    private readonly HashSet<string> _reportedOnHold = [];

    /// <summary>Windows that showed a Leave button at the previous scan; null before the first scan.</summary>
    private HashSet<IntPtr>? _knownMeetingWindows;

    /// <summary>Meetings we left because another one was joined: Teams has put them on hold.</summary>
    private readonly HashSet<IntPtr> _superseded = [];

    private bool _wasInMeeting;
    private DateTime _meetingDetectedAt;
    private int _autoEnableAttempts;
    private DateTime _lastAutoEnableAttempt = DateTime.MinValue;

    private volatile string _captionLanguage = "";
    private volatile bool _languageChanged;
    private int _languageAttempts;
    private DateTime _lastLanguageAttempt = DateTime.MinValue;
    private bool _languageDone;

    public bool AutoEnableCaptions { get; set; }

    /// <summary>
    /// Meeting spoken language to set once captions are on, as Teams names it ("Finnish (Finland)");
    /// empty = leave it alone. Changing it applies to the current meeting right away.
    /// </summary>
    public string CaptionLanguage
    {
        get => _captionLanguage;
        set
        {
            value = value?.Trim() ?? "";
            if (value == _captionLanguage) return;
            _captionLanguage = value;
            _languageChanged = true;
        }
    }

    /// <summary>Raised on the background capture thread roughly once per second.</summary>
    public event Action<CaptureSnapshot>? SnapshotTaken;

    public TeamsCaptionReader()
    {
        // Cached properties only, no live element references. With Full, every element of the tree
        // (~1500 for a Teams window) gets a native UIA node, and System.Windows.Automation leaks a
        // few hundred bytes of each one even after it is collected - with a scan every few seconds
        // that grew to tens of GB over a week. The few elements we need to act on (Leave button,
        // captions region) are looked up live by RuntimeId instead; see ToLive.
        _subtreeRequest = new CacheRequest
        {
            TreeScope = TreeScope.Subtree,
            TreeFilter = Automation.RawViewCondition,
            AutomationElementMode = AutomationElementMode.None,
        };
        _subtreeRequest.Add(AutomationElement.NameProperty);
        _subtreeRequest.Add(AutomationElement.ClassNameProperty);
        _subtreeRequest.Add(AutomationElement.AutomationIdProperty);
        _subtreeRequest.Add(AutomationElement.ControlTypeProperty);
        _subtreeRequest.Add(AutomationElement.RuntimeIdProperty);
    }

    public void Start()
    {
        if (_thread != null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _thread = new Thread(() => Run(token)) { IsBackground = true, Name = "Teams caption reader" };
        // UIA clients should run on an MTA thread.
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(5));
        _thread = null;
        _cts = null;
    }

    public void Dispose() => Stop();

    private void Run(CancellationToken token)
    {
        Log.Write("Caption reader started.");
        while (!token.IsCancellationRequested)
        {
            var started = DateTime.UtcNow;
            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Write($"Capture tick failed: {ex.GetType().Name}: {ex.Message}");
                ResetMeetingElements();
            }
            var elapsed = DateTime.UtcNow - started;
            var wait = PollInterval - elapsed;
            if (wait > TimeSpan.Zero) token.WaitHandle.WaitOne(wait);
        }
        Log.Write("Caption reader stopped.");
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        if (now - _lastWindowRefresh > WindowRefreshInterval)
        {
            _documents = FindTeamsDocuments();
            _lastWindowRefresh = now;
        }

        if (_documents.Count == 0)
        {
            ResetMeetingElements();
            UpdateMeetingState(false, now);
            SnapshotTaken?.Invoke(new CaptureSnapshot(IsTeamsRunning(), false, false, "", []));
            return;
        }

        if (_hangupButton != null && !IsAlive(_hangupButton)) _hangupButton = null;

        // Scan often while looking for the meeting controls or the captions; less often once both are
        // found, just to notice the meeting going on hold or another meeting being joined.
        var scanInterval = !_wasInMeeting ? IdleFullScanInterval
            : _hangupButton == null || _captionsContainer == null ? FullScanInterval
            : MeetingCheckInterval;
        if (now - _lastFullScan > scanInterval)
        {
            FullScan();
            _lastFullScan = now;
        }

        IReadOnlyList<ParsedCaption> captions = [];
        if (_captionsContainer != null)
        {
            try
            {
                var cached = _captionsContainer.GetUpdatedCache(_subtreeRequest);
                captions = CaptionParser.Parse(ToNode(cached));
            }
            catch (ElementNotAvailableException)
            {
                Log.Write("Captions region disappeared (captions turned off or meeting ended).");
                _captionsContainer = null;
            }
            catch (COMException)
            {
                // Teams rebuilt the captions panel (it does when the spoken language changes). Only the
                // panel is gone, not the meeting: look for the new one right away.
                Log.Write("Captions region was rebuilt by Teams; looking for it again.");
                _captionsContainer = null;
                _captionsRebuiltAt = now;
                _lastFullScan = DateTime.MinValue;
            }
        }

        bool inMeeting = _hangupButton != null || _captionsContainer != null;
        UpdateMeetingState(inMeeting, now);

        if (inMeeting && _captionsContainer == null && AutoEnableCaptions && now - _captionsRebuiltAt > CaptionsRebuildGrace)
            MaybeAutoEnableCaptions(now);

        if (_languageChanged)
        {
            _languageChanged = false;
            ResetLanguageAttempts();
        }
        if (_captionsContainer != null && _captionLanguage.Length > 0)
            MaybeSetCaptionLanguage(now);

        SnapshotTaken?.Invoke(new CaptureSnapshot(true, inMeeting, _captionsContainer != null,
            inMeeting ? _meetingTitle : "", captions, _meetingKey, inMeeting ? _participants : []));
    }

    private void UpdateMeetingState(bool inMeeting, DateTime now)
    {
        if (inMeeting && !_wasInMeeting)
        {
            _meetingDetectedAt = now;
            _autoEnableAttempts = 0;
            ResetLanguageAttempts();
            Log.Write($"Meeting detected: '{_meetingTitle}'.");
        }
        else if (!inMeeting && _wasInMeeting)
        {
            Log.Write("Meeting ended.");
        }
        _wasInMeeting = inMeeting;
    }

    private void ResetMeetingElements()
    {
        _hangupButton = null;
        _hangupKey = null;
        _captionsContainer = null;
        _meetingDocument = null;
        _meetingWindow = IntPtr.Zero;
        _participants = [];
    }

    // --- Locating Teams ----------------------------------------------------------------------

    private static bool IsTeamsRunning() => TeamsProcessIds().Count > 0;

    private static HashSet<uint> TeamsProcessIds()
    {
        var processes = Process.GetProcessesByName("ms-teams");
        try
        {
            return processes.Select(p => (uint)p.Id).ToHashSet();
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    /// <summary>Finds the WebView2 render hosts inside every top-level Teams window.</summary>
    private static List<(IntPtr, AutomationElement, string)> FindTeamsDocuments()
    {
        var teamsPids = TeamsProcessIds();
        var results = new List<(IntPtr, AutomationElement, string)>();
        if (teamsPids.Count == 0) return results;

        foreach (var top in Native.TopLevelWindows())
        {
            Native.GetWindowThreadProcessId(top, out var pid);
            if (!teamsPids.Contains(pid) || !Native.IsWindowVisible(top)) continue;
            var title = Native.GetTitle(top);

            foreach (var child in Native.ChildWindows(top))
            {
                if (Native.GetClass(child) != "Chrome_RenderWidgetHostHWND") continue;
                try
                {
                    results.Add((child, AutomationElement.FromHandle(child), title));
                }
                catch (Exception ex)
                {
                    Log.Write($"Could not attach to Teams window '{title}': {ex.Message}");
                }
            }
        }
        return results;
    }

    /// <summary>
    /// Scans every Teams document for meetings (Leave button, live-captions region) and picks the one
    /// to follow. Meetings on hold are ignored, so a meeting waiting in the background neither keeps
    /// a finished meeting "running" nor lends it its name.
    /// </summary>
    private void FullScan()
    {
        var scanned = new List<(IntPtr Window, AutomationElement Root, string Title, UiNode Tree, SourceNode? Hangup)>();
        foreach (var (hostWindow, root, windowTitle) in _documents)
        {
            UiNode tree;
            try
            {
                tree = ToNode(root.GetUpdatedCache(_subtreeRequest));
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException)
            {
                _lastWindowRefresh = DateTime.MinValue;
                continue;
            }
            scanned.Add((Native.GetAncestor(hostWindow, Native.GA_ROOT), root, windowTitle, tree, FindHangup(tree)));
        }

        bool anyHangup = _hangupButton != null || scanned.Any(s => s.Hangup != null);
        var candidates = new List<MeetingCandidate>();
        foreach (var (window, root, windowTitle, tree, hangup) in scanned)
        {
            var container = FindCaptionsContainer(tree, inMeeting: hangup != null || anyHangup);
            if (hangup == null && container == null) continue;
            var candidate = new MeetingCandidate(window, CleanTitle(windowTitle), hangup != null, container != null,
                MeetingSelector.IsOnHold(tree))
            {
                Document = root,
                Hangup = hangup,
                Captions = container,
                Participants = FindParticipants(tree),
            };
            candidates.Add(candidate);
            if (candidate.OnHold && _reportedOnHold.Add(candidate.Title))
                Log.Write($"Meeting on hold, not following it: '{candidate.Title}'.");
        }
        foreach (var title in _reportedOnHold.Where(t => !candidates.Any(c => c.OnHold && c.Title == t)).ToList())
            _reportedOnHold.Remove(title);

        var meetingWindows = candidates.Where(c => c.HasHangup).Select(c => c.Window).ToHashSet();
        _superseded.IntersectWith(meetingWindows); // forget meetings that were closed
        var chosen = MeetingSelector.Choose(candidates, _meetingWindow, Native.GetForegroundWindow(),
            _knownMeetingWindows, _superseded);
        _knownMeetingWindows = meetingWindows;
        if (chosen == null)
        {
            // The meeting we follow was put on hold: stop following it. Otherwise keep what we have;
            // Tick drops elements that disappear (meeting ended, captions turned off).
            if (candidates.Any(c => c.OnHold && c.Window == _meetingWindow))
            {
                Log.Write($"'{_meetingTitle}' was put on hold.");
                ResetMeetingElements();
            }
            return;
        }

        bool otherWindow = chosen.Window != _meetingWindow;
        // Moving to another window while the old meeting is still open means you joined another
        // meeting (or resumed one on hold): the old one is on hold now, so don't go back to it.
        bool leftLiveMeeting = otherWindow && _meetingWindow != IntPtr.Zero && meetingWindows.Contains(_meetingWindow);
        if (leftLiveMeeting) _superseded.Add(_meetingWindow);
        _superseded.Remove(chosen.Window);
        if (_meetingTitle.Length > 0 && (chosen.Title != _meetingTitle || leftLiveMeeting))
        {
            _meetingKey++;
            _autoEnableAttempts = 0;
            ResetLanguageAttempts();
            _meetingDetectedAt = DateTime.UtcNow;
            Log.Write($"Now following meeting '{chosen.Title}' (was '{_meetingTitle}').");
        }

        var document = (AutomationElement)chosen.Document!;
        _meetingDocument = document;
        _participants = chosen.Participants;
        _meetingWindow = chosen.Window;
        _meetingTitle = chosen.Title;
        var hangupNode = chosen.Hangup as SourceNode;
        if (hangupNode == null)
        {
            _hangupButton = null;
            _hangupKey = null;
        }
        else if (_hangupButton == null || _hangupKey != hangupNode.Key)
        {
            _hangupButton = ToLive(document, hangupNode);
            _hangupKey = _hangupButton == null ? null : hangupNode.Key;
        }
        // Captions belong to one meeting window: never keep another window's captions.
        if (_captionsContainer == null || otherWindow)
        {
            _captionsContainer = ToLive(document, chosen.Captions as SourceNode);
            if (_captionsContainer != null) Log.Write($"Captions region found in '{chosen.Title}'.");
        }
    }

    /// <summary>
    /// The live element behind a node of a cached (property-only) tree, found by its RuntimeId.
    /// Null when it has gone since the scan, or the node has no RuntimeId.
    /// </summary>
    private static AutomationElement? ToLive(AutomationElement root, SourceNode? node)
    {
        if (node?.RuntimeId is not { Length: > 0 } id) return null;
        try
        {
            if (Automation.Compare(root.GetRuntimeId(), id)) return root;
            return root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.RuntimeIdProperty, id));
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private const string ParticipantTileSuffix = "Context menu is available";

    /// <summary>
    /// Names of the people in the meeting's video tiles. Teams names each tile
    /// "Jane Doe, Has control of production tools, muted, Context menu is available": the person's
    /// name comes first. Large meetings only show some tiles; caption speakers add the rest.
    /// </summary>
    internal static List<string> FindParticipants(UiNode tree) =>
        tree.Descendants()
            .Where(n => n.ControlType == "MenuItem" && n.Name.EndsWith(ParticipantTileSuffix, StringComparison.OrdinalIgnoreCase))
            .Select(n => n.Name.Split(',')[0].Trim())
            .Where(name => name.Length > 0 && !name.Equals(ParticipantTileSuffix, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static SourceNode? FindHangup(UiNode tree) =>
        tree.Descendants().OfType<SourceNode>().FirstOrDefault(n =>
            n.AutomationId == HangupButtonId ||
            (n.ControlType == "Button" &&
             (n.Name.Equals("Leave", StringComparison.OrdinalIgnoreCase) ||
              n.Name.StartsWith("Leave (", StringComparison.OrdinalIgnoreCase))));

    /// <summary>
    /// Finds the element that holds the caption items. Prefers an ancestor whose name/id/class
    /// mentions "caption" (in current Teams, the "Live Captions" panel); otherwise, while
    /// in a meeting, falls back to the lowest common ancestor of the caption items.
    /// </summary>
    internal static SourceNode? FindCaptionsContainer(UiNode tree, bool inMeeting)
    {
        var itemPaths = new List<List<UiNode>>();
        CollectItemPaths(tree, [], itemPaths);
        if (itemPaths.Count == 0)
        {
            // Captions are on but nobody has spoken yet: the panel exists with no caption items.
            return tree.Descendants().OfType<SourceNode>().FirstOrDefault(n =>
                n.Name.Equals("Live Captions", StringComparison.OrdinalIgnoreCase));
        }

        foreach (var path in itemPaths)
        {
            // Walk upward from the item (skipping the document root, whose name is the window title).
            for (int i = path.Count - 2; i >= 1; i--)
            {
                var n = path[i];
                if (n.Name.Contains("caption", StringComparison.OrdinalIgnoreCase) ||
                    n.IdOrClassContains("caption"))
                    return n as SourceNode;
            }
        }

        if (!inMeeting) return null;

        // Lowest common ancestor of all items.
        int depth = 0;
        while (itemPaths.All(p => p.Count > depth + 1 && p[depth] == itemPaths[0][depth])) depth++;
        var lca = depth > 0 ? itemPaths[0][depth - 1] : tree;

        // Don't mistake a (compact-density) chat message list for captions.
        bool looksLikeChat = itemPaths[0].Take(depth).Skip(1)
            .Any(n => n.Name.Contains("chat", StringComparison.OrdinalIgnoreCase) ||
                      n.Name.Contains("message", StringComparison.OrdinalIgnoreCase));
        return looksLikeChat ? null : lca as SourceNode;
    }

    private static void CollectItemPaths(UiNode node, List<UiNode> ancestors, List<List<UiNode>> results)
    {
        var path = new List<UiNode>(ancestors) { node };
        if (CaptionParser.IsCaptionItem(node))
        {
            results.Add(path);
            return;
        }
        foreach (var child in node.Children) CollectItemPaths(child, path, results);
    }

    private static string CleanTitle(string windowTitle)
    {
        var first = windowTitle.Split(" | ")[0].Trim();
        if (first.Length == 0 || first.Equals("Microsoft Teams", StringComparison.OrdinalIgnoreCase))
            return "Teams Meeting";
        return first;
    }

    // --- Auto-enable captions -----------------------------------------------------------------

    private void MaybeAutoEnableCaptions(DateTime now)
    {
        if (_meetingDocument == null || _autoEnableAttempts >= MaxAutoEnableAttempts) return;
        if (now - _meetingDetectedAt < AutoEnableDelay || now - _lastAutoEnableAttempt < AutoEnableRetry) return;

        _autoEnableAttempts++;
        _lastAutoEnableAttempt = now;
        Log.Write($"Trying to turn on live captions (attempt {_autoEnableAttempts}).");
        var previousForeground = Native.GetForegroundWindow();
        try
        {
            var doc = _meetingDocument;

            if (IsCaptionsPanelVisible(doc))
            {
                Log.Write("Auto-enable: live captions are already on.");
                _autoEnableAttempts = MaxAutoEnableAttempts;
                _lastFullScan = DateTime.MinValue;
                return;
            }

            if (TryToolbarCaptionsButton(doc) || TryMoreMenu(doc) || TryKeyboardShortcut(doc))
            {
                _autoEnableAttempts = MaxAutoEnableAttempts;
                _lastFullScan = DateTime.MinValue; // look for the captions region right away
            }
            else if (_autoEnableAttempts >= MaxAutoEnableAttempts)
            {
                LogCaptionsControls(doc);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Auto-enable failed: {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            GiveFocusBack(previousForeground);
        }
    }

    /// <summary>
    /// Pressing Teams' controls brings Teams to the front; put back the window you were working in.
    /// Nothing to do if you were in Teams already.
    /// </summary>
    private static void GiveFocusBack(IntPtr previous)
    {
        if (previous == IntPtr.Zero || Native.GetForegroundWindow() == previous) return;
        Native.GetWindowThreadProcessId(previous, out var pid);
        if (TeamsProcessIds().Contains(pid)) return;
        Native.RestoreForeground(previous);
    }

    private bool TryToolbarCaptionsButton(AutomationElement doc)
    {
        var button = FindById(doc, CaptionsMenuItemId);
        if (button == null || button.Current.ControlType != ControlType.Button) return false;

        Press(button);
        if (WaitForCaptionsPanel(doc))
        {
            Log.Write("Auto-enable: turned on live captions with the toolbar Captions button.");
            return true;
        }
        Log.Write("Auto-enable: pressed the toolbar Captions button but no captions appeared.");
        return false;
    }

    private bool TryMoreMenu(AutomationElement doc)
    {
        var more = FindById(doc, MoreButtonId);
        if (more == null) { Log.Write("Auto-enable: 'More' button not found."); return false; }
        bool pressed = false;
        try
        {
            Activate(more);

            var captions = FindCaptionsMenuEntry(doc, wait: true);
            if (captions == null)
            {
                var language = FindById(doc, LanguageSpeechMenuId);
                if (language != null)
                {
                    Activate(language);
                    captions = FindCaptionsMenuEntry(doc, wait: true);
                }
            }
            if (captions == null)
            {
                Log.Write("Auto-enable: no Captions entry in the More menu.");
                return false;
            }
            if (IsCaptionsOn(captions))
            {
                Log.Write($"Auto-enable: the More menu says captions are already on ('{captions.Current.Name}').");
                return true;
            }
            Press(captions);
            pressed = true;
        }
        finally
        {
            Thread.Sleep(300);
            CloseMenu(more);
        }

        if (pressed && WaitForCaptionsPanel(doc))
        {
            Log.Write("Auto-enable: turned on live captions from the More menu.");
            return true;
        }
        Log.Write("Auto-enable: pressed Captions in the More menu but no captions appeared.");
        return false;
    }

    private static AutomationElement? FindCaptionsMenuEntry(AutomationElement doc, bool wait)
    {
        string[] names = ["Captions", "Live captions", "Show live captions", "Turn on live captions"];
        var condition = new OrCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, CaptionsMenuItemId),
            new OrCondition(names.Select(n => (Condition)new PropertyCondition(AutomationElement.NameProperty, n,
                PropertyConditionFlags.IgnoreCase)).ToArray()));
        for (int attempt = 0; ; attempt++)
        {
            var found = doc.FindAll(TreeScope.Descendants, condition).Cast<AutomationElement>()
                .FirstOrDefault(e => e.Current.ControlType == ControlType.CheckBox ||
                                     e.Current.ControlType == ControlType.MenuItem);
            if (found != null || !wait || attempt >= 10) return found;
            Thread.Sleep(200);
        }
    }

    private bool TryKeyboardShortcut(AutomationElement doc)
    {
        if (_meetingWindow == IntPtr.Zero || Native.GetForegroundWindow() != _meetingWindow)
        {
            Log.Write("Auto-enable: Teams isn't the active window, so the Alt+Shift+C shortcut wasn't used.");
            return false;
        }
        Native.SendAltShiftKey('C');
        if (WaitForCaptionsPanel(doc))
        {
            Log.Write("Auto-enable: turned on live captions with Alt+Shift+C.");
            return true;
        }
        Log.Write("Auto-enable: Alt+Shift+C didn't turn on captions.");
        return false;
    }

    private void LogCaptionsControls(AutomationElement doc)
    {
        try
        {
            static string Describe(AutomationElement e) =>
                $"{e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")} '{e.Current.Name}' [{e.Current.AutomationId}]";

            var buttons = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>().Where(e => e.Current.AutomationId.Length > 0).Select(Describe);
            Log.Write("Auto-enable gave up. Toolbar: " + string.Join(", ", buttons));

            var more = FindById(doc, MoreButtonId);
            if (more == null) return;
            try
            {
                Activate(more);
                Thread.Sleep(800);
                var items = doc.FindAll(TreeScope.Descendants, new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)))
                    .Cast<AutomationElement>().Where(e => e.Current.AutomationId.Length > 0).Select(Describe);
                Log.Write("More menu: " + string.Join(", ", items));
            }
            finally
            {
                CloseMenu(more);
            }
        }
        catch (Exception ex)
        {
            Log.Write($"Could not list the Teams controls: {ex.Message}");
        }
    }

    private static bool IsCaptionsPanelVisible(AutomationElement doc) =>
        FindById(doc, CaptionsPanelDismissId) != null ||
        doc.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "Live Captions")) != null;

    private static bool WaitForCaptionsPanel(AutomationElement doc)
    {
        for (int i = 0; i < 20; i++)
        {
            if (IsCaptionsPanelVisible(doc)) return true;
            Thread.Sleep(200);
        }
        return false;
    }

    private static void Press(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var inv))
        {
            ((InvokePattern)inv).Invoke();
        }
        else if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ec))
        {
            try { ((ExpandCollapsePattern)ec).Expand(); }
            catch (InvalidOperationException) { }
        }
        else if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tg))
        {
            ((TogglePattern)tg).Toggle();
        }
        else
        {
            throw new InvalidOperationException($"Element '{e.Current.Name}' can't be clicked via UI Automation.");
        }
    }

    /// <param name="waitForIt">Retry for up to ~2 s, for menu items that are still opening.</param>
    private static AutomationElement? FindById(AutomationElement root, string id, bool waitForIt = false)
    {
        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, id);
        for (int attempt = 0; ; attempt++)
        {
            var found = root.FindFirst(TreeScope.Descendants, condition);
            if (found != null || !waitForIt || attempt >= 10) return found;
            Thread.Sleep(200);
        }
    }

    private static bool IsCaptionsOn(AutomationElement captionsItem)
    {
        if (captionsItem.TryGetCurrentPattern(TogglePattern.Pattern, out var tg))
            return ((TogglePattern)tg).Current.ToggleState == ToggleState.On;
        return captionsItem.Current.Name.Contains("off", StringComparison.OrdinalIgnoreCase);
    }

    private static void Activate(AutomationElement e)
    {
        if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ec))
        {
            var pattern = (ExpandCollapsePattern)ec;
            if (pattern.Current.ExpandCollapseState != ExpandCollapseState.Collapsed) return; // already open
            pattern.Expand();
            return;
        }
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var inv))
        {
            ((InvokePattern)inv).Invoke();
            return;
        }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var tg))
        {
            ((TogglePattern)tg).Toggle();
            return;
        }
        throw new InvalidOperationException($"Element '{e.Current.Name}' can't be clicked via UI Automation.");
    }

    private static void CloseMenu(AutomationElement? trigger)
    {
        if (trigger == null) return;
        try
        {
            if (trigger.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ec) &&
                ((ExpandCollapsePattern)ec).Current.ExpandCollapseState == ExpandCollapseState.Expanded)
                ((ExpandCollapsePattern)ec).Collapse();
        }
        catch (ElementNotAvailableException)
        {
            // The menu closed by itself (e.g. after an item was chosen).
        }
        catch (Exception ex)
        {
            Log.Write($"Could not close a Teams menu: {ex.Message}");
        }
    }

    // --- Caption language ---------------------------------------------------------------------

    private void ResetLanguageAttempts()
    {
        _languageAttempts = 0;
        _languageDone = false;
        _lastLanguageAttempt = DateTime.MinValue;
    }

    /// <summary>Sets the meeting spoken language once captions are showing, retrying a few times.</summary>
    private void MaybeSetCaptionLanguage(DateTime now)
    {
        if (_languageDone || _meetingDocument == null || _languageAttempts >= MaxLanguageAttempts) return;
        if (now - _lastLanguageAttempt < LanguageRetry) return;

        _languageAttempts++;
        _lastLanguageAttempt = now;
        var wanted = _captionLanguage;
        var previousForeground = Native.GetForegroundWindow();
        try
        {
            _languageDone = TrySetSpokenLanguage(_meetingDocument, wanted);
        }
        catch (Exception ex)
        {
            Log.Write($"Caption language: failed ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            GiveFocusBack(previousForeground);
        }
        if (!_languageDone && _languageAttempts >= MaxLanguageAttempts)
            Log.Write($"Caption language: gave up setting '{wanted}'.");
    }

    /// <summary>
    /// Live Captions > Caption settings > Meeting spoken language > the wanted language.
    /// Returns true once Teams shows the wanted language. A problem that retrying won't fix (no such
    /// language, not allowed to change it) uses up the remaining attempts.
    /// </summary>
    private bool TrySetSpokenLanguage(AutomationElement doc, string wanted)
    {
        var gear = FindById(doc, CaptionSettingsButtonId);
        if (gear == null)
        {
            Log.Write("Caption language: the caption settings button wasn't found.");
            return false;
        }

        AutomationElement? item = null;
        string current, chosen;
        IReadOnlySet<string> buttonsBefore;
        bool pressed = false;
        try
        {
            Activate(gear);
            item = WaitFor(() => FindSpokenLanguageItem(doc));
            if (item == null)
            {
                Log.Write("Caption language: no 'Meeting spoken language' in the caption settings " +
                          "(your organization may let only organizers or presenters change it).");
                _languageAttempts = MaxLanguageAttempts;
                return false;
            }

            current = SpokenLanguage.CurrentFromMenuItem(item.Current.Name);
            if (SpokenLanguage.Matches(current, wanted))
            {
                Log.Write($"Caption language is already {current}.");
                return true;
            }
            if (!item.Current.IsEnabled)
            {
                Log.Write($"Caption language: Teams doesn't let you change the spoken language here (it is {current}).");
                _languageAttempts = MaxLanguageAttempts;
                return false;
            }

            Activate(item);
            var options = WaitFor(() => LanguageOptions(doc) is { Count: > 0 } found ? found : null) ?? [];
            var choice = SpokenLanguage.Pick(options, o => o.Current.Name, wanted);
            if (choice == null)
            {
                int similar = options.Count(o => SpokenLanguage.Matches(o.Current.Name, wanted));
                Log.Write(similar > 1
                    ? $"Caption language: '{wanted}' matches {similar} languages in Teams; pick one with its region, e.g. '{options.First(o => SpokenLanguage.Matches(o.Current.Name, wanted)).Current.Name}'."
                    : $"Caption language: Teams has no '{wanted}' (it lists {options.Count} languages, e.g. '{options.FirstOrDefault()?.Current.Name}').");
                _languageAttempts = MaxLanguageAttempts;
                return false;
            }

            chosen = choice.Current.Name;
            buttonsBefore = ButtonKeys(doc);
            Press(choice);
            pressed = true;
            _captionsRebuiltAt = DateTime.UtcNow; // Teams is about to rebuild the captions panel
            Log.Write($"Caption language: chose {chosen} (was {current}).");
        }
        finally
        {
            // Leave the menus alone once a language is chosen: Teams closes them and opens its
            // confirmation, and collapsing them at that moment can dismiss the confirmation.
            if (!pressed)
            {
                Thread.Sleep(300);
                CloseMenu(item);
                CloseMenu(gear);
            }
        }

        // Once Teams' confirmation is answered the change goes through (it takes Teams a few seconds
        // to show it), so don't open the menu again just to check: one menu per change is enough.
        if (ConfirmIfAsked(doc, buttonsBefore))
        {
            Log.Write($"Caption language set to {chosen} (confirmed in Teams).");
            return true;
        }

        // No confirmation recognized: check that Teams took the change. Teams takes a few seconds
        // to apply it (measured: over 2 s).
        string? now = null;
        for (int check = 0; check < 3; check++)
        {
            Thread.Sleep(2500);
            now = ReadSpokenLanguage(doc, gear);
            if (now != null && SpokenLanguage.Matches(now, wanted))
            {
                Log.Write($"Caption language set to {now}.");
                return true;
            }
        }
        Log.Write($"Caption language: Teams still shows '{now ?? "?"}' after choosing {chosen}.");
        return false;
    }

    /// <summary>The spoken language Teams shows now (opens and closes the caption settings menu).</summary>
    private static string? ReadSpokenLanguage(AutomationElement doc, AutomationElement gear)
    {
        try
        {
            CloseMenu(gear); // Activate does nothing on a menu Teams still reports as open
            Thread.Sleep(200);
            Activate(gear);
            var item = WaitFor(() => FindSpokenLanguageItem(doc));
            return item == null ? null : SpokenLanguage.CurrentFromMenuItem(item.Current.Name);
        }
        catch (ElementNotAvailableException)
        {
            return null;
        }
        finally
        {
            CloseMenu(gear);
        }
    }

    /// <summary>
    /// Teams asks before changing the language for everyone. Presses a confirm-like button that
    /// appeared after the choice; logs the new buttons when none of them looks like one.
    /// </summary>
    /// <returns>True if a confirm button was pressed.</returns>
    private static bool ConfirmIfAsked(AutomationElement doc, IReadOnlySet<string> buttonsBefore)
    {
        for (int i = 0; i < 10; i++)
        {
            Thread.Sleep(300);
            var added = doc.FindAll(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>()
                .Where(b => !buttonsBefore.Contains(KeyOf(b)))
                .ToList();
            if (added.Count == 0) continue;

            var confirm = added.FirstOrDefault(b =>
                ConfirmNames.Any(n => b.Current.Name.Equals(n, StringComparison.OrdinalIgnoreCase)));
            if (confirm != null)
            {
                Log.Write($"Caption language: pressed '{confirm.Current.Name}' in Teams' confirmation.");
                Press(confirm);
                return true;
            }
            Log.Write("Caption language: Teams showed new buttons, none of them a known confirm button: " +
                      string.Join(", ", added.Select(b => $"'{b.Current.Name}' [{b.Current.AutomationId}]")));
            return false;
        }
        return false;
    }

    private static IReadOnlySet<string> ButtonKeys(AutomationElement doc) =>
        doc.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
            .Cast<AutomationElement>().Select(KeyOf).ToHashSet();

    private static string KeyOf(AutomationElement e) => string.Join(".", e.GetRuntimeId());

    private static AutomationElement? FindSpokenLanguageItem(AutomationElement doc) =>
        doc.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem))
            .Cast<AutomationElement>()
            .FirstOrDefault(e => SpokenLanguage.IsMenuItem(e.Current.Name));

    /// <summary>The radio items of the open "Meeting spoken language" submenu.</summary>
    private static List<AutomationElement> LanguageOptions(AutomationElement doc)
    {
        var submenu = doc.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Menu))
            .Cast<AutomationElement>()
            .FirstOrDefault(e => SpokenLanguage.IsMenuItem(e.Current.Name));
        if (submenu == null) return [];
        return submenu.FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton))
            .Cast<AutomationElement>().ToList();
    }

    /// <summary>Polls for up to ~2 s, for menus that are still opening.</summary>
    private static T? WaitFor<T>(Func<T?> find) where T : class
    {
        for (int attempt = 0; ; attempt++)
        {
            var found = find();
            if (found != null || attempt >= 10) return found;
            Thread.Sleep(200);
        }
    }

    // --- Diagnostics --------------------------------------------------------------------------

    /// <summary>Text dump of every Teams UI tree, used to adapt the parser if Teams changes its markup.</summary>
    public string DumpTrees()
    {
        var sb = new StringBuilder();
        var docs = FindTeamsDocuments();
        sb.AppendLine($"Teams Captions Saver UI dump - {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"Teams running: {IsTeamsRunning()}, documents: {docs.Count}");
        foreach (var (hwnd, root, title) in docs)
        {
            sb.AppendLine();
            sb.AppendLine($"=== Window '{title}' (hwnd {hwnd}) ===");
            try
            {
                var tree = ToNode(root.GetUpdatedCache(_subtreeRequest));
                var hangupFound = FindHangup(tree) != null;
                var container = FindCaptionsContainer(tree, hangupFound);
                sb.AppendLine($"Leave button found: {hangupFound}; on hold: {MeetingSelector.IsOnHold(tree)}; captions region: " +
                              (container == null ? "not found" : $"'{container.Name}' id='{container.AutomationId}'"));
                if (container != null)
                    foreach (var c in CaptionParser.Parse(container))
                        sb.AppendLine($"  parsed -> {c.Speaker}: {c.Text}");
                DumpNode(sb, tree, 0);
            }
            catch (Exception ex)
            {
                sb.AppendLine($"(failed: {ex.Message})");
            }
        }
        return sb.ToString();
    }

    private static void DumpNode(StringBuilder sb, UiNode n, int depth)
    {
        var name = n.Name.Length > 120 ? n.Name[..120] + "…" : n.Name;
        var cls = n.ClassName.Length > 80 ? n.ClassName[..80] + "…" : n.ClassName;
        sb.Append(' ', depth * 2)
          .Append('[').Append(n.ControlType).Append(']')
          .Append(name.Length > 0 ? $" name=\"{name.ReplaceLineEndings(" ")}\"" : "")
          .Append(n.AutomationId.Length > 0 ? $" id=\"{n.AutomationId}\"" : "")
          .Append(cls.Length > 0 ? $" class=\"{cls}\"" : "")
          .AppendLine();
        foreach (var c in n.Children) DumpNode(sb, c, depth + 1);
    }

    // --- UIA -> UiNode ------------------------------------------------------------------------

    /// <summary>
    /// UiNode that remembers the RuntimeId of the UIA element it was built from, so the live element
    /// can be looked up (<see cref="ToLive"/>). It deliberately holds no element: see _subtreeRequest.
    /// </summary>
    internal sealed class SourceNode : UiNode
    {
        public int[]? RuntimeId { get; init; }
    }

    private static UiNode ToNode(AutomationElement e)
    {
        var children = new List<UiNode>();
        AutomationElementCollection? cachedChildren = null;
        try { cachedChildren = e.CachedChildren; } catch (InvalidOperationException) { }
        if (cachedChildren != null)
            foreach (AutomationElement child in cachedChildren)
                children.Add(ToNode(child));

        var runtimeId = e.GetCachedPropertyValue(AutomationElement.RuntimeIdProperty) as int[];
        var controlType = e.GetCachedPropertyValue(AutomationElement.ControlTypeProperty) as ControlType;
        return new SourceNode
        {
            RuntimeId = runtimeId,
            Key = runtimeId == null ? Guid.NewGuid().ToString("N") : string.Join(".", runtimeId),
            Name = e.GetCachedPropertyValue(AutomationElement.NameProperty) as string ?? "",
            ClassName = e.GetCachedPropertyValue(AutomationElement.ClassNameProperty) as string ?? "",
            AutomationId = e.GetCachedPropertyValue(AutomationElement.AutomationIdProperty) as string ?? "",
            ControlType = controlType?.ProgrammaticName.Replace("ControlType.", "") ?? "",
            Children = children,
        };
    }

    private static bool IsAlive(AutomationElement e)
    {
        try
        {
            _ = e.Current.ControlType;
            return true;
        }
        catch (ElementNotAvailableException)
        {
            return false;
        }
        catch (COMException)
        {
            return false;
        }
    }
}
