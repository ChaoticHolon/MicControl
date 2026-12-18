using System.Diagnostics;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using MicControl.Installation;
using MicControl.Platform;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace MicControl.Windows;

/// <summary>
/// Registers MicControl to start at sign-in. Elevated processes are blocked from the Run key at logon,
/// so when running elevated a scheduled task with highest privileges is used instead.
/// Only an installed copy registers itself: a development or portable build never does, so the entry always starts
/// the copy in Program Files (or the user's Programs folder), and an installed copy takes over an entry that starts a
/// development build or a deleted program (<see cref="RepairEntries"/>).
/// </summary>
public sealed partial class StartupService(ILogger<StartupService> logger, IInstaller installer) : IStartupRegistration
{
    public const string AutostartArgument = "--autostart";
    private const string Name = "MicControl";
    private const string LegacyName = "MicSwitch";
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly XNamespace TaskNamespace = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static bool IsElevated { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    private static string Command => $"\"{Environment.ProcessPath}\" {AutostartArgument}";

    /// <summary>This copy's executable when it is installed; null for a development or portable build.</summary>
    private string? InstalledExecutable => installer.Current is not null ? Environment.ProcessPath : null;

    /// <summary>
    /// Each user's own task, in a "MicControl" folder, so users of a shared all-users install don't replace each
    /// other's. Uninstall removes them all through <see cref="RemoveAllFor"/>.
    /// </summary>
    private static string TaskName => $@"{Name}\{Environment.UserName} ({Environment.UserDomainName})";

    // Cached: the tray menu reads this on every mute change, and the task query starts schtasks.exe. Only this
    // service changes the entries while the app runs; each change queries again.
    private bool? isEnabled;

    public bool IsEnabled => isEnabled ??= HasRunKey(Name) || HasScheduledTask(TaskName);

    public void SetEnabled(bool enabled)
    {
        try
        {
            Apply(enabled);
        }
        finally
        {
            isEnabled = null;
        }
    }

    private void Apply(bool enabled)
    {
        if (enabled)
        {
            // A task or Run key value pointing into a build folder outlives the build and keeps starting it after
            // MicControl is installed, so development and portable builds never register themselves.
            if (InstalledExecutable is null)
            {
                LogAutostartRefusedNotInstalled(Environment.ProcessPath ?? "unknown");
                throw new InvalidOperationException("Only an installed copy of MicControl can start with Windows. Run the setup to install it.");
            }

            if (IsElevated)
            {
                var exitCode = CreateTask();
                LogAutostartTaskCreated(TaskName, Command, exitCode);
                if (exitCode != 0)
                {
                    throw new InvalidOperationException("Windows couldn't create the startup task.");
                }
            }
            else
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
                key.SetValue(Name, Command);
                LogAutostartRunKeySet(Command);
            }

            return;
        }

        using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
        {
            key?.DeleteValue(Name, throwOnMissingValue: false);
        }

        if (HasScheduledTask(TaskName) && Schtasks($"/Delete /F /TN \"{TaskName}\"") != 0)
        {
            throw new InvalidOperationException("Run MicControl as administrator to remove the elevated startup task.");
        }

        LogAutostartRemoved();
    }

