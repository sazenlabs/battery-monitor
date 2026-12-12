using System.Globalization;

namespace BatteryMonitor.Shared;

/// <summary>Text shown by the tray: tooltip and menu header. Pure so it can be tested.</summary>
public static class TrayText
{
    public const int MaxTooltip = 127;
    public const string ServiceDown = "Battery Monitor: service not running";

    public static string TimeLeft(double? minutes)
    {
        if (minutes is not double m || m < 0) return "";
        int total = (int)Math.Round(m);
        int h = total / 60, mm = total % 60;
        return h > 0 ? $"~{h} h {mm} m" : $"~{mm} m";
    }

    /// <summary>
    /// "53% · −9.4 W · ~2 h 55 m". On the charger: "60% · +33.0 W · 90% in ~1 h 5 m", "89% · 0.0 W · charging paused at limit",
    /// "full" or "charger too weak". Unknown rate shows only what is known.
    /// </summary>
    public static string Summary(StatusDto? s)
    {
        if (s is null) return ServiceDown;
        var parts = new List<string> { s.Percent >= 0 ? $"{s.Percent}%" : "?%" };
        if ((s.Speed?.SpeedMw ?? s.RateMw) is int rate)
        {
            string sign = rate < 0 ? "−" : rate > 0 ? "+" : "";
            parts.Add($"{sign}{Math.Abs(rate) / 1000.0:0.0} W");
        }
        if (s.OnAc)
        {
            var sp = s.Speed;
            switch (sp?.State)
            {
                case "charging" when sp.MinutesToTarget is double m && sp.TargetPct is int tg:
                    parts.Add($"{tg}% in {TimeLeft(m)}"); break;
                case "held": parts.Add("charging paused at limit"); break;
                case "full": parts.Add("full"); break;
                case "weak_charger": parts.Add("charger too weak"); break;
                default: parts.Add("on AC"); break;
            }
        }
        else if (TimeLeft(s.TimeLeftMinutes) is { Length: > 0 } t) parts.Add(t);
        return string.Join(" · ", parts);
    }

    /// <summary>"java.exe" becomes "Java".</summary>
    public static string FriendlyName(string name)
    {
        var n = name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
        return n.Length == 0 ? name : char.ToUpperInvariant(n[0]) + n[1..];
    }

    /// <summary>"~25 min" or "~1 h 05 m".</summary>
    public static string Gain(double minutes)
    {
        int m = Math.Max(1, (int)Math.Round(minutes));
        return m >= 60 ? $"~{m / 60} h {m % 60:00} m" : $"~{m} min";
    }

    /// <summary>"closing Java adds ~25 min" for the best what-if, or "" when there is none.</summary>
    public static string WhatIfText(StatusDto? s)
    {
        if (s is null || s.OnAc || s.WhatIf is not { Count: > 0 } w) return "";
        var best = w.Where(x => x.GainMinutes >= 1).OrderByDescending(x => x.Watts).FirstOrDefault();
        return best is null ? "" : $"closing {FriendlyName(best.Name)} adds {Gain(best.GainMinutes)}";
    }

    public static string Tooltip(StatusDto? s)
    {
        var t = Summary(s);
        if (WhatIfText(s) is { Length: > 0 } w && t.Length + 3 + w.Length <= MaxTooltip) t += " · " + w;
        return t.Length <= MaxTooltip ? t : t[..MaxTooltip];
    }

    /// <summary>Balloon title for an alert kind. charge_high takes its percent from the message ("Charged to 80%. ...").</summary>
    public static string AlertTitle(AlertDto a)
    {
        switch (a.Kind)
        {
            case "stuck": return $"{a.Name} may be stuck";
            case "drain": return "Battery draining fast";
            case "charge_high":
            {
                var m = System.Text.RegularExpressions.Regex.Match(a.Message, @"\d+%");
                return m.Success ? $"Charged to {m.Value}" : "Battery charged";
            }
            case "battery_low": return "Battery low";
            case "autokill": return a.Message.StartsWith("Could not", StringComparison.Ordinal) ? $"Could not stop {a.Name}" : $"Auto-killed {a.Name}";
            case "saver": return a.Message.StartsWith("Battery saver off", StringComparison.Ordinal) ? "Battery saver off" : "Battery saver on";
            case "unexpected_wake": return "Unexpected wake";
            case "summary": return "Today's battery summary";
            case "unusual":
            {
                var m = System.Text.RegularExpressions.Regex.Match(a.Message, @"^Draining [\d.]+× your usual");
                return m.Success ? m.Value : "Unusual battery drain";
            }
            case "charging_habit": return "Charging habit";
            case "weekly": return "Weekly battery report";
            case "heat": return "CPU running hot";
            case "unclean_shutdown": return "Laptop shut down without warning";
            case "system_restart": return a.Name == "Windows Update" ? "Windows Update restarted the laptop" : "Windows restarted the laptop";
            default: return "Battery Monitor";
        }
    }

    /// <summary>True for alerts that deserve the warning icon.</summary>
    public static bool IsWarning(string kind) => kind is "stuck" or "drain" or "unusual" or "battery_low" or "unexpected_wake" or "autokill" or "heat" or "unclean_shutdown" or "system_restart";
}
