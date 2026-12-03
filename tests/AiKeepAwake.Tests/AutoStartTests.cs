using WinBackground;

namespace AiKeepAwake.Tests;

/// <summary>The watcher's task on background-tools-lib v0.7: whose it is, and the Python tool's old task.</summary>
public class AutoStartTests
{
    private const string InstallDir = @"C:\Users\alex.morgan\AppData\Local\Programs\ai-keep-awake";

    [Fact]
    public void The_task_is_the_install_folder_s_whichever_copy_runs_install()
    {
        // An upgrade runs the new release's install from wherever it was unzipped, and the task runs the installed
        // background program: the install folder owns it, or the upgrade couldn't stop or replace it.
        var task = Assert.IsType<ScheduledTask>(AutoStart.Create(AutoStart.TaskName, InstallDir));
        Assert.Equal((AutoStart.TaskName, InstallDir, false), (task.Name, task.OwnerDirectory, task.AnyOwner));
        Assert.Equal(TaskOwner.ThisCopy,
            TaskOwnership.Of(Path.Combine(InstallDir, "ai-keep-awake-background.exe"), task.OwnerDirectory, _ => true));
    }

    [Fact]
    public void The_python_tool_s_old_task_is_looked_for_in_the_root_and_removed_whoever_s_it_looks()
    {
        // It ran Python, another program, from the root folder: only ever removed, never registered.
        var old = Assert.IsType<ScheduledTask>(AutoStart.Create(AutoStart.OldTaskName, InstallDir));
        Assert.Equal((@"\claude-keep-awake watch", true), (old.Name, old.AnyOwner));
        Assert.Equal((TaskFolder.Root, "claude-keep-awake watch"), TaskFolder.Resolve(old.Name, TaskFolder.Current));
    }
}
