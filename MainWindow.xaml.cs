using System.Runtime.InteropServices;
using LiveChartsCore;
using LiveChartsCore.SkiaSharpView;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;
using ScreenTimeTracker.Services;
using Windows.Graphics;
using WinRT.Interop;

namespace ScreenTimeTracker;

public sealed partial class MainWindow : Window, IDisposable
{
    private const int WM_ENDSESSION = 0x0016;
    private const int WM_GETMINMAXINFO = 0x0024;
    private const int WM_POWERBROADCAST = 0x0218;
    private const int PBT_APMSUSPEND = 0x0004;
    private const int PBT_APMRESUMEAUTOMATIC = 0x0012;
    private const int PBT_POWERSETTINGCHANGE = 0x8013;
    private const int DEVICE_NOTIFY_WINDOW_HANDLE = 0x00000000;
    private const int GWLP_WNDPROC = -4;

    private static readonly Guid GuidConsoleDisplayState = new(0x6fe69556, 0x704a, 0x47a0, 0x8f, 0x24, 0xc2, 0x8d, 0x93, 0x6f, 0xda, 0x47);
    private static readonly Guid GuidSystemAwayMode = new(0x98a7f580, 0x01f7, 0x48aa, 0x9c, 0x0f, 0x44, 0x35, 0x2c, 0x29, 0xe5, 0xc0);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct POWERBROADCAST_SETTING
    {
        public Guid PowerSetting;
        public uint DataLength;
        public byte Data;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MINMAXINFO
    {
        public Helpers.Win32Interop.POINT ptReserved;
        public Helpers.Win32Interop.POINT ptMaxSize;
        public Helpers.Win32Interop.POINT ptMaxPosition;
        public Helpers.Win32Interop.POINT ptMinTrackSize;
        public Helpers.Win32Interop.POINT ptMaxTrackSize;
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "RegisterPowerSettingNotification", CharSet = CharSet.Unicode)]
    private static extern IntPtr RegisterPowerSettingNotification(IntPtr hRecipient, ref Guid powerSettingGuid, int flags);

