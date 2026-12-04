using System.Text.RegularExpressions;

namespace BatteryMonitor.Shared;

/// <summary>What <c>powercfg /lastwake</c> says woke the machine.</summary>
/// <param name="Kind">none, device, network, timer, power_button, other</param>
/// <param name="Description">Human text such as "HID Keyboard Device"; empty when no source was reported.</param>
/// <param name="Unexpected">True for a wake timer, a network adapter, or no/unknown source.</param>
public sealed record WakeSource(string Kind, string Description, bool Unexpected)
{
    /// <summary>"Woke by HID Keyboard Device", or "Woke by an unknown source".</summary>
    public string Detail => Description.Length > 0 ? $"Woke by {Description}" : "Woke by an unknown source";
}

/// <summary>Parses the English output of <c>powercfg /lastwake</c>. Pure, so it can be tested.</summary>
public static class LastWake
{
    private static readonly Regex Network = new(
        @"network|ethernet|wi-?fi|wireless|wlan|\blan\b|\bnic\b|gigabit|realtek pcie|killer", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static WakeSource Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return new WakeSource("none", "", true);

        // Split into "Wake Source [n]" blocks.
        var blocks = new List<Dictionary<string, string>>();
        Dictionary<string, string>? cur = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (Regex.IsMatch(line, @"^Wake Source \[\d+\]", RegexOptions.IgnoreCase))
            {
                cur = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                blocks.Add(cur);
                continue;
            }
            if (cur is null) continue;
            int i = line.IndexOf(':');
            if (i <= 0)
            {
                // Real output names a Fixed Feature source on a bare line, e.g. "Type: Fixed Feature" then "Power Button".
                if (line.Length > 0) cur.TryAdd("Text", line);
                continue;
            }
            var key = line[..i].Trim();
            var val = line[(i + 1)..].Trim();
            if (val.Length > 0) cur.TryAdd(key, val);
        }

        if (blocks.Count == 0) return new WakeSource("none", "", true);

        var parts = new List<string>();
        string kind = "other";
        bool unexpected = false;
        bool first = true;
        foreach (var b in blocks)
        {
            b.TryGetValue("Type", out var type);
            type ??= "";
            b.TryGetValue("Friendly Name", out var friendly);
            b.TryGetValue("Description", out var desc);
            b.TryGetValue("Owner", out var owner);
            b.TryGetValue("Text", out var bare);
            desc ??= bare;

            string k, text;
            if (type.Contains("timer", StringComparison.OrdinalIgnoreCase))
            {
                k = "timer";
                text = owner is null ? "a wake timer" : $"a wake timer ({OwnerShort(owner)})";
                unexpected = true;
            }
            else
            {
                text = friendly ?? desc ?? "";
                if (Network.IsMatch(text) || Network.IsMatch(b.GetValueOrDefault("Instance Path") ?? ""))
                {
                    k = "network";
                    unexpected = true;
                }
                else if (text.Contains("power button", StringComparison.OrdinalIgnoreCase)
                    || text.Contains("sleep button", StringComparison.OrdinalIgnoreCase))
                    k = "power_button";
                else
                    k = type.Equals("Device", StringComparison.OrdinalIgnoreCase) ? "device" : "other";
                if (text.Length == 0) { text = type; }
            }

            if (text.Length > 0) parts.Add(text);
            if (first || k is "timer" or "network") kind = k;
            first = false;
        }

        if (parts.Count == 0) return new WakeSource("none", "", true);
        return new WakeSource(kind, string.Join(", ", parts), unexpected);
    }

    // "[SERVICE] \Device\HarddiskVolume3\Windows\System32\svchost.exe (Schedule)" -> "svchost.exe (Schedule)"
    private static string OwnerShort(string owner)
    {
        var o = Regex.Replace(owner, @"^\[[A-Z]+\]\s*", "");
        int slash = o.LastIndexOf('\\');
        return slash >= 0 ? o[(slash + 1)..] : o;
    }
}
