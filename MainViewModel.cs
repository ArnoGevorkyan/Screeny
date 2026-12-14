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
            Notify(ListedRecordsChanged);
        }
    }

    public ObservableCollection<AppUsageRecord> ListedRecords => ShowAppTotals ? RankedApps : Records;

    public DateTime SelectedDate { get; set; } = DateTime.Today;
    public DateTime? SelectedEndDate { get; set; }
    public bool IsDateRangeSelected => SelectedEndDate.HasValue;

    private bool _isTracking;
    public bool IsTracking
    {
        get => _isTracking;
        set
        {
            if (_isTracking == value) return;
            _isTracking = value;
            Notify(IsTrackingChanged);
            Notify(TrackingStatusTextChanged);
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
            Notify(PersistenceHealthChanged);
            Notify(TrackingStatusTextChanged);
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

    private static readonly PropertyChangedEventArgs ListedRecordsChanged = new(nameof(ListedRecords));
    private static readonly PropertyChangedEventArgs IsTrackingChanged = new(nameof(IsTracking));
    private static readonly PropertyChangedEventArgs PersistenceHealthChanged = new(nameof(PersistenceHealth));
    private static readonly PropertyChangedEventArgs TrackingStatusTextChanged = new(nameof(TrackingStatusText));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(PropertyChangedEventArgs args) =>
        PropertyChanged?.Invoke(this, args);
}
