using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace AiKeepAwake.Tests;

public class HookTests : Temp
{
    private string RunHook(string action, JsonObject? data = null, double now = Now, Dictionary<string, string>? env = null,
        params string[] extra)
    {
        var payload = new JsonObject { ["session_id"] = "s1", ["hook_event_name"] = "X" };
        foreach (var (key, value) in data ?? [])
            payload[key] = value?.DeepClone();
        var argv = new List<string> { action, "--dir", LeasesDir };
        argv.AddRange(extra);
        return Hook.Handle(argv, payload, name => env?.GetValueOrDefault(name), now, ppid: 42);
    }

    private static JsonObject Tasks(params JsonObject[] tasks)
    {
        var list = new JsonArray();
        foreach (var task in tasks)
            list.Add((JsonNode)task);
        return new JsonObject { ["background_tasks"] = list };
    }

    private static JsonObject Running => new() { ["status"] = "running" };

    private double Until() => LeaseFile()!["until"]!.GetValue<double>();

    [Fact]
    public void A_lease_being_read_can_still_be_cleared()
    {
        RunHook("busy");
        var path = Path.Combine(LeasesDir, "s1.json");
        // The watcher reads leases sharing write and delete, so the hook's delete goes through while it reads.
        // (Replacing a file needs it closed whoever shares what, so a replace is retried: the tests below.)
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            Assert.Equal("cleared", RunHook("stop", now: Now + 10));
        Assert.Null(LeaseFile());
        RunHook("busy");
        Assert.Single(Leases.Read(LeasesDir));   // and the watcher's read itself works
    }

    [Fact]
    public void A_lease_held_for_a_moment_is_cleared_on_the_retry()
    {
        RunHook("busy");
        var path = Path.Combine(LeasesDir, "s1.json");
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);   // as File.ReadAllBytes holds it
        var release = new Thread(() =>
        {
            Thread.Sleep(10);
            held.Dispose();
        });
        release.Start();
        Assert.Equal("cleared", RunHook("stop", now: Now + 10));
        release.Join();
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void A_lease_held_for_a_moment_is_replaced_on_the_retry()
    {
        RunHook("busy");
        var path = Path.Combine(LeasesDir, "s1.json");
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var release = new Thread(() =>
        {
            Thread.Sleep(10);
            held.Dispose();
        });
        release.Start();
        Assert.Equal("wrote", RunHook("busy", now: Now + 120));
        release.Join();
        Assert.Equal(Now + 120 + Hook.Lease, Until());
        Assert.Empty(Directory.GetFiles(LeasesDir, "*.tmp"));
    }

    [Fact]
    public void Busy_writes_a_fifteen_minute_lease()
    {
        Assert.Equal("wrote", RunHook("busy"));
        var lease = LeaseFile()!;
        Assert.Equal(Now + 900, lease["until"]!.GetValue<double>());
        Assert.False(lease["bg"]!.GetValue<bool>());
        Assert.Equal(42, lease["pid"]!.GetValue<long>());
    }

    [Fact]
    public void Busy_is_skipped_if_renewed_under_a_minute_ago()
    {
        RunHook("busy");
        Assert.Equal("skipped", RunHook("busy", now: Now + 30));
        Assert.Equal(Now + 900, Until());
        Assert.Equal("wrote", RunHook("busy", now: Now + 61));
        Assert.Equal(Now + 61 + 900, Until());
    }

