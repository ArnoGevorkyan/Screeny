namespace ScreenTimeTracker.Models
{
    public enum PersistenceHealthStatus
    {
        Healthy,
        RetryableIssue,
        FatalIssue,
        HistoryIncomplete,
        DamagedHistory
    }
}
