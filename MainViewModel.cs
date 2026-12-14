using System.Collections.ObjectModel;
using System.ComponentModel;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker;

public sealed class MainViewModel : INotifyPropertyChanged
{
    public ObservableCollection<AppUsageRecord> Records { get; } = [];
    internal ObservableCollection<AppUsageRecord> RankedApps { get; } = [];

    private bool _showAppTotals;
    public bool ShowAppTotals
    {
        get => _showAppTotals;
        set
        {
            if (_showAppTotals == value) return;
            _showAppTotals = value;
            Notify(nameof(ListedRecords));
        }
    }

    public ObservableCollection<AppUsageRecord> ListedRecords => ShowAppTotals ? RankedApps : Records;

    public DateTime SelectedDate { get; set; } = DateTime.Today;
    public DateTime? SelectedEndDate { get; set; }
    public bool IsDateRangeSelected => SelectedEndDate.HasValue;
    public TimePeriod CurrentTimePeriod => IsDateRangeSelected ? TimePeriod.Weekly : TimePeriod.Daily;
    public ChartViewMode CurrentChartViewMode => IsDateRangeSelected ? ChartViewMode.Daily : ChartViewMode.Hourly;
    public string ChartViewModeLabel => CurrentChartViewMode == ChartViewMode.Hourly ? "Hourly View" : "Daily View";

    private bool _isTracking;
    public bool IsTracking
    {
        get => _isTracking;
        set
        {
            if (_isTracking == value) return;
            _isTracking = value;
            Notify(nameof(IsTracking));
            Notify(nameof(TrackingStatusText));
        }
    }

    private PersistenceHealthStatus _persistenceHealth = PersistenceHealthStatus.Healthy;
    public PersistenceHealthStatus PersistenceHealth
    {
        get => _persistenceHealth;
        set
        {
            if (_persistenceHealth == value) return;
            _persistenceHealth = value;
            Notify(nameof(PersistenceHealth));
            Notify(nameof(TrackingStatusText));
        }
    }

    public string TrackingStatusText
    {
        get
        {
            string status = IsTracking ? "Active" : "Paused";
            return PersistenceHealth switch
            {
                PersistenceHealthStatus.FatalIssue => $"{status} · Data issue",
                PersistenceHealthStatus.RetryableIssue => $"{status} · Saving delayed",
                PersistenceHealthStatus.HistoryIncomplete => $"{status} · Some usage not saved",
                PersistenceHealthStatus.DamagedHistory => $"{status} · History damaged; not saving",
                _ => status
            };
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
