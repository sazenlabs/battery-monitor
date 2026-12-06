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

    /// <summary>
    /// Splits the CPU chip's measured energy (package power × time, from the PawnIO sensors) by CPU time: a process
    /// that kept one of the N logical processors busy for the whole interval gets 1/N of it. The part no process
    /// used (idle, memory controller, graphics) stays unassigned. Works on AC too, where the battery measures nothing.
    /// Estimates only.
    /// </summary>
    public static List<ProcessSample> AttributeChip(IReadOnlyList<ProcessSample> procs, double chipMwh, double elapsedMs, int logicalProcessors)
    {
        double capacity = elapsedMs * Math.Max(1, logicalProcessors);
        if (chipMwh <= 0 || capacity <= 0) return procs.ToList();
        long total = 0;
        foreach (var p in procs) total += Math.Max(0, p.CpuMsDelta);
        double scale = total > capacity ? capacity / total : 1; // counters can overshoot a little
        return procs.Select(p => p with { ChipMwh = Math.Max(0, p.CpuMsDelta) * scale / capacity * chipMwh }).ToList();
    }
}
