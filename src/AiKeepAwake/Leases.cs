using System.Text.Json.Nodes;
using WinBackground;

namespace AiKeepAwake;

/// <summary>One lease, as the hook (a Claude Code session) or the "keep awake now" control wrote it.</summary>
/// <param name="Kind">"claude" for a Claude Code session (a lease without a kind is one); "manual" for Keep awake now.</param>
/// <param name="UntilOff">A manual lease kept until it's turned off (renewed by the tray, whose process it records).</param>
/// <param name="Tasks">A background lease's work in flight, as a count per type ({"shell": 1, "subagent": 1}); null in a
/// lease without them (not background, or written before 1.5.0).</param>
/// <param name="BgSince">When the session's background work was first seen in flight.</param>
/// <param name="At">When the session's last event was (the hook's "at").</param>
public sealed record Lease(string Session, double Until, bool Bg, long? Pid, string? Cwd, string? Event, string Path,
    string Kind = Lease.Claude, bool UntilOff = false, IReadOnlyDictionary<string, long>? Tasks = null, double? BgSince = null,
    double? At = null)
{
    public const string Claude = "claude", Manual = "manual";

    public bool IsManual => Kind == Manual;

    /// <summary>What a background session is waiting on, in words ("1 agent, 1 command"); "" if the lease doesn't say.</summary>
    public string Waiting => BackgroundTasks.Text(Tasks);
}

/// <summary>The background work a lease lists: a count per task type, never a command or a description.</summary>
public static class BackgroundTasks
{
    /// <summary>The types said first, in this order; the rest follow by name.</summary>
    private static readonly string[] First = ["subagent", "shell", "monitor"];

    /// <summary>A task's type as the lease keeps it: lower case, letters, digits, spaces, '-' and '_' only, at most 24
    /// characters, so nothing but a type's name can get into the lease; "task" if there's none.</summary>
    public static string TypeName(JsonNode? type)
    {
        var text = type is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : "";
        var name = new string(text.Where(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '-' or '_').Take(24).ToArray()).Trim().ToLowerInvariant();
        return name.Length > 0 ? name : "task";
    }

    /// <summary>"1 agent, 1 command" for {"shell": 1, "subagent": 1}; "" for none.</summary>
    public static string Text(IReadOnlyDictionary<string, long>? tasks)
    {
        if (tasks is null)
            return "";
        var parts = tasks.Where(pair => pair.Value > 0)
            .OrderBy(pair => Array.IndexOf(First, pair.Key) is var at and >= 0 ? at : First.Length)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => $"{pair.Value} {Noun(pair.Key)}{(pair.Value == 1 ? "" : "s")}");
        return string.Join(", ", parts);
    }

    private static string Noun(string type) => type switch
    {
        "subagent" => "agent",
        "shell" => "command",
        "monitor" or "workflow" or "teammate" or "cloud session" or "task" => type,
        "mcp task" => "MCP task",
        _ => $"{type} task",
    };
}

/// <summary>Reading the leases the hook writes: one JSON file per Claude Code session.</summary>
public static class Leases
{
    public const double StaleAfter = 24 * 3600;   // an expired lease file is deleted after a day; it's kept that long for `status`

    private static readonly EnumerationOptions Glob = new()
    {
        MatchType = MatchType.Simple,
        MatchCasing = MatchCasing.CaseInsensitive,
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
    };

    private static IEnumerable<string> Files(string folder, string pattern)
    {
        try
        {
            return Directory.GetFiles(folder, pattern, Glob).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception error) when (error is DirectoryNotFoundException or IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static List<Lease> Read(string folder)
    {
        var found = new List<Lease>();
        foreach (var path in Files(folder, "*.json"))
        {
            try
            {
                if (PyJson.Parse(PyJson.ReadStrict(path)) is not JsonObject data)
                    continue;
                data.TryGetPropertyValue("until", out var until);
                var hasUntil = data.ContainsKey("until");
                data.TryGetPropertyValue("bg", out var bg);
                data.TryGetPropertyValue("pid", out var pid);
                data.TryGetPropertyValue("cwd", out var cwd);
                data.TryGetPropertyValue("event", out var hookEvent);
                data.TryGetPropertyValue("kind", out var kind);
                data.TryGetPropertyValue("until_off", out var untilOff);
                data.TryGetPropertyValue("bg_since", out var bgSince);
                data.TryGetPropertyValue("at", out var at);
                found.Add(new Lease(
                    System.IO.Path.GetFileNameWithoutExtension(path),
                    hasUntil ? Py.Float(until) : 0,
                    Py.Truthy(bg),
                    Py.Truthy(pid) ? Py.Int(pid) : null,
                    cwd is null ? null : Py.Str(cwd),
                    hookEvent is null ? null : Py.Str(hookEvent),
                    path,
                    kind is JsonValue k && k.GetValueKind() == System.Text.Json.JsonValueKind.String ? k.GetValue<string>() : Lease.Claude,
                    Py.Truthy(untilOff),
                    Tasks(data),
                    Number(bgSince),
                    Number(at)));
            }
            catch (Exception)
            {
                // unreadable, or not a lease: not one
            }
        }
        return found;
    }

    private static double? Number(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.Number ? Py.Float(node) : null;

    /// <summary>A lease file's "tasks" (a count per type); null if it has none, as a file written before 1.5.0.</summary>
    private static Dictionary<string, long>? Tasks(JsonObject data)
    {
        if (!data.TryGetPropertyValue("tasks", out var node) || node is not JsonObject tasks)
            return null;
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (type, count) in tasks)
        {
            if (Number(count) is { } number && number >= 1)
                counts[BackgroundTasks.TypeName(JsonValue.Create(type))] = (long)number;
        }
        return counts;
    }

    /// <summary>Leases that haven't expired, and (with checkPid) whose Claude Code process is still running.</summary>
    public static List<Lease> Live(string folder, double? now = null, bool checkPid = true, Func<long, bool>? alive = null) =>
        Live(Read(folder), now, checkPid, alive);

    /// <summary>The live ones of leases already read.</summary>
    public static List<Lease> Live(IEnumerable<Lease> leases, double? now = null, bool checkPid = true, Func<long, bool>? alive = null)
    {
        var time = now ?? Hook.Now();
        alive ??= PidAlive;
        return leases.Where(lease => lease.Until > time && (!checkPid || lease.Pid is null || alive(lease.Pid.Value))).ToList();
    }

    /// <summary>Delete lease files that expired over a day ago, and leftover temporary files. Returns how many.</summary>
    public static int Tidy(string folder, double? now = null)
    {
        var time = now ?? Hook.Now();
        var gone = 0;
        foreach (var lease in Read(folder))
        {
            if (lease.Until < time - StaleAfter)
            {
                File.Delete(lease.Path);
                gone++;
            }
        }
        foreach (var temp in Files(folder, "*.tmp"))
        {
            try
            {
                var modified = (File.GetLastWriteTimeUtc(temp) - DateTime.UnixEpoch).TotalSeconds;
                if (modified < time - 3600)
                {
                    File.Delete(temp);
                    gone++;
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        return gone;
    }

    public static int Clear(string folder)
    {
        var gone = 0;
        foreach (var path in Files(folder, "*.json"))
        {
            File.Delete(path);
            gone++;
        }
        return gone;
    }

    /// <summary>Whether a process is running; when in doubt, true.</summary>
    public static bool PidAlive(long pid) => Processes.Alive(pid);
}
