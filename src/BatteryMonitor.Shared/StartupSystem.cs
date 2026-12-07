using System.Diagnostics;
using System.Security.Principal;
using Microsoft.Win32;

namespace BatteryMonitor.Shared;

/// <summary>Reads the machine's startup items. Read only; nothing here changes anything.</summary>
public interface IStartupSource
{
    /// <summary>HKCU Run and the user's Startup folder: only meaningful in the signed-in user's own process.</summary>
    List<StartupItemRaw> EnumerateUser();
    /// <summary>HKLM Run (64 and 32 bit), the common Startup folder, logon/boot tasks and automatic services.</summary>
    List<StartupItemRaw> EnumerateMachine();
}

public static class StartupSystem
{
    public const string RunPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string RunPath32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    public const string ApprovedPath = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved";

    /// <summary>True for an administrator or LocalSystem process, which is what changing HKLM, tasks and services needs.</summary>
    public static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            if (id.IsSystem) return true;
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception) { return false; }
    }
}

public sealed class SystemStartupSource : IStartupSource
{
    public List<StartupItemRaw> EnumerateUser()
    {
        var list = new List<StartupItemRaw>();
        Safe(() => RunKey(list, Registry.CurrentUser, StartupSystem.RunPath, "HKCU", "Run", true, "Registry · current user"));
        Safe(() => Folder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), "user", true, "Startup folder · current user"));
        return list;
    }

    public List<StartupItemRaw> EnumerateMachine()
    {
        var list = new List<StartupItemRaw>();
        Safe(() => RunKey(list, Registry.LocalMachine, StartupSystem.RunPath, "HKLM", "Run", false, "Registry · all users"));
        Safe(() => RunKey(list, Registry.LocalMachine, StartupSystem.RunPath32, "HKLM", "Run32", false, "Registry · all users (32-bit)"));
        Safe(() => Folder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), "common", false, "Startup folder · all users"));
        Safe(() => Tasks(list));
        Safe(() => Services(list));
        return list;
    }

    private static void Safe(Action a)
    {
        try { a(); }
        catch (Exception ex) { Debug.WriteLine("Startup enumeration step failed: " + ex.Message); }
    }

    private static string? LabelFor(string? exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        var stem = StartupCommand.ExeStem(exePath) ?? exePath;
        // A task's action path can be set by any user; a network path is never opened as SYSTEM.
        return DisplayNames.Resolve(LocalPath.IsLocal(exePath) && File.Exists(exePath) ? exePath : null, stem);
    }

    private static string Nice(string name, string? label) => !string.IsNullOrWhiteSpace(label) && !label.Equals(name, StringComparison.OrdinalIgnoreCase) && label.Length <= 48 ? label : name;

    private static void RunKey(List<StartupItemRaw> list, RegistryKey hive, string path, string scope, string key, bool user, string source)
    {
        using var k = hive.OpenSubKey(path);
        if (k is null) return;
        var reg = new RegistryStartup();
        foreach (var name in k.GetValueNames())
        {
            if (name.Length == 0) continue;
            var cmd = k.GetValue(name) as string;
            var exe = StartupCommand.ExtractExe(cmd);
            var label = LabelFor(exe);
            var id = StartupId.Make("run", scope, key, name);
            bool enabled = StartupApproved.IsEnabled(reg.ReadApproved(StartupId.Approved(id)!));
            list.Add(new StartupItemRaw(id, Nice(name, label), "run", source, user, cmd, exe, label, enabled));
        }
    }

    private static void Folder(List<StartupItemRaw> list, string dir, string scope, bool user, string source)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var reg = new RegistryStartup();
        foreach (var file in Directory.EnumerateFiles(dir))
        {
            var fname = Path.GetFileName(file);
            if (fname.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
            string? exe = file;
            if (file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) exe = ShortcutTarget(file) ?? file;
            var label = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? LabelFor(exe) : null;
            var id = StartupId.Make("folder", scope, "StartupFolder", fname);
            bool enabled = StartupApproved.IsEnabled(reg.ReadApproved(StartupId.Approved(id)!));
            list.Add(new StartupItemRaw(id, Nice(Path.GetFileNameWithoutExtension(fname), label), "folder", source, user, file, exe, label, enabled));
        }
    }

    private static string? ShortcutTarget(string lnk)
    {
        try
        {
            var t = Type.GetTypeFromProgID("WScript.Shell");
            if (t is null) return null;
            dynamic shell = Activator.CreateInstance(t)!;
            try
            {
                dynamic sc = shell.CreateShortcut(lnk);
                string target = sc.TargetPath;
                return string.IsNullOrWhiteSpace(target) ? null : target;
            }
            finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
        }
        catch (Exception) { return null; }
    }

    private static void Tasks(List<StartupItemRaw> list)
    {
        var t = Type.GetTypeFromProgID("Schedule.Service");
        if (t is null) return;
        dynamic svc = Activator.CreateInstance(t)!;
        svc.Connect();
        Walk(list, svc.GetFolder("\\"));
    }

    private static void Walk(List<StartupItemRaw> list, dynamic folder)
    {
        foreach (dynamic task in folder.GetTasks(1))
        {
            try
            {
                dynamic def = task.Definition;
                bool starts = false, logon = false;
                foreach (dynamic trig in def.Triggers)
                {
                    int type = trig.Type;
                    if (type == 8) starts = true;      // TASK_TRIGGER_BOOT
                    else if (type == 9) { starts = true; logon = true; } // TASK_TRIGGER_LOGON
                }
                if (!starts) continue;
                string path = task.Path;
                string? command = null, exe = null;
                foreach (dynamic action in def.Actions)
                {
                    if ((int)action.Type != 0) continue; // TASK_ACTION_EXEC
                    string actPath = action.Path;
                    string? args = action.Arguments;
                    command = actPath + (string.IsNullOrWhiteSpace(args) ? "" : " " + args);
                    exe = StartupCommand.ExtractExe(actPath);
                    break;
                }
                var label = LabelFor(exe);
                list.Add(new StartupItemRaw(StartupId.Make("task", "machine", "task", path), StartupClassifier.TaskName((string)task.Name), "task",
                    logon ? "Scheduled task · at sign-in" : "Scheduled task · at startup", false, command, exe, label, (bool)task.Enabled));
            }
            catch (Exception ex) { Debug.WriteLine("Task skipped: " + ex.Message); }
        }
        foreach (dynamic sub in folder.GetFolders(0)) Walk(list, sub);
    }

    private static void Services(List<StartupItemRaw> list)
    {
        using var root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services");
        if (root is null) return;
        foreach (var name in root.GetSubKeyNames())
        {
            try
            {
                using var k = root.OpenSubKey(name);
                if (k is null) continue;
                if (k.GetValue("Start") is not int start || start != 2) continue;           // automatic only
                if (k.GetValue("Type") is not int type || (type & 0x30) == 0) continue;     // own or shared process, not drivers
                var image = k.GetValue("ImagePath") as string;
                var exe = StartupCommand.ExtractExe(image);
                bool delayed = k.GetValue("DelayedAutostart") is int d && d == 1;
                var display = k.GetValue("DisplayName") as string;
                var label = LabelFor(exe);
                var shown = string.IsNullOrWhiteSpace(display) || display.StartsWith('@') ? Nice(name, label) : display;
                list.Add(new StartupItemRaw(StartupId.Make("service", "machine", "service", name), shown, "service",
                    delayed ? "Service · automatic, delayed" : "Service · automatic", false, image, exe, label, true,
                    delayed ? "AutomaticDelayed" : "Automatic"));
            }
            catch (Exception ex) { Debug.WriteLine("Service skipped: " + ex.Message); }
        }
    }
}

