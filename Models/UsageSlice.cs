using System.Globalization;

namespace ScreenTimeTracker.Models;

public enum PersistenceHealthStatus
{
    Healthy,
    RetryableIssue,
    FatalIssue,
    HistoryIncomplete,
    DamagedHistory
}

public enum ChartViewMode { Hourly, Daily }

public enum TimePeriod { Daily, Weekly, Custom }

public static class StartupLaunchPolicy
{
    public static bool ShouldShowWindow(bool startedFromWindowsStartup, bool isFirstRun) =>
        !startedFromWindowsStartup || isFirstRun;
}

public sealed record UsageSlice
{
    internal static readonly TimeSpan MaximumDuration = TimeSpan.FromHours(24);

    private UsageSlice(string processName, string applicationName, string windowTitle,
        DateTimeOffset startTime, DateTimeOffset endTime, TimeSpan duration)
    {
        ProcessName = processName;
        ApplicationName = applicationName;
        WindowTitle = windowTitle;
        StartTime = startTime;
        EndTime = endTime;
        Duration = duration;
        StorageKey = new(StoredUsageSliceKey.FormatDay(Date), ProcessName, StartTime.ToString("o"), EndTime.ToString("o"));
    }

    public string ProcessName { get; }
    public string ApplicationName { get; init; }
    public string WindowTitle { get; init; }
    public DateTimeOffset StartTime { get; }
    public DateTimeOffset EndTime { get; }
    public TimeSpan Duration { get; }
    public DateTime Date => StartTime.Date;
    internal StoredUsageSliceKey StorageKey { get; }

    public static bool TryCreate(
        string processName,
        string applicationName,
        string windowTitle,
        DateTimeOffset startTime,
        DateTimeOffset endTime,
        TimeSpan duration,
        out UsageSlice? slice)
    {
        slice = null;
        if (string.IsNullOrWhiteSpace(processName) || endTime <= startTime || duration <= TimeSpan.Zero)
            return false;

        if (duration > MaximumDuration)
            duration = MaximumDuration;

        var stableProcessName = processName.Trim();
        var stableApplicationName = string.IsNullOrWhiteSpace(applicationName)
            ? stableProcessName
            : applicationName.Trim();

        slice = new UsageSlice(
            stableProcessName,
            stableApplicationName,
            windowTitle?.Trim() ?? string.Empty,
            startTime,
            endTime,
            duration);
        return true;
    }
}

internal readonly record struct StoredUsageSliceKey(string Date, string Process, string Start, string End)
{
    public static string FormatDay(DateTime day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
}