    [DllImport("user32.dll", SetLastError = true, EntryPoint = "UnregisterPowerSettingNotification", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterPowerSettingNotification(IntPtr handle);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetDpiForWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [Flags]
    private enum TrackingPauseReason
    {
        None = 0,
        DisplayOff = 1,
        AwayMode = 2,
        Suspended = 4,
        Resetting = 8,
        Exiting = 16,
        SessionEnding = 32
    }

    private readonly MainViewModel _viewModel = new();
    private readonly WindowTrackingService _trackingService;
    private readonly DatabaseService _databaseService;
    private readonly UsageSliceWriter _sliceWriter;
    private readonly DatePickerPopup _datePickerPopup;
    private readonly DispatcherTimer _updateTimer;
    private readonly IntPtr _hWnd;
    private readonly Action? _onExitCommitted;

    private TrayIconHelper? _trayIconHelper;
    private WndProcDelegate? _newWndProcDelegate;
    private IntPtr _oldWndProc;
    private IntPtr _hConsoleDisplayState;
    private IntPtr _hSystemAwayMode;

    private bool _disposed;
    private bool _exitCommitted;
    private bool _startupInitialized;
    private bool _trackingRequested;
    private TrackingPauseReason _trackingPauseReasons;
    private bool _isChartDirty;
    private bool _isReloading;
    private bool _resetInProgress;
    private int _tickCount;
    private int _autoSaveCycleCount;

    static MainWindow()
    {
        LiveCharts.Configure(config => config.AddSkiaSharp().AddDefaultMappers());
    }

    public MainWindow(Action? onExitCommitted = null)
    {
        _onExitCommitted = onExitCommitted;
        InitializeComponent();

        if (Content is FrameworkElement root)
        {
            root.DataContext = _viewModel;
            root.Loaded += MainWindow_Loaded;
            root.ActualThemeChanged += Window_ActualThemeChanged;
        }

        _hWnd = WindowNative.GetWindowHandle(this);

        _databaseService = new DatabaseService();
        _sliceWriter = new UsageSliceWriter(_databaseService, ReportPersistenceHealth);
        if (!_databaseService.IsDatabaseInitialized())
        {
            _viewModel.PersistenceHealth = _databaseService.HasDamagedHistory
                ? PersistenceHealthStatus.DamagedHistory
                : PersistenceHealthStatus.FatalIssue;
        }

        _trackingService = new WindowTrackingService();
        _trackingService.UsageRecordUpdated += TrackingService_UsageRecordUpdated;
        _trackingService.UsageSliceFinalized += TrackingService_UsageSliceFinalized;

        _datePickerPopup = new DatePickerPopup(this);
        _datePickerPopup.SingleDateSelected += DatePickerPopup_SingleDateSelected;
        _datePickerPopup.DateRangeSelected += DatePickerPopup_DateRangeSelected;

        AppWindow.Closing += AppWindow_Closing;

        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _updateTimer.Tick += UpdateTimer_Tick;
    }

    private void DatePickerButton_Click(object sender, RoutedEventArgs e) =>
        _datePickerPopup.ShowDatePicker(DatePickerButton, _viewModel.SelectedDate, _viewModel.SelectedEndDate, _viewModel.IsDateRangeSelected);

    private void TrackingStatusButton_Click(object sender, RoutedEventArgs e) =>
        SetTrackingRequested(!_trackingRequested);

    private void SubclassWindow()
    {
        if (_hWnd == IntPtr.Zero) return;

        _newWndProcDelegate = NewWindowProc;
        _oldWndProc = SetWindowLongPtr(_hWnd, GWLP_WNDPROC, Marshal.GetFunctionPointerForDelegate(_newWndProcDelegate));
        if (_oldWndProc == IntPtr.Zero)
            _newWndProcDelegate = null;
    }

    private void RestoreWindowProc()
    {
        if (_hWnd == IntPtr.Zero || _oldWndProc == IntPtr.Zero) return;
        SetWindowLongPtr(_hWnd, GWLP_WNDPROC, _oldWndProc);
        _oldWndProc = IntPtr.Zero;
        _newWndProcDelegate = null;
    }

    private IntPtr NewWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        const double MinWidthDip = 600;
        const double MinHeightDip = 450;

        try
        {
            if (msg == WM_ENDSESSION && wParam != IntPtr.Zero && !_disposed &&
                (_trackingPauseReasons & TrackingPauseReason.SessionEnding) == 0)
            {
                _trackingPauseReasons |= TrackingPauseReason.SessionEnding;
                _trackingService.StopTracking();
                _updateTimer.Stop();
                _sliceWriter.WaitForDrainAsync().GetAwaiter().GetResult();
            }

            _trayIconHelper?.HandleWindowMessage(msg, wParam, lParam);

            if (msg == WM_POWERBROADCAST)
            {
                switch (wParam.ToInt32())
                {
                    case PBT_POWERSETTINGCHANGE:
                        var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                        if (setting.Data is 0 or 1)
                        {
                            if (setting.PowerSetting == GuidConsoleDisplayState)
                                SetTrackingPauseReason(TrackingPauseReason.DisplayOff, setting.Data == 0);
                            else if (setting.PowerSetting == GuidSystemAwayMode)
                                SetTrackingPauseReason(TrackingPauseReason.AwayMode, setting.Data == 1);
                        }
                        break;
                    case PBT_APMSUSPEND:
                        SetTrackingPauseReason(TrackingPauseReason.Suspended, true);
                        break;
                    case PBT_APMRESUMEAUTOMATIC:
                        SetTrackingPauseReason(TrackingPauseReason.Suspended, false);
                        break;
                }
            }

            if (msg == WM_GETMINMAXINFO)
            {
                var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
                uint dpi = GetDpiForWindow(hWnd);
                double scale = dpi <= 0 ? 1.0 : dpi / 96.0;
                mmi.ptMinTrackSize.X = Math.Max(mmi.ptMinTrackSize.X, (int)Math.Round(MinWidthDip * scale));
                mmi.ptMinTrackSize.Y = Math.Max(mmi.ptMinTrackSize.Y, (int)Math.Round(MinHeightDip * scale));
                Marshal.StructureToPtr(mmi, lParam, true);
                return IntPtr.Zero;
            }
        }
        catch (Exception ex)
        {
            App.LogException($"Handling window message 0x{msg:X} failed", ex);
        }

        return CallWindowProc(_oldWndProc, hWnd, msg, wParam, lParam);
    }

    private void SetUpWindow()
    {
        try
        {
            AppWindow.Title = "Screeny";
            AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
            AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "screeny icon.ico");
            if (File.Exists(iconPath))
                AppWindow.SetIcon(iconPath);

            if (AppWindow.Presenter is OverlappedPresenter presenter)
            {
                presenter.IsResizable = true;
                presenter.IsMaximizable = true;
                presenter.IsMinimizable = true;
            }

            var scale = Content?.XamlRoot?.RasterizationScale ?? 1.0;
            AppWindow.Resize(new SizeInt32 { Width = (int)(1000 * scale), Height = (int)(600 * scale) });
        }
        catch (Exception ex)
        {
            App.LogException("Window setup failed", ex);
        }
    }