/// <summary>The real StartupApproved registry values.</summary>
public sealed class RegistryStartup : IStartupRegistry
{
    private static string KeyPath(ApprovedRef r) => StartupSystem.ApprovedPath + "\\" + r.Key;

    public byte[]? ReadApproved(ApprovedRef r)
    {
        using var k = (r.Machine ? Registry.LocalMachine : Registry.CurrentUser).OpenSubKey(KeyPath(r));
        return k?.GetValue(r.ValueName) as byte[];
    }

    public void WriteApproved(ApprovedRef r, byte[] data)
    {
        using var k = (r.Machine ? Registry.LocalMachine : Registry.CurrentUser).CreateSubKey(KeyPath(r), writable: true)
            ?? throw new UnauthorizedAccessException();
        k.SetValue(r.ValueName, data, RegistryValueKind.Binary);
    }
}

/// <summary>Reads start types from the registry and changes them with sc.exe, which needs administrator rights.</summary>
public sealed class ScServiceConfig : IServiceConfig
{
    public string? GetStartType(string name)
    {
        using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
        if (k?.GetValue("Start") is not int start) return null;
        return start switch
        {
            2 => k.GetValue("DelayedAutostart") is int d && d == 1 ? "AutomaticDelayed" : "Automatic",
            3 => "Manual",
            4 => "Disabled",
            _ => "Other",
        };
    }

    public string? SetStartType(string name, string startType)
    {
        var arg = startType switch
        {
            "Automatic" => "auto",
            "AutomaticDelayed" => "delayed-auto",
            "Manual" => "demand",
            "Disabled" => "disabled",
            _ => null,
        };
        if (arg is null) return "Unknown start type " + startType + ".";
        var psi = new ProcessStartInfo("sc.exe")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        psi.ArgumentList.Add("config"); psi.ArgumentList.Add(name); psi.ArgumentList.Add("start="); psi.ArgumentList.Add(arg);
        using var p = Process.Start(psi);
        if (p is null) return "Could not run sc.exe.";
        var outTask = p.StandardOutput.ReadToEndAsync();
        if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return "sc.exe did not finish."; }
        if (p.ExitCode == 0) return null;
        if (p.ExitCode == 5) return StartupManager.NeedsAdmin;
        return "sc.exe failed (" + p.ExitCode + "): " + outTask.GetAwaiter().GetResult().Trim();
    }
}

/// <summary>Enables and disables scheduled tasks through the Task Scheduler COM API.</summary>
public sealed class ComTaskConfig : ITaskConfig
{
    private static dynamic Connect()
    {
        var t = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler is not available.");
        dynamic svc = Activator.CreateInstance(t)!;
        svc.Connect();
        return svc;
    }

    private static dynamic? Find(string path)
    {
        try
        {
            dynamic svc = Connect();
            int cut = path.LastIndexOf('\\');
            dynamic folder = svc.GetFolder(cut <= 0 ? "\\" : path[..cut]);
            return folder.GetTask(path[(cut + 1)..]);
        }
        catch (System.Runtime.InteropServices.COMException) { return null; }
    }

    public bool? GetEnabled(string path)
    {
        dynamic? t = Find(path);
        return t is null ? null : (bool)t.Enabled;
    }

    public string? SetEnabled(string path, bool enabled)
    {
        try
        {
            dynamic? t = Find(path);
            if (t is null) return "The scheduled task was not found any more.";
            t.Enabled = enabled;
            return null;
        }
        catch (UnauthorizedAccessException) { return StartupManager.NeedsAdmin; }
        catch (System.Runtime.InteropServices.COMException ex) when ((uint)ex.HResult == 0x80070005) { return StartupManager.NeedsAdmin; }
    }
}
