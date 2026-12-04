namespace BatteryMonitor.Shared;

/// <summary>
/// Splits measured battery energy across processes.
/// </summary>
/// <remarks>
/// ESTIMATES ONLY. The battery reports total energy, not per-process energy.
/// This model assumes 70% of the interval energy follows CPU time, and the remaining
/// 30% is baseline (screen, idle, chipset). The 30% is not assigned to any process;
/// the database stores it on the battery row instead. Real per-process draw will differ
/// (GPU, disk and network work are ignored in stage 1).
/// </remarks>
public static class EnergyAttribution
{
    /// <summary>Fraction of interval energy split across processes by CPU time.</summary>
    public const double ProcessShare = 0.7;

    /// <summary>Energy not assigned to processes (screen, idle). Stored on the battery row.</summary>
    public static double BaselineMwh(double intervalEnergyMwh) => intervalEnergyMwh * (1 - ProcessShare);

    /// <summary>
    /// Returns a new list where each process has EnergyMwh set to its estimated share.
    /// The shares sum to ProcessShare times intervalEnergyMwh, or 0 when no process used CPU.
    /// </summary>
    public static List<ProcessSample> Attribute(IReadOnlyList<ProcessSample> procs, double intervalEnergyMwh)
    {
        long totalCpuMs = 0;
        foreach (var p in procs) totalCpuMs += Math.Max(0, p.CpuMsDelta);

        var result = new List<ProcessSample>(procs.Count);
        foreach (var p in procs)
        {
            double share = totalCpuMs > 0 && intervalEnergyMwh > 0
                ? (double)Math.Max(0, p.CpuMsDelta) / totalCpuMs * intervalEnergyMwh * ProcessShare
                : 0;
            result.Add(p with { EnergyMwh = share });
        }
        return result;
    }
}