    /// <summary>
    /// For uninstall: removes every "Start with Windows" entry that starts <paramref name="executablePath"/>: each
    /// user's task in the \MicControl\ folder (an all-users uninstall runs as admin, so it can remove them all), and
    /// the current user's Run key value. Other users' Run key values live in their own
    /// registry hives; left behind, they just point at a missing program.
    /// </summary>
    public static void RemoveAllFor(string executablePath)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true))
        {
            if (Starts(key?.GetValue(Name) as string, executablePath))
            {
                key!.DeleteValue(Name, throwOnMissingValue: false);
            }
        }

        if (Type.GetTypeFromProgID("Schedule.Service") is not { } type)
        {
            return;
        }

        try
        {
            dynamic scheduler = Activator.CreateInstance(type)!;
            scheduler.Connect();
            dynamic root = scheduler.GetFolder(@"\");
            dynamic folder = scheduler.GetFolder(@"\" + Name);
            dynamic tasks = folder.GetTasks(1);
            for (int i = tasks.Count; i >= 1; i--)
            {
                dynamic task = tasks.Item(i);
                if (Starts(ProgramOf(task), executablePath))
                {
                    folder.DeleteTask((string)task.Name, 0);
                }
            }

            root.DeleteFolder(Name, 0);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException
            or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        {
            // No scheduler service, no folder, or the folder still holds tasks of another copy: uninstall carries on,
            // and a task left behind points at a missing program.
        }

        // A task someone else put in the folder may have no program action; it's skipped, not fatal.
        static string? ProgramOf(dynamic task)
        {
            try
            {
                return (string)task.Definition.Actions.Item(1).Path;
            }
            catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException
                or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                return null;
            }
        }

        static bool Starts(string? command, string exe) => AutostartCommand.Starts(command, exe);
    }

    /// <summary>
    /// Replaces autostart entries left by MicSwitch with MicControl ones (keeping autostart on if it was).
    /// Only entries whose executable is gone are taken over; an installed MicSwitch (e.g. 1.x) keeps its own.
    /// </summary>
    public void MigrateLegacyEntries()
    {
        if (InstalledExecutable is null)
        {
            return;
        }

        var runKey = GetRunKey(LegacyName);
        var taskCommand = GetScheduledTaskCommand(LegacyName);
        var staleRunKey = AutostartCommand.IsStale(runKey, File.Exists);
        var staleTask = AutostartCommand.IsStale(taskCommand, File.Exists);
        LogLegacyEntries(runKey ?? "none", staleRunKey, taskCommand ?? "none", staleTask);
        if (!staleRunKey && !staleTask)
        {
            return;
        }

        if (staleRunKey)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
            key?.DeleteValue(LegacyName, throwOnMissingValue: false);
        }

        if (staleTask)
        {
            // Needs elevation; if it fails the old task just points at a missing executable.
            var exitCode = Schtasks($"/Delete /F /TN \"{LegacyName}\"");
            LogLegacyTaskDeleted(exitCode);
        }

        if (!IsEnabled)
        {
            SetEnabled(true);
        }
    }

    /// <summary>
    /// Run by an installed copy at every start. Takes over this user's entry when it starts something that isn't an
    /// installed copy (a development build, a portable copy, a deleted program), and replaces a task of this copy that
    /// an older MicControl made with the scheduler's defaults (which end the app 72 hours after sign-in). The task
    /// needs elevation, as creating it does; without it only the Run key is checked.
    /// </summary>
    public void RepairEntries()
    {
        if (InstalledExecutable is not { } self)
        {
            return;
        }

        var installed = new[] { InstallScope.AllUsers, InstallScope.CurrentUser }
            .Select(installer.Find)
            .OfType<InstalledCopy>()
            .Select(copy => Path.Combine(copy.Directory, InstallLayout.ExecutableName))
            .ToArray();

        if (!IsElevated)
        {
            var runKey = GetRunKey(Name);
            if (AutostartCommand.ShouldTakeOver(runKey, self, installed))
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKeyPath);
                key.SetValue(Name, Command);
                LogAutostartTakenOver("Run key", runKey!, Command);
                isEnabled = null;
            }

            return;
        }

        var (exitCode, xml) = SchtasksWithOutput($"/Query /TN \"{TaskName}\" /XML");
        if (exitCode != 0)
        {
            return;
        }

        // The task's Command is quoted when the path has spaces or was written by schtasks /TR.
        var program = GetTaskCommand(xml);
        if (AutostartCommand.ShouldTakeOver(program, self, installed))
        {
            var replaced = CreateTask();
            LogAutostartTakenOver(TaskName, program!, $"{Command} (result {replaced})");
            isEnabled = null;
            return;
        }

        if (!AutostartTask.NeedsRepair(xml))
        {
            return;
        }

        if (!AutostartCommand.Starts(program, self))
        {
            LogAutostartTaskNotRepaired(TaskName, program ?? "none");
            return;
        }

        var created = CreateTask();
        LogAutostartTaskRepaired(TaskName, created);
        isEnabled = null;
    }

    /// <summary>
    /// Creates (or replaces) this user's task from <see cref="AutostartTask.CreateXml"/> through the Task Scheduler
    /// API, which creates the \MicControl\ folder as needed. The XML is passed in memory: a temp file for
    /// <c>schtasks /XML</c> could be swapped by another process before this elevated one registers it. Returns 0, or
    /// the error's HRESULT.
    /// </summary>
    private static int CreateTask()
    {
        const int CreateOrUpdate = 6;
        const int InteractiveToken = 3;
        var user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var xml = AutostartTask.CreateXml(Environment.ProcessPath!, AutostartArgument, user);
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("Task Scheduler isn't available.");
        try
        {
            dynamic scheduler = Activator.CreateInstance(type)!;
            scheduler.Connect();
            scheduler.GetFolder(@"\").RegisterTask(@"\" + TaskName, xml, CreateOrUpdate, null, null, InteractiveToken, null);
            return 0;
        }
        catch (System.Runtime.InteropServices.COMException ex)
        {
            return ex.HResult;
        }
        catch (UnauthorizedAccessException ex)
        {
            return ex.HResult;
        }
    }

    private static bool HasRunKey(string name) => GetRunKey(name) is not null;

    private static string? GetRunKey(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(name) as string;
    }

    private static bool HasScheduledTask(string name) => Schtasks($"/Query /TN \"{name}\"") == 0;

    /// <summary>The program the task's first action runs, or null if there is no such task.</summary>
    private static string? GetScheduledTaskCommand(string name)
    {
        var (exitCode, output) = SchtasksWithOutput($"/Query /TN \"{name}\" /XML");
        return exitCode == 0 ? GetTaskCommand(output) : null;
    }

    private static string? GetTaskCommand(string xml)
    {
        try
        {
            return XDocument.Parse(xml).Descendants(TaskNamespace + "Exec").Elements(TaskNamespace + "Command").FirstOrDefault()?.Value;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static int Schtasks(string arguments) => SchtasksWithOutput(arguments).ExitCode;

    private static (int ExitCode, string Output) SchtasksWithOutput(string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("schtasks.exe", arguments)
        {
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        })!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        errors.Wait();
        return (process.ExitCode, output);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Autostart: scheduled task {Task} created for {Command} (result {ExitCode})")]
    private partial void LogAutostartTaskCreated(string task, string command, int exitCode);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autostart: replaced scheduled task {Task}, which had a time limit or battery rules (result {ExitCode})")]
    private partial void LogAutostartTaskRepaired(string task, int exitCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autostart: scheduled task {Task} has a time limit or battery rules but starts {Program}, not this copy, so it was left alone")]
    private partial void LogAutostartTaskNotRepaired(string task, string program);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autostart: {Entry} started {Old}, which isn't an installed copy; it now starts {New}")]
    private partial void LogAutostartTakenOver(string entry, string old, string @new);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Autostart: not registered, because {Program} isn't an installed copy")]
    private partial void LogAutostartRefusedNotInstalled(string program);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autostart: Run key set to {Command}")]
    private partial void LogAutostartRunKeySet(string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "Autostart removed")]
    private partial void LogAutostartRemoved();

    [LoggerMessage(Level = LogLevel.Information, Message = "MicSwitch autostart entries: Run key {RunKey} (program gone: {RunKeyStale}); task {Task} (program gone: {TaskStale})")]
    private partial void LogLegacyEntries(string runKey, bool runKeyStale, string task, bool taskStale);

    [LoggerMessage(Level = LogLevel.Information, Message = "Removed the MicSwitch scheduled task (schtasks exit {ExitCode})")]
    private partial void LogLegacyTaskDeleted(int exitCode);
}
