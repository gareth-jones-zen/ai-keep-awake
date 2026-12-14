using System.Text.Json.Nodes;
using WinBackground;

namespace AiKeepAwake.Tests;

public class WatcherTests : Temp
{
    private readonly Config config;
    private readonly FakeSystem system = new();
    private readonly List<string> logged = [];
    private readonly List<string> notified = [];
    private readonly HashSet<long> dead = [];
    private readonly Watcher watcher;

    public WatcherTests()
    {
        config = NewConfig();
        config.LeasesDir = LeasesDir;
        config.StateFile = Path.Combine(Folder, "state.json");
        watcher = new Watcher(config, system, logged.Add, (title, _) => notified.Add(title), alive: pid => !dead.Contains(pid));
    }

    private void Session(double until = Now + 900, string name = "s1")
    {
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, $"{name}.json"), $"{{\"until\": {Py.Repr(until)}, \"bg\": false, \"pid\": 1}}");
    }

    private void Waiting(string tasks, double until = Now + 7200, string name = "s1", string lastEvent = "Stop", double at = Now,
        string cwd = "my-right-hand", long pid = 1)
    {
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, $"{name}.json"),
            $"{{\"until\": {Py.Repr(until)}, \"bg\": true, \"pid\": {pid}, \"cwd\": \"C:\\\\work\\\\{cwd}\", \"event\": \"{lastEvent}\", "
            + $"\"at\": {Py.Repr(at)}, \"agent\": \"claude-code\", \"tasks\": {tasks}, \"bg_since\": {Py.Repr(Now)}}}");
    }

    private List<string> Background => logged.Where(line => line.StartsWith("background:", StringComparison.Ordinal)).ToList();

    [Fact]
    public void Says_what_background_work_is_waited_on_and_when_it_finished()
    {
        Waiting("{\"shell\": 1, \"subagent\": 1}");
        Step();
        Assert.True(system.Req.Held);
        Assert.Equal([$"background: my-right-hand waiting on 1 agent, 1 command (allowance to {Control.Clock(Now + 7200)})"], Background);

        Waiting("{\"shell\": 1, \"subagent\": 1}", until: Now + 600 + 7200, lastEvent: "PreToolUse");   // renewed: nothing new to say
        Step(now: Now + 600);
        Assert.Single(Background);

        Waiting("{\"monitor\": 1, \"shell\": 1}", until: Now + 1200 + 7200, lastEvent: "SubagentStop");   // the list changed
        Step(now: Now + 1200);
        Assert.Equal($"background: my-right-hand waiting on 1 command, 1 monitor (allowance to {Control.Clock(Now + 1200 + 7200)})", Background[^1]);

        File.Delete(Path.Combine(LeasesDir, "s1.json"));            // the Stop with nothing in flight
        Step(now: Now + 1215);
        Assert.False(system.Req.Held);
        Assert.Equal("background: my-right-hand finished (Stop, nothing in flight)", Background[^1]);
        Assert.Equal(3, Background.Count);
        Assert.Equal("released: no Claude Code session is working; idle 0 min, mains", logged[^1]);
        Step(now: Now + 1230);
        Assert.Equal(3, Background.Count);                          // said once
    }

    [Fact]
    public void Background_work_closed_with_the_lease_kept_says_which_event_closed_it()
    {
        Waiting("{\"shell\": 2}");
        Step();
        // A SubagentStop with nothing else in flight (or a notification taking the last task off) leaves an
        // ordinary lease: still held while that lasts, and the background work is said to have finished.
        File.WriteAllText(Path.Combine(LeasesDir, "s1.json"),
            $"{{\"until\": {Py.Repr(Now + 960)}, \"bg\": false, \"pid\": 1, \"cwd\": \"C:\\\\work\\\\my-right-hand\", "
            + $"\"event\": \"SubagentStop\", \"at\": {Py.Repr(Now + 60)}, \"agent\": \"claude-code\"}}");
        Step(now: Now + 60);
        Assert.True(system.Req.Held);
        Assert.Equal("background: my-right-hand finished (SubagentStop, nothing in flight)", Background[^1]);
        Step(now: Now + 961);
        Assert.False(system.Req.Held);
        Assert.Equal(2, Background.Count);
        Assert.DoesNotContain(logged, line => line.Contains("allowance ran out"));
    }

    [Fact]
    public void An_allowance_running_out_with_work_still_listed_is_said_on_the_released_line()
    {
        Waiting("{\"shell\": 1}", until: Now + 100, lastEvent: "SubagentStart", at: Now - 7100);
        Step(idle: 60);
        Assert.True(system.Req.Held);
        Step(now: Now + 101, idle: 82 * 60);
        Assert.False(system.Req.Held);
        Assert.Contains("released: no Claude Code session is working; my-right-hand's allowance ran out with 1 command still listed "
                        + $"(last event SubagentStart {Control.Clock(Now - 7100)}); idle 82 min, mains", logged);
        Assert.Single(Background);                                  // only "waiting on": the released line said the rest
        Assert.Equal("no Claude Code session is working", watcher.Why);   // what the tray reads is unchanged
        Step(now: Now + 116, idle: 82 * 60);
        Assert.Single(logged, line => line.Contains("allowance ran out"));

        // The session's next event reopens it, and that's said again.
        Waiting("{\"shell\": 1}", until: Now + 200 + 7200, lastEvent: "SubagentStart", at: Now + 200);
        Step(now: Now + 200, idle: 0);
        Assert.True(system.Req.Held);
        Assert.Equal(2, Background.Count(line => line.Contains("waiting on 1 command")));
    }

    [Fact]
    public void An_allowance_running_out_while_another_session_works_gets_its_own_line()
    {
        Session(until: Now + 9999, name: "other");
        Waiting("{\"shell\": 2}", until: Now + 100, lastEvent: "Stop", at: Now - 7100);
        Step();
        Step(now: Now + 101);
        Assert.True(system.Req.Held);                               // the other session still holds it
        Assert.Equal($"background: my-right-hand's allowance ran out with 2 commands still listed (last event Stop {Control.Clock(Now - 7100)})",
            Background[^1]);
        Assert.DoesNotContain(logged, line => line.StartsWith("released", StringComparison.Ordinal));
    }

    [Fact]
    public void A_background_lease_whose_process_has_gone_is_still_ignored()
    {
        dead.Add(7);
        Waiting("{\"shell\": 1}", pid: 7);
        Step();
        Assert.False(system.Req.Held);                              // however long its allowance
        Assert.Empty(watcher.Live);
        Assert.Empty(Background);

        Waiting("{\"subagent\": 1}", name: "s2", cwd: "right-hand", pid: 8);
        Step(now: Now + 15);
        Assert.True(system.Req.Held);
        dead.Add(8);                                                // Claude Code closed without a SessionEnd
        Step(now: Now + 30);
        Assert.False(system.Req.Held);
        Assert.Equal("background: right-hand ended (its Claude Code process has gone)", Background[^1]);
        Assert.Contains("released: no Claude Code session is working; idle 0 min, mains", logged);
    }

    [Fact]
    public void A_background_lease_without_tasks_is_waited_on_all_the_same()
    {
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, "s1.json"), $"{{\"until\": {Py.Repr(Now + 900)}, \"bg\": true, \"pid\": 1}}");
        Step();
        Assert.True(system.Req.Held);
        Assert.Equal([$"background: s1 waiting on background work (allowance to {Control.Clock(Now + 900)})"], Background);
    }

    private void Step(double now = Now, double? idle = null)
    {
        if (idle is { } i)
            system.Idle = i;
        watcher.Step(now);
    }

    [Fact]
    public void Holds_while_a_session_works_and_releases_after()
    {
        Step();
        Assert.False(system.Req.Held);
        Session();
        Step();
        Assert.True(system.Req.Held);
        Assert.Contains(logged, line => line.StartsWith("holding"));
        Step(now: Now + 901);
        Assert.False(system.Req.Held);
        Assert.Contains(logged, line => line.StartsWith("released"));
        Assert.False(JsonNode.Parse(File.ReadAllText(config.StateFile))!["held"]!.GetValue<bool>());
    }

    [Fact]
    public void Not_on_battery_unless_allowed()
    {
        Session();
        system.Mains = false;
        Step();
        Assert.False(system.Req.Held);
        config.MainsOnly = false;
        Step();
        Assert.True(system.Req.Held);
    }

    [Fact]
    public void Unknown_power_source_counts_as_mains()
    {
        Session();
        system.Mains = null;
        Step();
        Assert.True(system.Req.Held);
    }

    [Fact]
    public void The_unattended_cap_releases_and_notifies_once()
    {
        Session(until: Now + 99999);
        Step(idle: 60);
        Assert.True(system.Req.Held);
        Step(idle: 3 * 3600);
        Assert.False(system.Req.Held);
        Step(now: Now + 15, idle: 3 * 3600 + 15);
        Assert.Single(notified);
        Step(now: Now + 30, idle: 0);             // someone's back
        Assert.True(system.Req.Held);
        Step(now: Now + 45, idle: 3 * 3600);
        Assert.Equal(2, notified.Count);
    }

    [Fact]
    public void The_cap_does_not_notify_with_no_session_working()
    {
        Step(idle: 4 * 3600);
        Assert.Empty(notified);
    }

    [Fact]
    public void Locks_once_at_the_lock_point_while_holding()
    {
        Session();
        Step(idle: 299);
        Assert.Equal(0, system.Locks);
        Step(now: Now + 1, idle: 300);
        Assert.Equal(1, system.Locks);
        Step(now: Now + 15, idle: 315);
        Assert.Equal(1, system.Locks);       // once per idle stretch
        Step(now: Now + 30, idle: 5);        // back at the keyboard
        Step(now: Now + 330, idle: 305);
        Assert.Equal(2, system.Locks);
    }

    [Fact]
    public void Does_not_lock_when_not_holding()
    {
        Step(idle: 600);
        Assert.Equal(0, system.Locks);
    }

    [Fact]
    public void Does_not_lock_while_another_program_keeps_the_display_on()
    {
        Session();
        system.State = 0x2;
        Step(idle: 600);
        Assert.Equal(0, system.Locks);
        Assert.Contains(logged, line => line.Contains("display on"));
        system.State = 0;
        Step(now: Now + 15, idle: 615);
        Assert.Equal(1, system.Locks);
    }

    [Fact]
    public void No_lock_when_windows_would_not_lock()
    {
        Session();
        system.Settings = Fake.Windows(sleep: 0, screensaver: Fake.Saver(active: false));
        Step(idle: 3000);
        Assert.Equal(0, system.Locks);
    }

    [Fact]
    public void Lock_never_and_fixed_minutes()
    {
        Session();
        config.Lock = "never";
        Step(idle: 3000);
        Assert.Equal(0, system.Locks);
        config.Lock = 1L;
        watcher.Point = null;
        Step(now: Now + 1, idle: 61);
        Assert.Equal(1, system.Locks);
    }

    [Fact]
    public void A_change_in_windows_settings_applies_within_a_minute()
    {
        Session(until: Now + 9999);
        Step(idle: 0);
        system.Settings = Fake.Windows(sleep: 120);
        Step(now: Now + 30, idle: 130);
        Assert.Equal(0, system.Locks);       // still the old 5 minutes
        Step(now: Now + 61, idle: 130);
        Assert.Equal(1, system.Locks);
        Assert.Contains(logged, line => line.StartsWith("lock point now 2 min"));
    }

    [Fact]
    public void Logs_alive_hourly()
    {
        Step();
        Step(now: Now + 1800);
        Step(now: Now + 3600);
        Assert.Equal(2, logged.Count(line => line.StartsWith("alive")));
    }

    [Fact]
    public void Closing_releases()
    {
        Session();
        Step();
        watcher.Close();
        Assert.False(system.Req.Held);
    }

    [Fact]
    public void The_state_file_is_written_as_python_wrote_it()
    {
        Session();
        Step(idle: 60);
        var state = JsonNode.Parse(File.ReadAllText(config.StateFile))!.AsObject();
        Assert.Equal(["held", "why", "since", "updated", "pid", "sessions", "mains", "idle", "lock_after", "lock_why",
                "manual_until", "manual_until_off", "paused", "paused_until", "version"],
            state.Select(pair => pair.Key));
        var text = File.ReadAllText(config.StateFile);
        Assert.StartsWith("{\"held\": true, \"why\": \"1 session working\", \"since\": 1800000000.0, \"updated\": 1800000000.0, ", text);
        Assert.Contains("\"sessions\": [\"s1\"], \"mains\": true, \"idle\": 60.0, \"lock_after\": 300, "
                        + "\"lock_why\": \"sleep after 5 min, sign-in required every time\", \"manual_until\": null, "
                        + "\"manual_until_off\": false, \"paused\": false, \"paused_until\": null, \"version\": ", text);
    }

    [Fact]
    public void The_log_lines_read_as_python_wrote_them()
    {
        Session();
        Step(idle: 90);
        Assert.Contains("holding: 1 session working; idle 2 min, mains", logged);   // 1.5 rounds to even, as Python does
        system.Mains = false;
        Step(now: Now + 1, idle: 150);
        Assert.Contains("released: on battery; idle 2 min, battery", logged);       // 2.5 rounds to even too
    }
}

