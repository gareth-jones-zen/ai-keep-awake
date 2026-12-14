using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using WinBackground;

namespace AiKeepAwake;

/// <summary>The Claude Code hook: writes or clears this session's lease. Claude Code runs it on every prompt and
/// tool call, as `ai-keep-awake-background.exe hook busy|stop|substop|idle|end [--dir FOLDER] [--lease SECONDS]
/// [--bg-lease SECONDS]`.
///
/// It reads the hook's JSON from stdin and keeps one small file per session, {"until": epoch, "bg": bool, ...},
/// in FOLDER (default %LOCALAPPDATA%\ai-keep-awake\leases). The watcher keeps the laptop awake while any file's
/// "until" is in the future.
///
///     busy     UserPromptSubmit, PreToolUse, SubagentStart: a lease of --lease seconds (15 minutes). Skipped if
///              renewed under a minute ago, so a burst of tool calls costs one write. While the session's
///              background work is open (below), the full background allowance instead.
///     stop     Stop: if background_tasks has anything still running, the session's background work is open: a
///              background lease of --bg-lease seconds (120 minutes), with a count of the tasks per type.
///              Otherwise nothing is in flight and the turn is over, so the lease goes.
///     substop  SubagentStop: its background_tasks is the whole session's. With anything in flight besides the
///              stopping agent itself, as a stop with background work; otherwise as busy (the main session's own
///              Stop decides, or a foreground sub-agent finishing would clear the lease of a turn still working),
///              except that open background work is over: the lease becomes an ordinary one.
///     idle     Notification idle_prompt and StopFailure: the lease goes, unless background work is open.
///     end      SessionEnd: the lease goes.
///
/// A session's background work stays open, "bg": true, until Claude Code says nothing is in flight (a Stop with an
/// empty list, or a SubagentStop with nothing but the stopping agent), the task notifications reaching the session
/// report the last of the listed tasks finished, or the session ends; not until the lease lapses: a long, silent
/// background command fires no hook at all, so a lease that had lapsed is reopened as a background one by the
/// session's next event. The lease's "tasks" is a count per type ({"shell": 1, "subagent": 1}), and "ids" the type
/// of each listed task by Claude Code's task id, never a command or a description. A monitor an MCP server runs
/// (such as the comment watch on a published artifact, open until the session ends) isn't counted.
///
/// Rules for a hook, all kept here: it always exits 0, prints nothing (Claude Code reads a hook's stdout as
/// context or a decision), never waits on anything, and never reads the settings file (so it starts fast).
/// AI_KEEP_AWAKE=0 turns it off.</summary>
public static class Hook
{
    public const int Lease = 15 * 60, BgLease = 120 * 60, RenewAfter = 60;
    public const string Agent = "claude-code";
    public const string OffSwitch = "AI_KEEP_AWAKE";

    private static readonly HashSet<string> Done =
    [
        "completed", "complete", "done", "finished", "failed", "error", "killed", "stopped", "cancelled", "canceled",
        "exited", "succeeded",
    ];

    public static string DefaultDir(Func<string, string?> env)
    {
        var local = env("LOCALAPPDATA");
        var root = !string.IsNullOrEmpty(local)
            ? local
            : Path.Combine(PyPath.ExpandUser("~", env), ".local", "state");
        return Path.Combine(root, "ai-keep-awake", "leases");
    }

    /// <summary>(action, folder, lease, bgLease) from the arguments, with the defaults for anything missing.</summary>
    public static (string Action, string? Folder, long Lease, long BgLease) Parse(IReadOnlyList<string> argv)
    {
        var action = argv.Count > 0 ? argv[0] : "";
        string? folder = null;
        long lease = Lease, bgLease = BgLease;
        for (var i = 1; i + 1 < argv.Count; i += 2)
        {
            var (name, value) = (argv[i], argv[i + 1]);
            if (name == "--dir")
                folder = value;
            else if (name == "--lease")
                lease = Py.Int(JsonValue.Create(value));
            else if (name == "--bg-lease")
                bgLease = Py.Int(JsonValue.Create(value));
        }
        return (action, folder, lease, bgLease);
    }

    /// <summary>The most task ids a lease keeps (beyond that, a task is still counted, just not by id).</summary>
    public const int MaxIds = 200;

