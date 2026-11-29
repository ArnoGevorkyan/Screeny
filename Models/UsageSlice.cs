namespace ScreenTimeTracker.Models
{
    public sealed record UsageSlice
    {
        private UsageSlice(string processName, string applicationName, string windowTitle,
            DateTime startTime, DateTime endTime, TimeSpan duration)
        {
            ProcessName = processName;
            ApplicationName = applicationName;
            WindowTitle = windowTitle;
            StartTime = startTime;
            EndTime = endTime;
            Duration = duration;
            StorageKey = new(Date.ToString("yyyy-MM-dd"), ProcessName, StartTime.ToString("o"), EndTime.ToString("o"));
        }

        public string ProcessName { get; }
        public string ApplicationName { get; init; }
        public string WindowTitle { get; init; }
        public DateTime StartTime { get; }
        public DateTime EndTime { get; }
        public TimeSpan Duration { get; }
        public DateTime Date => StartTime.Date;
        internal StoredUsageSliceKey StorageKey { get; }

        public static bool TryCreate(
            string processName,
            string applicationName,
            string windowTitle,
            DateTime startTime,
            DateTime endTime,
            out UsageSlice? slice)
        {
            slice = null;

            if (string.IsNullOrWhiteSpace(processName))
            {
                return false;
            }

            if (endTime <= startTime)
            {
                return false;
            }

            var duration = endTime - startTime;
            if (duration.TotalHours > 24)
            {
                duration = TimeSpan.FromHours(24);
            }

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
        public bool Matches(string date, string process, string start, string? end) =>
            Process == process && Start == start && End == end && Date == date;
    }
}
