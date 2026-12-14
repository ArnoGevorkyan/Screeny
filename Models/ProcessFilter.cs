using System.Diagnostics;

namespace ScreenTimeTracker.Models;

public static class ProcessFilter
{
    public static readonly HashSet<string> IgnoredProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm", "csrss", "services", "svchost", "winlogon", "wininit", "lsass", "smss", "System", "Registry",
        "MsMpEng", "SecurityHealthService", "smartscreen",
        "TiWorker", "UsoClient",
        "audiodg",
        "explorer", "Microsoft Windows", "Windows Shell Experience",
        Process.GetCurrentProcess().ProcessName
    };

    public static bool ShouldIgnoreProcess(string processName) =>
        string.IsNullOrEmpty(processName) ||
        IgnoredProcesses.Contains(processName) ||
        processName.StartsWith("Microsoft Windows", StringComparison.OrdinalIgnoreCase) ||
        processName.StartsWith("Windows ", StringComparison.OrdinalIgnoreCase) ||
        processName.Contains("Shell Experience", StringComparison.OrdinalIgnoreCase);
}