    /// <summary>Whether Stop's (or SubagentStop's) background_tasks still has anything working, leaving out the
    /// task whose id is except (the stopping agent's own entry at a SubagentStop).</summary>
    public static bool InFlight(JsonNode? tasks, string? except = null) => Counts(tasks, except).Count > 0;

    /// <summary>What background_tasks has in flight, as a count per type. The docs show only "running", so anything
    /// not plainly finished counts. Only the type is kept: never the command or the description.</summary>
    public static SortedDictionary<string, long> Counts(JsonNode? tasks, string? except = null) =>
        Entries(tasks, except).Counts;

    /// <summary>What background_tasks has in flight: a count per type, and the type of each task that has an id
    /// (cut down by SafeId), so a task notification naming one can take it off. Left out: anything plainly finished,
    /// the task whose id is except, and a monitor an MCP server runs (one with a "server": the comment watch Claude
    /// Code keeps on an artifact the session published, open until the session ends, is one), which waits on
    /// someone else rather than doing work on this computer.</summary>
    public static (SortedDictionary<string, long> Counts, SortedDictionary<string, string> Ids) Entries(JsonNode? tasks,
        string? except = null)
    {
        var counts = new SortedDictionary<string, long>(StringComparer.Ordinal);
        var ids = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (tasks is not JsonArray list)
            return (counts, ids);
        foreach (var task in list)
        {
            var type = "task";
            if (task is JsonObject item)
            {
                if (Done.Contains(item.TryGetPropertyValue("status", out var status) ? Py.Str(status).ToLowerInvariant() : "running"))
                    continue;
                var id = Text(item["id"]);
                if (!string.IsNullOrEmpty(except) && id == except)
                    continue;
                type = BackgroundTasks.TypeName(item["type"]);
                if (type == "monitor" && !string.IsNullOrWhiteSpace(Text(item["server"])))
                    continue;
                if (SafeId(id) is { } safe && ids.Count < MaxIds)
                    ids[safe] = type;
            }
            counts[type] = counts.GetValueOrDefault(type) + 1;
        }
        return (counts, ids);
    }

