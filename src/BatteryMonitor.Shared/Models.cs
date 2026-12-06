namespace BatteryMonitor.Shared;

/// <summary>One battery reading. Null capacity/rate fields mean the battery device did not answer.</summary>
/// <param name="Percent">0-100, or -1 when the OS did not report a value.</param>
/// <param name="RateMw">Signed rate in mW. Negative while discharging.</param>
public sealed record BatterySample(
    DateTime Utc,
    int Percent,
    bool OnAc,
    int? RateMw,
    int? RemainingMwh,
    int? FullMwh);

/// <summary>One process in one sampling loop.</summary>
/// <remarks>
/// EnergyMwh is an ESTIMATE: it is the process's share of the measured battery energy
/// for the interval, split by CPU time (see <see cref="EnergyAttribution"/>).
/// Elevated is a live-only flag (not stored): see <see cref="ProcessSampler"/> for the heuristic.
/// </remarks>
public sealed record ProcessSample(
    DateTime Utc,
    int Pid,
    int ParentPid,
    string Name,
    string? Path,
    double CpuPercent,
    long CpuMsDelta,
    long WorkingSetBytes,
    string? ServiceNames,
    double EnergyMwh,
    bool Elevated = false,
    double ChipMwh = 0,
    long ReadBytes = 0,
    long WriteBytes = 0);

/// <summary>A power state change. Kind is one of: sleep, resume, ac_on, ac_off.</summary>
public sealed record PowerEvent(DateTime Utc, string Kind, int Percent, string? Detail);
