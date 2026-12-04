namespace BatteryMonitor.Shared;

public static class Paths
{
    public const string DefaultDataDir = @"C:\ProgramData\BatteryMonitor";
    public const string EnvVar = "BATTERYMONITOR_DATA";

    /// <summary>Data folder. The BATTERYMONITOR_DATA environment variable overrides the default.</summary>
    public static string DataDir
    {
        get
        {
            var env = Environment.GetEnvironmentVariable(EnvVar);
            return string.IsNullOrWhiteSpace(env) ? DefaultDataDir : env;
        }
    }

    /// <summary>SQLite file inside the data folder.</summary>
    public static string DbPath => Path.Combine(DataDir, "data.db");
}