public class LoopTests : Temp
{
    private Config LoopConfig(string name, double checkSeconds = 15)
    {
        var config = NewConfig(name);
        config.LeasesDir = LeasesDir;
        config.StateFile = Path.Combine(Folder, "state.json");
        config.CheckSeconds = checkSeconds;
        return config;
    }

    private sealed class Woke(DateTime? utc) : WinBackground.IWakeSource
    {
        public DateTime? LastWakeUtc() => utc;
        public DateTime? LogonUtc() => null;
    }

    [Theory]
    [InlineData(null, 5, true)]   // no wake: the third failure in a row notifies, as before
    [InlineData(60, 5, false)]    // a minute after a wake: a file held open isn't counted
    [InlineData(60, 0, true)]     // settle_minutes = 0: counted
    public void A_failing_check_just_after_a_wake_is_held_not_counted(int? wokeSecondsAgo, int settleMinutes, bool notifies)
    {
        var config = LoopConfig("c.toml", 0.01);
        config.SettleMinutes = settleMinutes;
        var system = new FakeSystem { IdleFunc = () => throw new UnauthorizedAccessException("Access to the path is denied.") };
        var logged = new List<string>();
        var notified = new List<string>();
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, "s.json"), "{\"until\": 9000000000000.0, \"pid\": null}");
        var woke = wokeSecondsAgo is { } s ? DateTime.UtcNow.AddSeconds(-s) : (DateTime?)null;
        Watcher.Run(config, logged.Add, (title, _) => notified.Add(title), system, sleep: _ => { }, steps: 4,
            settling: new WinBackground.Settling(new Woke(woke), cacheFor: TimeSpan.Zero));
        Assert.Equal(4, logged.Count(l => l.StartsWith("error: UnauthorizedAccessException", StringComparison.Ordinal)));
        Assert.Equal(notifies ? ["ai-keep-awake is failing"] : [], notified);
        Assert.Equal(notifies ? 0 : 4, logged.Count(l => l.StartsWith("settle: held, not notified: check failed", StringComparison.Ordinal)));
    }

    [Fact]
    public void Settle_minutes_is_a_setting()
    {
        var path = Path.Combine(Folder, "settle.toml");
        File.WriteAllText(path, "settle_minutes = 0\n");
        Assert.Equal(0, Config.Load(path).SettleMinutes);
        File.WriteAllText(path, "settle_minutes = 61\n");
        Assert.Contains("settle_minutes must be a whole number", Assert.Throws<ConfigError>(() => Config.Load(path)).Message);
    }

    [Fact]
    public void Run_steps_then_releases_and_refuses_a_second_watcher()
    {
        var config = LoopConfig("c.toml", 0.01);
        var system = new FakeSystem();
        var logged = new List<string>();
        Directory.CreateDirectory(LeasesDir);
        File.WriteAllText(Path.Combine(LeasesDir, "s.json"), "{\"until\": 9000000000000.0, \"pid\": null}");
        Assert.Equal(0, Watcher.Run(config, logged.Add, (_, _) => { }, system, sleep: _ => { }, steps: 2));
        Assert.False(system.Req.Held);
        Assert.Equal([true, false], system.Req.History);
        Assert.StartsWith("started", logged[0]);

        // A mutex is re-entrant in one thread, so hold it from another one.
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var other = new Thread(() =>
        {
            using var instance = Locks.SingleInstance(Watcher.LockName(config));
            held.Set();
            release.Wait();
        });
        other.Start();
        try
        {
            Assert.True(held.Wait(10_000, TestContext.Current.CancellationToken));
            Assert.Equal(3, Watcher.Run(config, logged.Add, (_, _) => { }, new FakeSystem(), steps: 1));
        }
        finally
        {
            release.Set();
            other.Join();
        }
    }

    [Fact]
    public void Errors_are_logged_and_notified_on_the_third()
    {
        var config = LoopConfig("c.toml");
        var system = new FakeSystem { IdleFunc = () => throw new DivideByZeroException() };
        var logged = new List<string>();
        var notified = new List<string>();
        Watcher.Run(config, logged.Add, (title, _) => notified.Add(title), system, sleep: _ => { }, steps: 4);
        Assert.Equal(4, logged.Count(line => line.StartsWith("error")));
        Assert.Single(notified);
    }
}