    /// <summary>A task id as the lease keeps it: letters, digits, '-' and '_' only, at most 64 characters (Claude
    /// Code's are short random ones, such as "b8t42mfgi" or "a60dedce3c56ef749"); null if there's none, or if it
    /// had anything else in it, so it couldn't match a notification's id anyway.</summary>
    public static string? SafeId(string? id)
    {
        if (string.IsNullOrEmpty(id) || id.Length > 64)
            return null;
        foreach (var c in id)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
                return null;
        }
        return id;
    }

    /// <summary>The ids of tasks a prompt reports finished: each &lt;task-notification&gt; with a &lt;task-id&gt; and
    /// a finished &lt;status&gt; (a command, agent or monitor ending; a monitor's own events carry no status and
    /// don't count), and each &lt;agent-message from="ID"&gt; that is an agent's hand-back (its final report).
    /// Claude Code delivers these as the prompt of the turn they start, so UserPromptSubmit carries them.</summary>
    public static HashSet<string> Finished(JsonNode? prompt)
    {
        var finished = new HashSet<string>(StringComparer.Ordinal);
        if (Text(prompt) is not { Length: > 0 } text)
            return finished;
        foreach (var block in Blocks(text, "<task-notification>", "</task-notification>"))
        {
            var status = Between(block, "<status>", "</status>")?.Trim().ToLowerInvariant();
            if (status is not null && Done.Contains(status) && SafeId(Between(block, "<task-id>", "</task-id>")?.Trim()) is { } id)
                finished.Add(id);
        }
        foreach (var block in Blocks(text, "<agent-message from=\"", "</agent-message>"))
        {
            var close = block.IndexOf('"');
            if (close > 0 && block.Contains("[Subagent hand-back]", StringComparison.Ordinal)
                && SafeId(block[..close]) is { } id)
                finished.Add(id);
        }
        return finished;
    }

    private static IEnumerable<string> Blocks(string text, string open, string close)
    {
        for (var at = text.IndexOf(open, StringComparison.Ordinal); at >= 0; at = text.IndexOf(open, at, StringComparison.Ordinal))
        {
            at += open.Length;
            var end = text.IndexOf(close, at, StringComparison.Ordinal);
            yield return end < 0 ? text[at..] : text[at..end];
            if (end < 0)
                yield break;
            at = end + close.Length;
        }
    }

    private static string? Between(string text, string open, string close)
    {
        var at = text.IndexOf(open, StringComparison.Ordinal);
        if (at < 0)
            return null;
        at += open.Length;
        var end = text.IndexOf(close, at, StringComparison.Ordinal);
        return end < 0 ? null : text[at..end];
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    public static string SafeName(string session)
    {
        var name = new StringBuilder();
        var count = 0;
        foreach (var rune in session.EnumerateRunes())
        {
            if (Rune.IsLetter(rune) || Rune.IsNumber(rune) || rune.Value is '-' or '_')
            {
                if (count++ == 100)
                    break;
                name.Append(rune.ToString());
            }
        }
        return name.Length > 0 ? name.ToString() : "unknown";
    }

    public static double Now() => (DateTime.UtcNow - DateTime.UnixEpoch).TotalSeconds;

    /// <summary>Apply one hook event. Returns what it did ("wrote", "kept", "cleared", "skipped", "off"), for tests.</summary>
    public static string Handle(IReadOnlyList<string> argv, JsonObject data, Func<string, string?>? env = null,
        double? now = null, long? ppid = null)
    {
        env ??= Config.Environment;
        if (env(OffSwitch)?.Trim().ToLowerInvariant() is "0" or "off" or "false" or "no")
            return "off";
        var (action, folder, lease, bgLease) = Parse(argv);
        var time = now ?? Now();
        folder ??= DefaultDir(env);
        var session = data.TryGetPropertyValue("session_id", out var id) ? Py.Str(id) : "unknown";
        var path = Path.Combine(folder, SafeName(session) + ".json");
        var old = ReadOld(path);
        old.TryGetPropertyValue("until", out var untilNode);
        var oldUntil = Py.Truthy(untilNode) ? Py.Float(untilNode) : 0;
        // Background work is open from a Stop (or SubagentStop) with something in flight until a Stop with nothing,
        // or the session's end: a lease that has lapsed meanwhile is still a background one.
        var oldBg = old.TryGetPropertyValue("bg", out var bgNode) && Py.Truthy(bgNode);

        (SortedDictionary<string, long> Counts, SortedDictionary<string, string> Ids)? inFlight = action switch
        {
            "stop" => Entries(data["background_tasks"]),
            "substop" => Entries(data["background_tasks"], Text(data["agent_id"])),
            _ => null,
        };
        var closing = false;
        if (action == "substop" && inFlight!.Value.Counts.Count == 0)
        {
            // Nothing in flight but the stopping agent itself. With the list there, it's Claude Code's word for the
            // whole session, so open background work is over (SubagentStop also fires for Claude Code's own agents,
            // a compaction or a recap, while the session sits idle: it used to renew a stale list for two hours).
            // The lease stays as an ordinary one: a turn may still be working, and its own Stop decides.
            closing = oldBg && data["background_tasks"] is JsonArray;
            action = "busy";
        }

        // A task notification (the prompt of the turn it starts) taking the last of the listed work off closes it
        // too: when that turn ends in an API error there's a StopFailure, not a Stop, to say so.
        JsonObject? left = null;
        if (action == "busy" && oldBg && !closing && old["ids"] is JsonObject oldIds && Finished(data["prompt"]) is { Count: > 0 } finished)
        {
            var remaining = (old["tasks"] as JsonObject)?.DeepClone() as JsonObject ?? [];
            var ids = (JsonObject)oldIds.DeepClone();
            foreach (var done in finished)
            {
                if (!ids.TryGetPropertyValue(done, out var typeNode))
                    continue;
                ids.Remove(done);
                var type = Text(typeNode) ?? "task";
                var count = remaining[type] is JsonValue value && value.GetValueKind() == JsonValueKind.Number ? Py.Int(value) - 1 : 0;
                if (count > 0)
                    remaining[type] = PyJson.Int(count);
                else
                    remaining.Remove(type);
            }
            if (ids.Count != oldIds.Count)
            {
                if (remaining.Count == 0)
                    closing = true;
                else
                    left = new JsonObject { ["tasks"] = remaining, ["ids"] = ids };
            }
        }

        double until;
        bool bg;
        JsonNode? tasks = null, bgSince = null, taskIds = null;
        if (closing)
            (until, bg) = (time + lease, false);   // an ordinary lease from now, as for any activity
        else if (left is not null)
        {
            (until, bg) = (Math.Max(time + Math.Max(bgLease, lease), oldUntil), true);
            (tasks, taskIds, bgSince) = (left["tasks"], left["ids"], old["bg_since"]);
        }
        else if (action == "busy")
        {
            // Activity. While background work is open it renews the full background allowance (a background
            // subagent's own tool calls land here too, and a silent command may be many minutes from its next
            // event), and the lease never gets shorter.
            var length = oldBg ? Math.Max(bgLease, lease) : lease;
            if (oldUntil - time > length - RenewAfter)
                return "skipped";   // renewed under a minute ago
            (until, bg) = (Math.Max(time + length, oldBg ? oldUntil : 0), oldBg);
            if (oldBg)
                (tasks, taskIds, bgSince) = (old["tasks"] as JsonObject, old["ids"] as JsonObject, old["bg_since"]);
        }
        else if (action is "stop" or "substop" && inFlight!.Value.Counts.Count > 0)
        {
            (until, bg) = (Math.Max(time + bgLease, oldBg ? oldUntil : 0), true);
            var counts = new JsonObject();
            foreach (var (type, count) in inFlight.Value.Counts)
                counts[type] = PyJson.Int(count);
            var ids = new JsonObject();
            foreach (var (taskId, type) in inFlight.Value.Ids)
                ids[taskId] = type;
            (tasks, taskIds, bgSince) = (counts, ids, oldBg ? old["bg_since"] : null);
        }
        else if (action == "idle" && oldBg)
            return "kept";
        else if (action is "stop" or "idle" or "end")
        {
            if (!File.Exists(path))
                return "skipped";
            try
            {
                TwiceIfBusy(() => File.Delete(path));
                return "cleared";
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return "skipped";
            }
        }
        else
            return "skipped";

        data.TryGetPropertyValue("cwd", out var cwd);
        data.TryGetPropertyValue("hook_event_name", out var hookEvent);
        var record = new JsonObject
        {
            ["until"] = PyJson.Float(until),
            ["bg"] = bg,
            ["pid"] = PyJson.Int(ppid ?? Processes.ParentId()),
            ["cwd"] = cwd?.DeepClone(),
            ["event"] = hookEvent?.DeepClone(),
            ["at"] = PyJson.Float(time),
            ["agent"] = Agent,
        };
        if (bg)
        {
            record["tasks"] = tasks?.DeepClone() ?? new JsonObject();
            record["bg_since"] = bgSince is JsonValue since && since.GetValueKind() == JsonValueKind.Number
                ? since.DeepClone() : PyJson.Float(time);
            if (taskIds is JsonObject { Count: > 0 })
                record["ids"] = taskIds.DeepClone();
        }
        Directory.CreateDirectory(folder);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, PyJson.Dump(record), new UTF8Encoding(false));
        try
        {
            TwiceIfBusy(() => File.Move(temp, path, overwrite: true));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { File.Delete(temp); } catch (Exception again) when (again is IOException or UnauthorizedAccessException) { }
            throw;
        }
        return "wrote";
    }

    /// <summary>How long the hook waits before its one retry of a replace or delete that something had open.</summary>
    private static readonly TimeSpan RetryPause = TimeSpan.FromMilliseconds(100);

    /// <summary>Do it, and if the file was busy (another reader that didn't share delete, a scanner), once more
    /// after a moment. A lease that couldn't be cleared would keep the laptop awake for up to two hours after
    /// the turn ended; one short wait on that rare path is worth it.</summary>
    private static void TwiceIfBusy(Action action)
    {
        try
        {
            action();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Thread.Sleep(RetryPause);
            action();
        }
    }

    private static JsonObject ReadOld(string path)
    {
        try
        {
            var text = PyJson.ReadStrict(path);
            return PyJson.Parse(text) as JsonObject ?? [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException
                                          or DecoderFallbackException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>What both programs run for `hook ...`: never fails, never prints, always 0.</summary>
    public static int Main(IReadOnlyList<string> argv, Stream? stdin = null, Func<string, string?>? env = null)
    {
        try
        {
            using var input = stdin ?? Console.OpenStandardInput();
            using var buffer = new MemoryStream();
            input.CopyTo(buffer);
            var text = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
            var data = PyJson.Parse(text.Length > 0 ? text : "{}") as JsonObject ?? [];
            Handle(argv, data, env);
        }
        catch (Exception)
        {
            // a hook must never fail the session it's watching
        }
        return 0;
    }
}
