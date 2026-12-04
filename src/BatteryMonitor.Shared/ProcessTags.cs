namespace BatteryMonitor.Shared;

/// <summary>
/// Tags for the live process list.
/// <list type="bullet">
/// <item>app: the process owns a visible top-level window (same idea as Process.MainWindowHandle != 0).</item>
/// <item>service: ServiceNames is set (the process hosts at least one Windows service).</item>
/// <item>background: not an app and not a service (a user-level process with no window).</item>
/// <item>elevated: set by the sampler (access denied, not in the interactive session, or elevated token).</item>
/// <item>hidden: background, not elevated, not a Windows binary, and no window on itself, its parent or any process of the
/// same app (same exe name), so nothing on screen leads to it (a stray find.exe under a windowless bash is hidden;
/// a Brave helper under Brave, or dwm.exe, is not). An app group with a window is never hidden.</item>
/// </list>
/// Window ownership belongs to the user's session, so the tray supplies it; a SYSTEM service cannot see it.
/// </summary>
public static class ProcessTags
{
    public static (bool App, bool Background, bool Service, bool Elevated, bool Hidden) Compute(
        bool hasWindow, bool parentHasWindow, string? serviceNames, bool elevated,
        bool groupHasWindow = false, bool systemBinary = false)
    {
        bool service = !string.IsNullOrWhiteSpace(serviceNames);
        bool app = hasWindow;
        bool background = !app && !service;
        bool hidden = background && !elevated && !parentHasWindow && !groupHasWindow && !systemBinary;
        return (app, background, service, elevated, hidden);
    }

    /// <summary>True when the path is under the Windows directory (%SystemRoot%).</summary>
    public static bool IsWindowsBinary(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var root = Environment.GetEnvironmentVariable("SystemRoot") ?? @"C:\Windows";
        return IsUnder(path, root);
    }

    public static bool IsUnder(string path, string dir)
    {
        dir = dir.TrimEnd('\\', '/') + "\\";
        return path.StartsWith(dir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Recomputes every tag using the set of PIDs that own a visible window.</summary>
    public static ProcessesNowDto Apply(ProcessesNowDto dto, ISet<int> windowPids)
    {
        // An app group is every process with the same exe name; one window anywhere makes the whole group an app group.
        var groupsWithWindow = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in dto.Processes)
            if (windowPids.Contains(p.Pid)) groupsWithWindow.Add(p.Name);

        var list = new List<ProcessNowDto>(dto.Processes.Count);
        foreach (var p in dto.Processes)
        {
            var t = Compute(windowPids.Contains(p.Pid), windowPids.Contains(p.ParentPid), p.ServiceNames, p.Elevated,
                groupsWithWindow.Contains(p.Name), IsWindowsBinary(p.Path));
            list.Add(p with { App = t.App, Background = t.Background, Service = t.Service, Hidden = t.Hidden });
        }
        return dto with { Processes = list };
    }
}
