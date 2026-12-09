using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TeamsCaptionsSaver.Desktop.Models;

namespace TeamsCaptionsSaver.Desktop.Summary;

/// <summary>Claude's answer to one message, with what it cost.</summary>
public sealed record ClaudeReply(
    string Text, bool IsError, int InputTokens, int CachedTokens, int OutputTokens, double CostUsd, TimeSpan Duration,
    int Turns = 1)
{
    /// <summary>Claude used a tool (looked in the documentation) for this answer.</summary>
    public bool UsedTools => Turns > 1;

    /// <summary>Everything Claude read for this answer (new + cached).</summary>
    public int TotalInput => InputTokens + CachedTokens;
}

/// <summary>
/// One Claude Code conversation kept open in a background process (<c>claude -p</c> with streaming JSON in
/// and out), so every message continues the same conversation and the earlier part is read from the
/// prompt cache. No tools, no settings, no project files: it only reads the text it's sent.
/// </summary>
public sealed class ClaudeSession : IDisposable
{
    private readonly Process _process;
    private readonly SemaphoreSlim _busy = new(1, 1);
    private TaskCompletionSource<ClaudeReply>? _pending;
    private readonly StringBuilder _stderr = new();

    public string Model { get; }

    private ClaudeSession(Process process, string model)
    {
        _process = process;
        Model = model;
    }

    public bool HasExited
    {
        get
        {
            try { return _process.HasExited; }
            catch (InvalidOperationException) { return true; }
        }
    }

    /// <summary>Starts Claude Code; throws if it can't be found or started.</summary>
    /// <param name="docsFolder">A folder Claude may read with Read, Grep and Glob; null = no tools at all.</param>
    public static ClaudeSession Start(string claudePath, string model, string systemPrompt, string? docsFolder = null)
    {
        // An empty folder of its own: Claude Code reads no CLAUDE.md or project settings from it.
        var folder = Path.Combine(AppSettings.AppDataFolder, "claude");
        Directory.CreateDirectory(folder);
        var promptFile = Path.Combine(folder, "summary-prompt.txt");
        File.WriteAllText(promptFile, systemPrompt);

        var psi = new ProcessStartInfo(claudePath)
        {
            WorkingDirectory = folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        var args = new List<string>
        {
            "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
            "--model", model, "--effort", "low",
            "--setting-sources", "", "--strict-mcp-config", "--disable-slash-commands",
            "--no-session-persistence", "--system-prompt-file", promptFile,
        };
        if (docsFolder == null)
        {
            args.AddRange(["--tools", ""]);
        }
        else
        {
            // Read-only tools on the documentation folder, allowed without asking; anything else is refused.
            args.AddRange(["--tools", "Read,Grep,Glob", "--allowedTools", "Read", "Grep", "Glob",
                "--add-dir", docsFolder, "--permission-prompts", "none"]);
        }
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        // Started from inside a Claude Code session (or its desktop app), the app inherits variables that
        // would make this one act as that session's child. It should be a session of its own.
        foreach (var name in psi.Environment.Keys.Where(k => k.StartsWith("CLAUDE", StringComparison.OrdinalIgnoreCase)).ToList())
            psi.Environment.Remove(name);

        var process = Process.Start(psi) ?? throw new InvalidOperationException("Claude Code didn't start.");
        var session = new ClaudeSession(process, model);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (session._stderr) if (session._stderr.Length < 4000) session._stderr.AppendLine(e.Data);
        };
        process.BeginErrorReadLine();
        _ = Task.Run(session.ReadOutput);
        return session;
    }

    /// <summary>Sends one message and waits for Claude's whole answer.</summary>
    public async Task<ClaudeReply> SendAsync(string text, TimeSpan timeout)
    {
        await _busy.WaitAsync();
        try
        {
            if (HasExited) throw new InvalidOperationException("Claude Code has stopped. " + Stderr());
            var pending = _pending = new TaskCompletionSource<ClaudeReply>(TaskCreationOptions.RunContinuationsAsynchronously);
            var message = new JsonObject
            {
                ["type"] = "user",
                ["message"] = new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                },
            };
            await _process.StandardInput.WriteLineAsync(message.ToJsonString());
            await _process.StandardInput.FlushAsync();

            var finished = await Task.WhenAny(pending.Task, Task.Delay(timeout));
            if (finished != pending.Task)
            {
                Kill();
                throw new TimeoutException($"Claude didn't answer within {timeout.TotalSeconds:0} s.");
            }
            return await pending.Task;
        }
        finally
        {
            _pending = null;
            _busy.Release();
        }
    }

    private async Task ReadOutput()
    {
        try
        {
            string? line;
            while ((line = await _process.StandardOutput.ReadLineAsync()) != null)
            {
                if (ParseResult(line) is { } reply) _pending?.TrySetResult(reply);
            }
        }
        catch (Exception ex)
        {
            _pending?.TrySetException(ex);
            return;
        }
        _pending?.TrySetException(new InvalidOperationException("Claude Code stopped. " + Stderr()));
    }

    /// <summary>Reads the "result" line Claude Code writes when an answer is complete; null for other lines.</summary>
    internal static ClaudeReply? ParseResult(string line)
    {
        JsonNode? node;
        try { node = JsonNode.Parse(line); }
        catch (JsonException) { return null; }
        if (node?["type"]?.GetValue<string>() != "result") return null;

        static int Int(JsonNode? n) => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : 0;
        var usage = node["usage"];
        double cost = node["total_cost_usd"] is JsonValue c && c.TryGetValue<double>(out var d) ? d : 0;
        return new ClaudeReply(
            Text: node["result"]?.GetValue<string>() ?? "",
            IsError: node["is_error"] is JsonValue e && e.TryGetValue<bool>(out var isError) && isError,
            InputTokens: Int(usage?["input_tokens"]) + Int(usage?["cache_creation_input_tokens"]),
            CachedTokens: Int(usage?["cache_read_input_tokens"]),
            OutputTokens: Int(usage?["output_tokens"]),
            CostUsd: cost,
            Duration: TimeSpan.FromMilliseconds(Int(node["duration_ms"])),
            Turns: Math.Max(1, Int(node["num_turns"])));
    }

    private string Stderr()
    {
        lock (_stderr) return _stderr.ToString().Trim();
    }

    private void Kill()
    {
        try { if (!_process.HasExited) _process.Kill(entireProcessTree: true); }
        catch (Exception) { /* already gone */ }
    }

    public void Dispose()
    {
        try { _process.StandardInput.Close(); } // ends the conversation: Claude Code exits on its own
        catch (Exception) { }
        if (!_process.WaitForExit(2000)) Kill();
        _process.Dispose();
    }
}

/// <summary>Finds the Claude Code executable.</summary>
public static class ClaudeCli
{
    public static string? Find(string configured)
    {
        if (configured.Trim().Length > 0) return File.Exists(configured.Trim()) ? configured.Trim() : null;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var candidates = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir.Trim('"'), "claude.exe"))
            .Append(Path.Combine(home, ".local", "bin", "claude.exe"));
        foreach (var path in candidates)
        {
            try { if (File.Exists(path)) return path; }
            catch (Exception) { /* a bad PATH entry */ }
        }

        // The copy the Claude desktop app keeps: ...\Claude-Data\<account>\claude-code\<version>\<build>\claude.exe
        try
        {
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
            if (!Directory.Exists(data)) return null;
            return Directory.EnumerateDirectories(data)
                .Select(account => Path.Combine(account, "claude-code"))
                .Where(Directory.Exists)
                .SelectMany(dir => Directory.EnumerateFiles(dir, "claude.exe", SearchOption.AllDirectories))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
