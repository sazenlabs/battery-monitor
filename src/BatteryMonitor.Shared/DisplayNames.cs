using System.Collections.Concurrent;
using System.Diagnostics;

namespace BatteryMonitor.Shared;

/// <summary>Friendly app names from the exe's version resource. Cached per path; falls back to the exe name.</summary>
public static class DisplayNames
{
    private static readonly ConcurrentDictionary<string, string?> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string Resolve(string? path, string exeName)
    {
        // Only local files are opened: the service runs as SYSTEM, and a network path would send it to that server.
        if (!string.IsNullOrEmpty(path) && LocalPath.IsLocal(path))
        {
            var found = Cache.GetOrAdd(path, static p =>
            {
                try
                {
                    var vi = FileVersionInfo.GetVersionInfo(p);
                    foreach (var c in new[] { vi.FileDescription, vi.ProductName })
                        if (!string.IsNullOrWhiteSpace(c)) return Friendly(c.Trim(), p, Path.GetFileName(p));
                }
                catch { /* unreadable file: fall back */ }
                return null;
            });
            if (found is not null) return found;
        }
        return Friendly(exeName, path, exeName);
    }

    private static readonly string[] JdkMarkers =
        { "zulu", "openjdk", "temurin", "platform se binary", "adoptium", "corretto", "java(tm)", "hotspot", "graalvm", "microsoft build of openjdk" };

    /// <summary>Maps raw version-resource descriptions to what a person would call the app. Pure.</summary>
    public static string Friendly(string description, string? path, string? exeName)
    {
        var exe = (exeName ?? "").ToLowerInvariant();
        if (exe is "java.exe" or "javaw.exe")
        {
            var d = description.ToLowerInvariant();
            if (d == "java" || d == exe || JdkMarkers.Any(d.Contains)) return "Java";
        }
        if (exe.StartsWith("qemu-system", StringComparison.Ordinal) && (path ?? "").Contains("emulator", StringComparison.OrdinalIgnoreCase))
            return "Android Emulator";
        return description;
    }
}