    [Fact]
    public void Stop_with_nothing_in_flight_clears()
    {
        RunHook("busy");
        Assert.Equal("cleared", RunHook("stop", Tasks()));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void Stop_with_only_finished_tasks_clears()
    {
        RunHook("busy");
        RunHook("stop", Tasks(new JsonObject { ["id"] = "1", ["status"] = "completed" }));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void Stop_with_background_work_sets_a_background_lease()
    {
        RunHook("busy");
        RunHook("stop", Tasks(new JsonObject { ["id"] = "t", ["type"] = "shell", ["status"] = "running" }), now: Now + 5);
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 5 + 7200, lease["until"]!.GetValue<double>());
        Assert.Equal("{\"shell\":1}", lease["tasks"]!.ToJsonString());
        Assert.Equal(Now + 5, lease["bg_since"]!.GetValue<double>());
    }

    [Fact]
    public void Idle_prompt_does_not_clear_a_background_lease()
    {
        RunHook("stop", Tasks(Running));
        Assert.Equal("kept", RunHook("idle", now: Now + 60));
        Assert.True(LeaseFile()!["bg"]!.GetValue<bool>());
    }

    [Fact]
    public void Idle_clears_a_foreground_lease()
    {
        RunHook("busy");
        Assert.Equal("cleared", RunHook("idle"));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void End_clears_even_a_background_lease()
    {
        RunHook("stop", Tasks(Running));
        Assert.Equal("cleared", RunHook("end"));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void Activity_during_background_work_renews_the_full_allowance()
    {
        RunHook("stop", Tasks(new JsonObject { ["id"] = "t", ["type"] = "shell", ["status"] = "running" }));
        Assert.Equal("skipped", RunHook("busy", now: Now + 30));      // renewed under a minute ago
        Assert.Equal("wrote", RunHook("busy", now: Now + 61));
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 61 + 7200, lease["until"]!.GetValue<double>());   // 120 minutes, not 15
        Assert.Equal("{\"shell\":1}", lease["tasks"]!.ToJsonString());       // what it's waiting on is kept
        Assert.Equal(Now, lease["bg_since"]!.GetValue<double>());
    }

    [Fact]
    public void A_lapsed_background_lease_is_reopened_by_the_next_event()
    {
        // 4 Dec 2026: once the lease had lapsed the session was no longer "background", so each later event wrote
        // an ordinary lease that idle_prompt cleared a minute later.
        RunHook("stop", Tasks(new JsonObject { ["id"] = "t", ["type"] = "shell", ["status"] = "running" }));
        var later = Now + 7200 + 3000;
        Assert.Equal("kept", RunHook("idle", now: later - 60));       // lapsed, and still not cleared
        Assert.Equal("wrote", RunHook("busy", now: later));
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal(later + 7200, lease["until"]!.GetValue<double>());
        Assert.Equal("{\"shell\":1}", lease["tasks"]!.ToJsonString());
        Assert.Equal("kept", RunHook("idle", now: later + 60));
        Assert.Equal("cleared", RunHook("stop", Tasks(), now: later + 120));   // only Claude Code closes it
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void The_allowance_is_never_shortened()
    {
        RunHook("stop", Tasks(Running));
        // Hooks installed with a shorter allowance (or a Stop a moment later) never bring "until" back.
        Assert.Equal("skipped", RunHook("busy", now: Now + 120, extra: ["--bg-lease", "600"]));
        Assert.Equal(Now + 7200, Until());
        RunHook("stop", Tasks(Running), now: Now + 180, extra: ["--bg-lease", "600"]);
        Assert.Equal(Now + 7200, Until());
        RunHook("substop", Tasks(Running), now: Now + 240, extra: ["--bg-lease", "600"]);
        Assert.Equal(Now + 7200, Until());
        RunHook("busy", now: Now + 7000, extra: ["--bg-lease", "600"]);
        Assert.Equal(Now + 7000 + 900, Until());                      // and never less than an ordinary lease
        Assert.True(LeaseFile()!["bg"]!.GetValue<bool>());
    }

    // ---- The hooks' JSON, in the shapes Claude Code 2.1.337 sent (captured 7 Dec 2026 from a background command,
    // and a background agent that starts a background command and ends its turn; ids, paths and wording replaced).

    private static JsonObject Json(string text) => (JsonObject)JsonNode.Parse(text)!;

    /// <summary>The main session's turn ends with a background agent in flight.</summary>
    private static JsonObject StopWithAgent => Json("""
        {"session_id": "s1", "cwd": "C:\\work\\my-right-hand", "hook_event_name": "Stop",
         "background_tasks": [
           {"id": "agent-01", "type": "subagent", "status": "running", "description": "Run the transcription benchmark",
            "agent_type": "general-purpose"}]}
        """);

    /// <summary>A background command alone.</summary>
    private static JsonObject StopWithShell => Json("""
        {"session_id": "s1", "cwd": "C:\\work\\my-right-hand", "hook_event_name": "Stop",
         "background_tasks": [
           {"id": "shell-01", "type": "shell", "status": "running", "description": "Transcribe four meetings",
            "command": "bench.exe --secret-flag meetings"}]}
        """);

    /// <summary>The agent ends its turn to wait on its own background command and a monitor: the list is the whole
    /// session's, the agent itself (still running) included. A sub-agent's events carry the parent's session id.</summary>
    private static JsonObject SubagentStopWaiting => Json("""
        {"session_id": "s1", "cwd": "C:\\work\\my-right-hand", "hook_event_name": "SubagentStop",
         "agent_id": "agent-01", "agent_type": "general-purpose",
         "background_tasks": [
           {"id": "agent-01", "type": "subagent", "status": "running", "description": "Run the transcription benchmark",
            "agent_type": "general-purpose"},
           {"id": "shell-01", "type": "shell", "status": "running", "description": "Transcribe four meetings",
            "command": "bench.exe --secret-flag meetings"},
           {"id": "monitor-01", "type": "monitor", "status": "running", "description": "Watch results.json"}]}
        """);

    /// <summary>A foreground sub-agent finishing mid-turn: nothing in flight but itself.</summary>
    private static JsonObject SubagentStopAlone => Json("""
        {"session_id": "s1", "cwd": "C:\\work\\my-right-hand", "hook_event_name": "SubagentStop",
         "agent_id": "agent-01", "agent_type": "general-purpose",
         "background_tasks": [
           {"id": "agent-01", "type": "subagent", "status": "running", "description": "Look something up",
            "agent_type": "general-purpose"}]}
        """);

    private static JsonObject Event(string name, string? agent = null)
    {
        var data = new JsonObject { ["session_id"] = "s1", ["cwd"] = @"C:\work\my-right-hand", ["hook_event_name"] = name };
        if (agent is not null)
            (data["agent_id"], data["agent_type"]) = (agent, "general-purpose");
        return data;
    }

    /// <summary>The Stop of the turn a task notification starts, with nothing left in flight.</summary>
    private static JsonObject StopWithNothing => Json("""
        {"session_id": "s1", "cwd": "C:\\work\\my-right-hand", "hook_event_name": "Stop", "background_tasks": []}
        """);

    private void AssertHeldAsBackground(double at)
    {
        var lease = Assert.Single(Leases.Live(LeasesDir, at, checkPid: false));
        Assert.True(lease.Bg, $"not background at +{at - Now:0} s");
    }

    [Fact]
    public void The_fourth_of_December_replayed_stays_awake_from_start_to_finish()
    {
        const double minute = 60;
        var t = Now;                                                    // 16:44:55 the main session's Stop, the agent in flight
        Assert.Equal("wrote", RunHook("stop", StopWithAgent, t));
        Assert.Equal("{\"subagent\":1}", LeaseFile()!["tasks"]!.ToJsonString());
        Assert.Equal(t + 7200, Until());

        for (var i = 0; i < 4; i++)                                     // the agent's own tool calls
        {
            t += 10 * minute;
            AssertHeldAsBackground(t);
            RunHook("busy", Event("PreToolUse", "agent-01"), t);
            Assert.Equal("kept", RunHook("idle", Event("Notification"), t + 30));   // idle_prompt reaches the idle main session
        }

        t += 3 * minute;                                                // 17:28:17 the agent ends its turn to wait
        Assert.Equal("wrote", RunHook("substop", SubagentStopWaiting, t));
        var lease = LeaseFile()!;
        Assert.Equal("{\"monitor\":1,\"shell\":1}", lease["tasks"]!.ToJsonString());   // the agent's own entry isn't counted
        Assert.Equal(t + 7200, lease["until"]!.GetValue<double>());
        Assert.Equal(Now, lease["bg_since"]!.GetValue<double>());

        foreach (var gap in new[] { 7.0, 20, 48, 14, 48, 31 })          // a Monitor event per finished transcription
        {
            Assert.Equal("kept", RunHook("idle", Event("Notification"), t + minute));
            t += gap * minute;
            AssertHeldAsBackground(t - 1);                              // still live just before the next event
            Assert.Equal("wrote", RunHook("busy", Event("SubagentStart", "agent-01"), t));
            Assert.Equal(t + 7200, Until());
            AssertHeldAsBackground(t);
        }

        t += 5 * minute;                                                // the agent hands back: nothing else in flight
        RunHook("substop", SubagentStopAlone, t);
        Assert.Single(Leases.Live(LeasesDir, t, checkPid: false));      // held, as an ordinary lease: the work is over
        Assert.False(LeaseFile()!["bg"]!.GetValue<bool>());
        t += 2;                                                         // its notification starts a turn in the main session
        RunHook("busy", Event("UserPromptSubmit"), t);
        Assert.Single(Leases.Live(LeasesDir, t, checkPid: false));
        Assert.Equal("cleared", RunHook("stop", StopWithNothing, t + 20));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void A_background_command_alone_is_held_and_then_closed_by_the_notifications_turn()
    {
        RunHook("busy", Event("UserPromptSubmit"));
        Assert.Equal("wrote", RunHook("stop", StopWithShell, Now + 30));
        Assert.Equal("{\"shell\":1}", LeaseFile()!["tasks"]!.ToJsonString());
        Assert.Equal("kept", RunHook("idle", Event("Notification"), Now + 90));
        RunHook("busy", Event("UserPromptSubmit"), Now + 1800);        // the prompt begins <task-notification>
        Assert.Equal("cleared", RunHook("stop", StopWithNothing, Now + 1810));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void The_lease_keeps_task_types_and_counts_never_commands_or_descriptions()
    {
        RunHook("substop", SubagentStopWaiting);
        var text = File.ReadAllText(Path.Combine(LeasesDir, "s1.json"));
        Assert.Equal("{\"until\": 1800007200.0, \"bg\": true, \"pid\": 42, \"cwd\": \"C:\\\\work\\\\my-right-hand\", "
                     + "\"event\": \"SubagentStop\", \"at\": 1800000000.0, \"agent\": \"claude-code\", "
                     + "\"tasks\": {\"monitor\": 1, \"shell\": 1}, \"bg_since\": 1800000000.0, "
                     + "\"ids\": {\"monitor-01\": \"monitor\", \"shell-01\": \"shell\"}}", text);
        // Claude Code's task ids are kept (short random names, so a notification can take its task off), and the
        // types; never a command, a description or an agent's type.
        foreach (var kept in new[] { "bench", "secret", "Transcribe", "results.json", "general-purpose", "agent-01" })
            Assert.DoesNotContain(kept, text);

        // A type is only ever a short name: whatever else arrives in it is cut down to one.
        RunHook("stop", Tasks(
            new JsonObject { ["type"] = "shell", ["status"] = "running" },
            new JsonObject { ["type"] = "shell" },
            new JsonObject { ["type"] = "MCP task", ["status"] = "running" },
            new JsonObject { ["type"] = "shell", ["status"] = "completed" },
            new JsonObject { ["type"] = "rm -rf C:\\Users\\me\\secret; curl https://example.test/?token=abc", ["status"] = "running" },
            new JsonObject { ["status"] = "running" }), now: Now + 5);
        var tasks = LeaseFile()!["tasks"]!.AsObject();
        Assert.Equal(["mcp task", "rm -rf cusersmesecret cu", "shell", "task"], tasks.Select(pair => pair.Key));
        Assert.Equal(2, tasks["shell"]!.GetValue<long>());
        Assert.Equal("2 commands, 1 MCP task, 1 rm -rf cusersmesecret cu task, 1 task", Assert.Single(Leases.Read(LeasesDir)).Waiting);
    }

    [Fact]
    public void A_stopping_agents_own_entry_does_not_count()
    {
        Assert.False(Hook.InFlight(SubagentStopAlone["background_tasks"], "agent-01"));
        Assert.True(Hook.InFlight(SubagentStopAlone["background_tasks"]));           // as a Stop would see it
        Assert.True(Hook.InFlight(SubagentStopWaiting["background_tasks"], "agent-01"));

        // So a foreground sub-agent finishing mid-turn is activity: an ordinary lease, neither background nor cleared.
        RunHook("busy", Event("PreToolUse"));
        Assert.Equal("wrote", RunHook("substop", SubagentStopAlone, Now + 300));
        var lease = LeaseFile()!;
        Assert.False(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 300 + 900, lease["until"]!.GetValue<double>());
        Assert.False(lease.ContainsKey("tasks"));
        Assert.Equal("skipped", RunHook("substop", SubagentStopAlone, Now + 330));   // as busy: under a minute ago
        Assert.Equal("cleared", RunHook("idle", Event("Notification"), Now + 400));
    }

    [Fact]
    public void A_subagent_stop_without_a_list_is_activity()
    {
        Assert.Equal("wrote", RunHook("substop", Event("SubagentStop", "agent-01")));   // an older Claude Code
        Assert.False(LeaseFile()!["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 900, Until());
    }

    [Fact]
    public void A_subagent_stop_with_nothing_else_in_flight_closes_background_work_but_keeps_the_lease()
    {
        // Its list is the whole session's: with nothing in it but the stopping agent, nothing is in flight. The
        // lease stays as an ordinary one (a turn may still be working, and its own Stop decides), not as a
        // background one renewed for two hours.
        RunHook("stop", StopWithAgent);
        Assert.Equal("wrote", RunHook("substop", SubagentStopAlone, Now + 600));
        var lease = LeaseFile()!;
        Assert.False(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 600 + 900, lease["until"]!.GetValue<double>());
        Assert.False(lease.ContainsKey("tasks"));
        Assert.Equal("SubagentStop", lease["event"]!.GetValue<string>());
        Assert.Equal("cleared", RunHook("idle", Event("Notification"), Now + 660));   // idle_prompt, as for any turn
    }

    [Fact]
    public void A_subagent_stop_without_a_list_leaves_open_background_work_open()
    {
        RunHook("stop", StopWithAgent);
        Assert.Equal("wrote", RunHook("substop", Event("SubagentStop", "agent-02"), Now + 600));   // an older Claude Code
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 600 + 7200, lease["until"]!.GetValue<double>());
        Assert.Equal("{\"subagent\":1}", lease["tasks"]!.ToJsonString());
    }

    [Fact]
    public void A_background_lease_from_before_tasks_were_kept_still_works()
    {
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, "s1.json"),
            $"{{\"until\": {Py.Repr(Now + 600)}, \"bg\": true, \"pid\": 42, \"cwd\": null, \"event\": \"Stop\", \"at\": {Py.Repr(Now - 2100)}, \"agent\": \"claude-code\"}}");
        var old = Assert.Single(Leases.Read(LeasesDir));
        Assert.True(old.Bg);
        Assert.Null(old.Tasks);
        Assert.Equal("", old.Waiting);
        Assert.Null(old.BgSince);
        Assert.Equal(Now - 2100, old.At);

        Assert.Equal("kept", RunHook("idle"));
        Assert.Equal("wrote", RunHook("busy", now: Now + 60));
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 60 + 7200, lease["until"]!.GetValue<double>());
        Assert.Equal("{}", lease["tasks"]!.ToJsonString());
        Assert.Equal(Now + 60, lease["bg_since"]!.GetValue<double>());
        Assert.Equal("", Assert.Single(Leases.Read(LeasesDir)).Waiting);
    }

    [Fact]
    public void Opt_out()
    {
        Assert.Equal("off", RunHook("busy", env: new() { ["AI_KEEP_AWAKE"] = "0" }));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void Lease_lengths_from_arguments()
    {
        RunHook("busy", extra: ["--lease", "60"]);
        Assert.Equal(Now + 60, Until());
        RunHook("stop", Tasks(new JsonObject()), extra: ["--bg-lease", "120"]);
        Assert.Equal(Now + 120, Until());
    }

    [Fact]
    public void Session_ids_cannot_escape_the_folder()
    {
        Hook.Handle(["busy", "--dir", LeasesDir], new JsonObject { ["session_id"] = @"..\..\evil" }, _ => null, Now, ppid: 1);
        Assert.Equal(["evil.json"], Directory.GetFiles(LeasesDir).Select(Path.GetFileName));
    }

    [Fact]
    public void The_lease_is_written_as_python_wrote_it_with_the_agent_added()
    {
        RunHook("busy", new JsonObject { ["cwd"] = @"C:\work" });
        var text = File.ReadAllText(Path.Combine(LeasesDir, "s1.json"));
        Assert.Equal("{\"until\": 1800000900.0, \"bg\": false, \"pid\": 42, \"cwd\": \"C:\\\\work\", \"event\": \"X\", "
                     + "\"at\": 1800000000.0, \"agent\": \"claude-code\"}", text);
    }

    // ---- Background work that ended without a Stop to say so (7 to 14 Dec 2026: six allowances ran out with
    // work still listed hours after it had finished). Replayed from the log and the sessions' transcripts, with the
    // shapes Claude Code 2.1.346 sent (captured 14 Dec 2026); ids, names and wording replaced.

    private static JsonObject Task(string id, string type, string status = "running")
    {
        var task = new JsonObject { ["id"] = id, ["type"] = type, ["status"] = status, ["description"] = $"Work {id}" };
        if (type == "shell")
            task["command"] = $"run-{id}.exe --quiet";
        if (type == "subagent")
            task["agent_type"] = "general-purpose";
        return task;
    }

    private static JsonObject ListEvent(string name, string? agent, params JsonObject[] tasks)
    {
        var data = Event(name, agent);
        var list = new JsonArray();
        foreach (var task in tasks)
            list.Add((JsonNode)task);
        data["background_tasks"] = list;
        return data;
    }

    /// <summary>The prompt of the turn a task notification starts, as Claude Code writes it.</summary>
    private static JsonObject Notified(string id, string? status, string summary = "Background command \"Run it\" completed (exit code 0)")
    {
        var data = Event("UserPromptSubmit");
        data["prompt"] = status is null
            ? $"<task-notification>\n<task-id>{id}</task-id>\n<summary>Monitor event: \"ticks\"</summary>\n<event>tick 1</event>\n</task-notification>"
            : $"<task-notification>\n<task-id>{id}</task-id>\n<tool-use-id>toolu_01Example</tool-use-id>\n"
              + $"<output-file>C:\\Temp\\claude\\tasks\\{id}.output</output-file>\n<status>{status}</status>\n<summary>{summary}</summary>\n"
              + "<note>A task-notification fires each time this agent stops with no live background children of its own.</note>\n</task-notification>";
        return data;
    }

    /// <summary>A background agent's final report, delivered to the main session.</summary>
    private static JsonObject HandBack(string id)
    {
        var data = Event("UserPromptSubmit");
        data["prompt"] = $"<agent-message from=\"{id}\">\n[Subagent hand-back] The text below is the final report of a subagent "
                         + "this session delegated to.\n  OK\n</agent-message>";
        return data;
    }

    private static JsonObject Failure(string error)
    {
        var data = Event("StopFailure");
        data["error"] = error;
        return data;
    }

    private string TasksText() => LeaseFile()!["tasks"]!.ToJsonString();

    [Fact]
    public void A_network_outage_the_failed_agents_and_a_recap_close_background_work()
    {
        // 7 Dec 2026, 21:19 to 21:32: six background agents and two commands listed; the network went; each agent
        // failed ("Can't reach the API server") and its notification started a turn that itself ended in an API
        // error (StopFailure, not Stop); the commands finished but their notifications stayed queued. At 21:32
        // Claude Code's recap agent stopped with an empty list, which 1.5.1 took as activity: it kept the stale
        // list and renewed two hours, and the next morning's log said "allowance ran out with 6 agents, 2 commands".
        const double minute = 60;
        var agents = new[] { "a0f1", "a0f2", "a0f3", "a0f4", "a0f5", "a0f6" };
        var t = Now;
        RunHook("stop", ListEvent("Stop", null, [.. agents.Select(id => Task(id, "subagent")), Task("b0c1", "shell"), Task("b0c2", "shell")]), t);
        Assert.Equal("{\"shell\":2,\"subagent\":6}", TasksText());

        t += 4 * minute;                                                // the first agent's failure notification
        RunHook("busy", Notified("a0f1", "failed", "Agent \"Five repos\" failed: Agent terminated early due to an API error"), t);
        Assert.Equal("{\"shell\":2,\"subagent\":5}", TasksText());
        Assert.Equal("kept", RunHook("idle", Failure("server_error"), t + 3));   // the turn ends in an API error

        t += 3 * minute;                                                // the other five, in one turn
        foreach (var id in agents.Skip(1))
            RunHook("busy", Notified(id, "failed", "Agent \"Design\" failed: Agent terminated early due to an API error"), t++);
        Assert.Equal("{\"shell\":2}", TasksText());                     // the commands' notifications never came
        Assert.True(LeaseFile()!["bg"]!.GetValue<bool>());
        Assert.Equal("kept", RunHook("idle", Failure("server_error"), t));

        t += 6 * minute;                                                // 21:32 the recap agent stops: nothing in flight
        Assert.Equal("wrote", RunHook("substop", ListEvent("SubagentStop", "a9e1"), t));
        var lease = LeaseFile()!;
        Assert.False(lease["bg"]!.GetValue<bool>());
        Assert.Equal(t + 900, lease["until"]!.GetValue<double>());
        Assert.Empty(Leases.Live(LeasesDir, t + 901, checkPid: false)); // free to sleep 15 minutes on, not two hours
    }

    [Fact]
    public void The_usage_limit_failed_agents_come_off_and_the_allowance_bounds_the_rest()
    {
        // 7 Dec 2026, 17:25 to 17:30: ten background agents and one command listed; the five-hour limit was hit;
        // every agent failed and its notification reached the session (the last event, UserPromptSubmit 17:30),
        // each turn ending in StopFailure. The command finished meanwhile, but its notification stayed queued and
        // no hook fired again until 20:53: nothing says it finished, so the allowance is what bounds it.
        var agents = Enumerable.Range(1, 10).Select(i => $"a1{i:x2}").ToArray();
        var t = Now;
        RunHook("stop", ListEvent("Stop", null, [.. agents.Select(id => Task(id, "subagent")), Task("b1c1", "shell")]), t);
        Assert.Equal("{\"shell\":1,\"subagent\":10}", TasksText());
        t += 4 * 60;
        foreach (var id in agents)
        {
            RunHook("busy", Notified(id, "failed", "Agent \"Tests\" failed: You've hit your limit (error type rate_limit)"), t);
            RunHook("idle", Failure("rate_limit"), t += 2);
        }
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal("{\"shell\":1}", lease["tasks"]!.ToJsonString());
        Assert.Equal(t - 2 + 7200, lease["until"]!.GetValue<double>()); // 120 minutes from the last notification
        Assert.Equal("1 command", Assert.Single(Leases.Read(LeasesDir)).Waiting);
    }

    [Fact]
    public void A_published_artifacts_comment_watch_is_not_work_in_flight()
    {
        // 9, 11 and 14 Dec 2026: publishing an artifact leaves Claude Code watching it for comments for the rest of
        // the session, a monitor fed by an MCP server. Each such session stayed "background" until the allowance
        // ran out ("2 monitors still listed (last event SubagentStop 17:00)"), the watches renewed by the
        // compactions' and recaps' SubagentStops.
        static JsonObject Watch(string id)
        {
            var watch = Task(id, "monitor");
            (watch["server"], watch["tool"]) = ("artifact-host", "publish_files");
            return watch;
        }
        RunHook("busy", Event("UserPromptSubmit"));
        Assert.Equal("cleared", RunHook("stop", ListEvent("Stop", null, Watch("m2w1")), Now + 300));
        Assert.Null(LeaseFile());

        // Beside real work the watches aren't counted, and when the work ends the session is done.
        RunHook("stop", ListEvent("Stop", null, Watch("m2w1"), Watch("m2w2"), Task("b2c1", "shell")), Now + 600);
        Assert.Equal("{\"shell\":1}", TasksText());
        Assert.Equal("wrote", RunHook("substop", ListEvent("SubagentStop", "a2e1", Watch("m2w1"), Watch("m2w2")), Now + 900));
        Assert.False(LeaseFile()!["bg"]!.GetValue<bool>());

        // A monitor running a command of its own (the Monitor tool) still counts.
        RunHook("stop", ListEvent("Stop", null, Task("m2t1", "monitor")), Now + 1200);
        Assert.Equal("{\"monitor\":1}", TasksText());
    }

    [Fact]
    public void A_background_command_agent_and_monitor_replayed_as_captured()
    {
        // 14 Dec 2026, a headless session: a background command, a background agent and a Monitor started in one
        // turn, each notification starting a turn of its own. The agent's hand-back is an agent-message, not a
        // task-notification; a monitor's own events carry no status and don't end it.
        var t = Now;
        RunHook("busy", Event("UserPromptSubmit"), t);
        RunHook("busy", Event("SubagentStart", "a3a1"), t + 11);
        RunHook("stop", ListEvent("Stop", null, Task("b3c1", "shell"), Task("a3a1", "subagent"), Task("m3t1", "monitor")), t + 14);
        Assert.Equal("{\"monitor\":1,\"shell\":1,\"subagent\":1}", TasksText());
        RunHook("substop", ListEvent("SubagentStop", "a3a1", Task("b3c1", "shell"), Task("a3a1", "subagent"), Task("m3t1", "monitor")), t + 15);
        Assert.Equal("{\"monitor\":1,\"shell\":1}", TasksText());       // the stopping agent's own entry isn't counted
        RunHook("busy", HandBack("a3a1"), t + 15);
        RunHook("stop", ListEvent("Stop", null, Task("b3c1", "shell"), Task("m3t1", "monitor")), t + 18);
        RunHook("busy", Notified("m3t1", null), t + 80);                // a monitor event
        Assert.Equal("{\"monitor\":1,\"shell\":1}", TasksText());
        RunHook("busy", Notified("m3t1", "completed", "Monitor \"ticks\" stream ended"), t + 150);
        Assert.Equal("{\"shell\":1}", TasksText());
        RunHook("stop", ListEvent("Stop", null, Task("b3c1", "shell")), t + 151);
        RunHook("busy", Notified("b3c1", "completed"), t + 300);
        Assert.False(LeaseFile()!["bg"]!.GetValue<bool>());             // the last of it reported finished
        Assert.Equal("cleared", RunHook("stop", ListEvent("Stop", null), t + 304));
        Assert.Null(LeaseFile());
    }

    [Fact]
    public void A_hand_back_closes_background_work_when_its_turn_ends_in_an_api_error()
    {
        RunHook("stop", ListEvent("Stop", null, Task("a4a1", "subagent")));
        RunHook("busy", HandBack("a4a1"), Now + 600);
        var lease = LeaseFile()!;
        Assert.False(lease["bg"]!.GetValue<bool>());
        Assert.Equal(Now + 600 + 900, lease["until"]!.GetValue<double>());
        Assert.Equal("cleared", RunHook("idle", Failure("server_error"), Now + 610));
    }

    [Fact]
    public void Only_a_finished_notification_for_a_listed_task_takes_anything_off()
    {
        RunHook("stop", ListEvent("Stop", null, Task("a5a1", "subagent"), Task("b5c1", "shell")));
        RunHook("busy", Notified("b5c9", "completed"), Now + 100);       // not one of this session's listed tasks
        RunHook("busy", Notified("a5a1", "running"), Now + 200);         // not finished
        var agentMessage = Event("UserPromptSubmit");
        agentMessage["prompt"] = "<agent-message from=\"a5a1\">\nA question for you, not a report.\n</agent-message>";
        RunHook("busy", agentMessage, Now + 300);
        Assert.Equal("{\"shell\":1,\"subagent\":1}", TasksText());
        foreach (var status in new[] { "killed", "stopped" })
        {
            RunHook("stop", ListEvent("Stop", null, Task("a5a1", "subagent"), Task("b5c1", "shell")), Now + 400);
            RunHook("busy", Notified("a5a1", status), Now + 500);
            Assert.Equal("{\"shell\":1}", TasksText());
        }

        // Two notifications in one prompt, and a resumed agent listed again by the next Stop.
        var both = Notified("a5a1", "completed");
        both["prompt"] = both["prompt"]!.GetValue<string>() + "\n" + Notified("b5c1", "failed")["prompt"]!.GetValue<string>();
        RunHook("stop", ListEvent("Stop", null, Task("a5a1", "subagent"), Task("b5c1", "shell")), Now + 600);
        RunHook("busy", both, Now + 700);
        Assert.False(LeaseFile()!["bg"]!.GetValue<bool>());
        RunHook("stop", ListEvent("Stop", null, Task("a5a1", "subagent")), Now + 800);
        Assert.True(LeaseFile()!["bg"]!.GetValue<bool>());
    }

    [Fact]
    public void A_lease_from_before_ids_were_kept_is_not_changed_by_a_notification()
    {
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, "s1.json"),
            $"{{\"until\": {Py.Repr(Now + 600)}, \"bg\": true, \"pid\": 42, \"cwd\": null, \"event\": \"Stop\", \"at\": {Py.Repr(Now - 600)}, "
            + $"\"agent\": \"claude-code\", \"tasks\": {{\"shell\": 1}}, \"bg_since\": {Py.Repr(Now - 600)}}}");
        RunHook("busy", Notified("b6c1", "completed"), Now + 60);
        var lease = LeaseFile()!;
        Assert.True(lease["bg"]!.GetValue<bool>());
        Assert.Equal("{\"shell\":1}", lease["tasks"]!.ToJsonString());
        Assert.False(lease.ContainsKey("ids"));
    }

    [Fact]
    public void Task_ids_are_kept_only_as_plain_short_names()
    {
        Assert.Equal("b8t42mfgi", Hook.SafeId("b8t42mfgi"));
        Assert.Null(Hook.SafeId("x\"; rm -rf"));
        Assert.Null(Hook.SafeId(new string('a', 65)));
        Assert.Null(Hook.SafeId(""));
        RunHook("stop", ListEvent("Stop", null, Task("..\\evil", "shell"), Task("b7c1", "shell")));
        Assert.Equal("{\"b7c1\":\"shell\"}", LeaseFile()!["ids"]!.ToJsonString());
        Assert.Equal("{\"shell\":2}", TasksText());                     // still counted, just not by id
        Assert.Equal(["b7c1"], Hook.Finished(JsonValue.Create("<task-notification><task-id>b7c1</task-id><status>Completed</status></task-notification>")));
        Assert.Empty(Hook.Finished(JsonValue.Create("<task-notification><task-id>b7c1</task-id><status>completed")));
        Assert.Empty(Hook.Finished(null));
    }

    // ---- The real program, run as Claude Code runs it ----------------------------------------------------

    private (int Code, string Out, string Err, TimeSpan Took) RunExe(byte[] stdin, Dictionary<string, string>? env = null, params string[] args)
    {
        var info = new ProcessStartInfo(BuiltExe("BackgroundExe"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment["LOCALAPPDATA"] = Path.Combine(Folder, "Local");   // never the real lease folder
        info.Environment["APPDATA"] = Path.Combine(Folder, "Roaming");
        info.Environment.Remove("AI_KEEP_AWAKE");
        foreach (var (key, value) in env ?? [])
            info.Environment[key] = value;
        var clock = Stopwatch.StartNew();
        using var process = Process.Start(info)!;
        process.StandardInput.BaseStream.Write(stdin);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        Assert.True(process.WaitForExit(30_000));
        return (process.ExitCode, output.Result, error.Result, clock.Elapsed);
    }

    [Fact]
    public void The_program_always_exits_0_and_prints_nothing()
    {
        foreach (var stdin in new[] { "not json", "", "[1, 2]", "{\"session_id\": \"x\"}" })
        {
            var (code, output, error, _) = RunExe(Encoding.UTF8.GetBytes(stdin), null, "hook", "busy", "--dir", LeasesDir);
            Assert.Equal((0, "", ""), (code, output, error));
        }
        var bare = RunExe("{}"u8.ToArray(), null, "hook");
        Assert.Equal((0, ""), (bare.Code, bare.Out));
        Assert.True(File.Exists(Path.Combine(LeasesDir, "x.json")));
    }

    /// <summary>Replaces the Python "imports nothing heavy" test: the hook path must never read the settings
    /// file, so a broken one can't slow it or stop it.</summary>
    [Fact]
    public void The_hook_never_reads_the_settings_file()
    {
        var broken = Path.Combine(Folder, "broken.toml");
        File.WriteAllText(broken, "this is = = not toml");
        var run = RunExe("{\"session_id\": \"s1\"}"u8.ToArray(), new() { ["AI_KEEP_AWAKE_CONFIG"] = broken }, "hook", "busy", "--dir", LeasesDir);
        Assert.Equal(0, run.Code);
        Assert.NotNull(LeaseFile());
    }

    [Fact]
    public void The_off_switch_reaches_the_program()
    {
        RunExe("{\"session_id\": \"s1\"}"u8.ToArray(), new() { ["AI_KEEP_AWAKE"] = "off" }, "hook", "busy", "--dir", LeasesDir);
        Assert.Null(LeaseFile());
    }

    /// <summary>The startup check: a published (Native AOT) hook call stays under 100 ms. It needs the program
    /// published to out\ first (dotnet publish src/AiKeepAwake.Background -c Release -r win-x64 -o out), so it's
    /// skipped when that hasn't been done, as in a plain `dotnet test`.</summary>
    [Fact]
    public void A_published_hook_call_takes_under_100_ms()
    {
        var exe = Path.GetFullPath(BuiltExe("PublishedBackgroundExe"));
        if (!File.Exists(exe))
            Assert.Skip($"Not published to {exe}; see the comment.");
        var times = new List<double>();
        for (var i = 0; i < 10; i++)
        {
            var info = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardInput = true, CreateNoWindow = true };
            foreach (var arg in new[] { "hook", "busy", "--dir", LeasesDir })
                info.ArgumentList.Add(arg);
            var clock = Stopwatch.StartNew();
            using var process = Process.Start(info)!;
            process.StandardInput.Write($"{{\"session_id\": \"t{i}\"}}");
            process.StandardInput.Close();
            process.WaitForExit();
            times.Add(clock.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        // The fastest call, not the median: the point is that the exe *can* start in well under 100 ms. On a busy
        // machine (several builds running) the median of a handful of process starts swings to 600 ms or more,
        // which made this test fail at random (12 Nov 2026).
        Assert.True(times[0] < 100, $"fastest {times[0]:0} ms, median {times[times.Count / 2]:0} ms");
    }
}