    private void RegisterPowerNotifications()
    {
        if (_hWnd == IntPtr.Zero)
        {
            App.WriteToLog("Power notification registration failed: no window handle.");
            return;
        }

        _hConsoleDisplayState = RegisterPowerNotification(GuidConsoleDisplayState, "display state");
        _hSystemAwayMode = RegisterPowerNotification(GuidSystemAwayMode, "away mode");
    }

    private IntPtr RegisterPowerNotification(Guid setting, string name)
    {
        var handle = RegisterPowerSettingNotification(_hWnd, ref setting, DEVICE_NOTIFY_WINDOW_HANDLE);
        if (handle == IntPtr.Zero)
            App.WriteToLog($"Power notification registration failed for {name} (Win32 error {Marshal.GetLastWin32Error()}).");
        return handle;
    }

    private static void UnregisterPowerNotification(ref IntPtr handle, string name)
    {
        if (handle == IntPtr.Zero) return;
        if (!UnregisterPowerSettingNotification(handle))
            App.WriteToLog($"Power notification unregistration failed for {name} (Win32 error {Marshal.GetLastWin32Error()}).");
        handle = IntPtr.Zero;
    }

    internal void EnsureStartupInitialized()
    {
        if (_startupInitialized) return;
        ObjectDisposedException.ThrowIf(_disposed, this);
        _startupInitialized = true;

        if (_hWnd != IntPtr.Zero)
        {
            SubclassWindow();
            _trayIconHelper = new TrayIconHelper(_hWnd);
            _trayIconHelper.ShowClicked += TrayIcon_ShowClicked;
            _trayIconHelper.ExitClicked += TrayIcon_ExitClicked;
            _trayIconHelper.ResetClicked += OnResetDataRequested;
        }

        SetUpWindow();
        SetTitleBar(AppTitleBar);
        InitializeWindowTheme();

        _viewModel.SelectedDate = DateTime.Today;
        UpdatePeriodCaptions();
        RegisterPowerNotifications();

        _trayIconHelper?.AddIcon(App.StartedFromWindowsStartup ? "Screeny - Running in background" : "Screeny");

        SetTrackingRequested(true);
        TrackingStatusButton.RegisterPropertyChangedCallback(AutomationProperties.NameProperty, (_, _) =>
        {
            if (_dashboardVisible && AutomationPeer.ListenerExists(AutomationEvents.LiveRegionChanged))
                FrameworkElementAutomationPeer.CreatePeerForElement(TrackingStatusButton)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        });
        AppWindow.Changed += AppWindow_Changed;
        UpdateDashboardVisibility();
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureStartupInitialized();
        }
        catch (ObjectDisposedException ex)
        {
            App.LogException("Loading the main window after disposal failed", ex);
        }
        catch (Exception ex)
        {
            App.LogException("Loading the main window failed", ex);
            if (_disposed || Content?.XamlRoot is not { } xamlRoot) return;

            try
            {
                await ShowDialogAsync("Application Load Error",
                    $"The application encountered a critical error during startup and may not function correctly.\n\nDetails: {ex.Message}",
                    xamlRoot: xamlRoot);
            }
            catch (Exception dialogEx)
            {
                App.LogException("Showing the application load error dialog failed", dialogEx);
            }
        }
    }

    private void SetTrackingRequested(bool requested)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _trackingRequested = requested;
        ToolTipService.SetToolTip(TrackingStatusButton, requested ? "Pause tracking" : "Resume tracking");

        try
        {
            UpdateTrackingState();
        }
        catch (Exception ex) when (requested)
        {
            App.LogException("Starting tracking failed", ex);
            if (!_disposed && Content?.XamlRoot is { } xamlRoot)
                _ = ShowDialogAsync("Error", $"Failed to start tracking: {ex.Message}", xamlRoot: xamlRoot);
        }
    }

    private void SetTrackingPauseReason(TrackingPauseReason reason, bool paused)
    {
        if (_disposed) return;
        if (paused) _trackingPauseReasons |= reason;
        else _trackingPauseReasons &= ~reason;
        UpdateTrackingState();
    }

    private void UpdateTrackingState()
    {
        bool trackingBlocked = _trackingPauseReasons != TrackingPauseReason.None;
        AutomationProperties.SetHelpText(TrackingStatusButton, (_trackingRequested, trackingBlocked) switch
        {
            (true, false) => "Pause tracking",
            (false, false) => "Resume tracking",
            (true, true) => "Cancel pending tracking resume",
            (false, true) => "Resume tracking when available"
        });

        bool shouldTrack = _trackingRequested && !trackingBlocked;
        if (shouldTrack == _trackingService.IsTracking) return;

        try
        {
            if (shouldTrack) _trackingService.StartTracking();
            else _trackingService.StopTracking(displayOff: (_trackingPauseReasons & TrackingPauseReason.DisplayOff) != 0);
        }
        finally
        {
            UpdateDashboardTimer();
            _viewModel.IsTracking = _trackingService.IsTracking;
        }

        if ((_trackingPauseReasons & (TrackingPauseReason.Resetting | TrackingPauseReason.Exiting)) != 0) return;

        if (!_trackingService.IsTracking && CanRefreshHistory) CleanupSystemProcesses();
        DoChartRefresh();
    }

    private async void DatePickerPopup_SingleDateSelected(object? sender, DateTime selectedDate) =>
        await LoadSelectedUsageAsync(selectedDate.Date <= DateTime.Today ? selectedDate.Date : DateTime.Today, null);

    private async void DatePickerPopup_DateRangeSelected(object? sender, (DateTime Start, DateTime End) dateRange)
    {
        var today = DateTime.Today;
        var start = dateRange.Start.Date <= today ? dateRange.Start.Date : today;
        var end = dateRange.End.Date <= today ? dateRange.End.Date : today;
        if (start > end) start = end.AddDays(-1);
        await LoadSelectedUsageAsync(start, end);
    }

    private async Task LoadSelectedUsageAsync(DateTime start, DateTime? end)
    {
        if (_disposed) return;

        var revision = InvalidateUsageView();
        try
        {
            ShowHistory(HistoryState.Loading);
            _viewModel.SelectedDate = start;
            _viewModel.SelectedEndDate = end;
            RangeListMode.Visibility = end.HasValue ? Visibility.Visible : Visibility.Collapsed;
            _viewModel.ShowAppTotals = end.HasValue && RangeListMode.SelectedIndex == 0;
            _viewModel.RankedApps.Clear();
            AveragePanel.Visibility = end.HasValue ? Visibility.Visible : Visibility.Collapsed;

            UpdatePeriodCaptions();

            await Task.Delay(50);
            if (IsCurrentUsageView(revision) && IsDashboardVisible)
                await LoadCurrentSelectionAsync(restoring: false);
        }
        catch (Exception ex)
        {
            App.LogException("Changing the selected usage period failed", ex);
            if (IsCurrentUsageView(revision))
                ShowHistory(HistoryState.Failed);
        }
    }

    internal void ShowFromRelaunch()
    {
        if (_disposed || _exitCommitted) return;

        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();

        AppWindow.Show();
        Activate();
        SetForegroundWindow(_hWnd);
        UpdateDashboardVisibility();
    }

    internal bool TryShowFromRelaunch()
    {
        if (_disposed || _exitCommitted ||
            (_trackingPauseReasons & (TrackingPauseReason.Exiting | TrackingPauseReason.SessionEnding)) != 0)
            return false;

        ShowFromRelaunch();
        return true;
    }

    private void TrayIcon_ShowClicked(object? sender, EventArgs e)
    {
        DispatcherQueue?.TryEnqueue(() =>
        {
            try { ShowFromRelaunch(); }
            catch (Exception ex) { App.LogException("Showing the window from the tray failed", ex); }
        });
    }

    private void TrayIcon_ExitClicked(object? sender, EventArgs e)
    {
        DispatcherQueue.TryEnqueue(async () =>
        {
            if (_disposed || (_trackingPauseReasons & (TrackingPauseReason.Exiting | TrackingPauseReason.Resetting)) != 0)
                return;

            try
            {
                SetTrackingPauseReason(TrackingPauseReason.Exiting, true);
                bool saved = await _sliceWriter.WaitForDrainAsync();
                if (_disposed) return;
                if (!saved)
                {
                    AppWindow.Show();
                    Activate();
                    var choice = await ShowDialogAsync(
                        "Usage hasn’t been saved yet",
                        "Screeny is still waiting for the database. Exiting now can lose unsaved usage.",
                        "Keep Screeny open",
                        "Exit without saving");
                    if (choice != ContentDialogResult.Primary || _disposed) return;
                }

                _exitCommitted = true;
                _onExitCommitted?.Invoke();
                Dispose();
                Application.Current.Exit();
            }
            catch (Exception ex)
            {
                App.LogException("Exiting from the tray failed", ex);
            }
            finally
            {
                if (!_disposed)
                {
                    _exitCommitted = false;
                    SetTrackingPauseReason(TrackingPauseReason.Exiting, false);
                    if (!_viewModel.IsTracking) DoChartRefresh();
                }
            }
        });
    }

    private async void OnResetDataRequested(object? sender, EventArgs e)
    {
        if (_disposed || _resetInProgress || (_trackingPauseReasons & TrackingPauseReason.Exiting) != 0)
            return;

        _resetInProgress = true;
        try
        {
            ShowFromRelaunch();
            var xamlRoot = await WaitForResetXamlRootAsync();
            if (xamlRoot == null || _disposed || (_trackingPauseReasons & TrackingPauseReason.Exiting) != 0)
                return;

            var confirmed = await ShowDialogAsync(
                "Delete current usage history?",
                "You can't undo this. Screeny keeps its diagnostic logs.",
                "Cancel",
                "Delete",
                xamlRoot);
            if (confirmed != ContentDialogResult.Primary || _disposed || (_trackingPauseReasons & TrackingPauseReason.Exiting) != 0)
                return;

            string title;
            string message;
            try
            {
                bool ok = false;
                try
                {
                    SetTrackingPauseReason(TrackingPauseReason.Resetting, true);
                    ok = await Task.Run(_sliceWriter.Reset);
                    if (ok)
                    {
                        InvalidateUsageView();
                        _viewModel.Records.Clear();
                        UpdateChartViewMode([]);
                        ShowHistory(HistoryState.Ready);
                    }
                }
                finally
                {
                    SetTrackingPauseReason(TrackingPauseReason.Resetting, false);
                    if (!ok && !_disposed && !_viewModel.IsTracking &&
                        (_historicalReport.IsDirty || _terminalReportSlices.Count > 0))
                        DoChartRefresh();
                }

                title = ok ? "Current usage history deleted" : "Deletion failed";
                message = ok ? "Screeny kept its diagnostic logs." : "Could not clear the database.";
            }
            catch (Exception ex)
            {
                App.LogException("Resetting usage history failed", ex);
                title = "Error";
                message = $"Could not delete data: {ex.Message}";
            }

            if (!_disposed)
                await ShowDialogAsync(title, message, xamlRoot: xamlRoot);
        }
        catch (Exception ex)
        {
            App.LogException("Showing the Reset dialog failed", ex);
        }
        finally
        {
            _resetInProgress = false;
        }
    }

    private async Task<XamlRoot?> WaitForResetXamlRootAsync()
    {
        if (_disposed || Content is not FrameworkElement root) return null;
        if (root.XamlRoot is { } xamlRoot) return xamlRoot;

        var ready = new TaskCompletionSource<XamlRoot?>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs e) => ready.TrySetResult(root.XamlRoot);
        void OnClosed(object sender, WindowEventArgs e) => ready.TrySetResult(null);
        root.Loaded += OnLoaded;
        Closed += OnClosed;
        try { return await ready.Task; }
        finally
        {
            root.Loaded -= OnLoaded;
            Closed -= OnClosed;
        }
    }

    private async Task<ContentDialogResult> ShowDialogAsync(
        string title, string content, string closeText = "OK", string? primaryText = null, XamlRoot? xamlRoot = null)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = content,
            CloseButtonText = closeText,
            XamlRoot = xamlRoot ?? Content.XamlRoot
        };
        if (primaryText != null)
        {
            dialog.PrimaryButtonText = primaryText;
            dialog.DefaultButton = ContentDialogButton.Close;
        }
        return await dialog.ShowAsync();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _exitCommitted = true;
        _onExitCommitted?.Invoke();

        _trayIconHelper?.Dispose();
        UnregisterPowerNotification(ref _hConsoleDisplayState, "display state");
        UnregisterPowerNotification(ref _hSystemAwayMode, "away mode");
        RestoreWindowProc();

        DisposeWindowTheme();
        AppWindow.Closing -= AppWindow_Closing;
        AppWindow.Changed -= AppWindow_Changed;

        _trackingService.StopTracking();
        _updateTimer.Stop();
        if ((_trackingPauseReasons & (TrackingPauseReason.Exiting | TrackingPauseReason.SessionEnding)) == 0)
            _sliceWriter.WaitForDrainAsync().GetAwaiter().GetResult();

        var (unsaved, lost) = _sliceWriter.Stop();
        if (unsaved > 0)
            App.WriteToLog($"Screeny closed with {unsaved} unsaved finalized usage slices.");
        if (lost && _viewModel.PersistenceHealth != PersistenceHealthStatus.HistoryIncomplete)
            App.WriteToLog("One or more finalized usage slices could not be saved.");

        _viewModel.Records.Clear();
        _trackingService.Dispose();
        _databaseService.Dispose();

        _updateTimer.Tick -= UpdateTimer_Tick;
        _trackingService.UsageRecordUpdated -= TrackingService_UsageRecordUpdated;
        _trackingService.UsageSliceFinalized -= TrackingService_UsageSliceFinalized;
        _datePickerPopup.SingleDateSelected -= DatePickerPopup_SingleDateSelected;
        _datePickerPopup.DateRangeSelected -= DatePickerPopup_DateRangeSelected;
        if (Content is FrameworkElement root)
        {
            root.Loaded -= MainWindow_Loaded;
            root.ActualThemeChanged -= Window_ActualThemeChanged;
        }
        if (_trayIconHelper != null)
        {
            _trayIconHelper.ShowClicked -= TrayIcon_ShowClicked;
            _trayIconHelper.ExitClicked -= TrayIcon_ExitClicked;
            _trayIconHelper.ResetClicked -= OnResetDataRequested;
        }

        _disposed = true;
    }
}
