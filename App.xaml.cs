using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml;
using ScreenTimeTracker.Models;
using SQLitePCL;

namespace ScreenTimeTracker;

public partial class App : Application
{
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int MessageBox(IntPtr hWnd, string text, string caption, uint type);

    private const uint MB_ICONERROR = 0x00000010;
    private const uint MB_OK = 0x00000000;
    private const uint MB_SETFOREGROUND = 0x00010000;
    private const int MaxLogBytes = 1024 * 1024;
    private const string LogFileName = "app_log.txt";

    private Window? m_window;
    private bool _showOnRelaunch;
    private readonly Action? _onExitCommitted;

    public static bool StartedFromWindowsStartup { get; private set; }

    internal App(bool startupRequested, Action? onExitCommitted = null)
    {
        _onExitCommitted = onExitCommitted;
        StartedFromWindowsStartup = startupRequested;
        WriteToLog($"Application starting (startup={startupRequested})");

        try
        {
            try
            {
                Batteries_V2.Init();
            }
            catch (Exception ex)
            {
                LogException("SQLite initialization error", ex);
            }

            UnhandledException += App_UnhandledException;
            InitializeComponent();
        }
        catch (Exception ex)
        {
            ShowErrorAndExit("App initialization failed", "The application failed to initialize properly.", ex);
        }
    }

    internal bool TryAcceptRelaunch()
    {
        if (m_window is MainWindow window)
            return window.TryShowFromRelaunch();

        _showOnRelaunch = true;
        return true;
    }

    private static bool IsFirstRun()
    {
        try
        {
            string markerPath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Screeny",
                ".firstrun");

            if (File.Exists(markerPath))
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(markerPath)!);
            File.WriteAllText(markerPath, DateTime.Now.ToString());
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogException("Error checking first run", ex);
            return false;
        }
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            var mainWindow = new MainWindow(_onExitCommitted);
            m_window = mainWindow;
            mainWindow.EnsureStartupInitialized();

            bool isFirstRun = IsFirstRun();
            if (_showOnRelaunch || StartupLaunchPolicy.ShouldShowWindow(StartedFromWindowsStartup, isFirstRun))
                m_window.Activate();
        }
        catch (Exception ex)
        {
            ShowErrorAndExit("Application launch failed", "The application failed to start properly.", ex);
        }
    }

    internal static bool LogException(string eventName, Exception ex)
    {
        string entry = $"{eventName}: {ex.GetType().Name} (0x{ex.HResult:X8})";
        if (ex.InnerException is Exception cause)
            entry += $"; caused by {cause.GetType().Name} (0x{cause.HResult:X8})";
        return WriteToLog(entry);
    }

    private static string LogStatus(bool logged) =>
        logged ? $"See {LogFileName} in local app data for details." : "No diagnostic entry was saved.";

    internal static void ShowLaunchError() =>
        MessageBox(IntPtr.Zero,
            "Screeny couldn't open. Try opening it again.\n\nIf it's already running, select the Screeny icon in the notification area.",
            "Screeny", MB_OK | MB_ICONERROR | MB_SETFOREGROUND);

    private static void ShowErrorAndExit(string eventName, string message, Exception ex)
    {
        bool logged = LogException(eventName, ex);
        MessageBox(IntPtr.Zero, $"{message}\n\nError code: 0x{ex.HResult:X8}\n\n{LogStatus(logged)}",
            "Critical Application Error", MB_OK | MB_ICONERROR);
        Environment.Exit(1);
    }

    private void App_UnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
    {
        bool logged = LogException("Unhandled UI exception", e.Exception);
        e.Handled = true;
        MessageBox(IntPtr.Zero, $"A critical error occurred.\n\n{LogStatus(logged)}",
            "Application Error", MB_OK | MB_ICONERROR);
    }

    internal static bool WriteToLog(string message)
    {
        try
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(localAppData)) return false;

            string logEntry = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}\n";
            Debug.WriteLine(logEntry);
            byte[] entry = Encoding.UTF8.GetBytes(logEntry);

            string logFolder = Path.Combine(localAppData, "ScreenTimeTracker");
            Directory.CreateDirectory(logFolder);
            using var log = new FileStream(Path.Combine(logFolder, LogFileName), FileMode.Append,
                FileAccess.Write, FileShare.Read);
            if (log.Length > MaxLogBytes - entry.Length) return false;

            log.Write(entry);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogException("Unobserved task exception", e.Exception);
        e.SetObserved();
    }
}
