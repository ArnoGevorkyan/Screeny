using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Win32.SafeHandles;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Services;
using Windows.ApplicationModel.Activation;

namespace ScreenTimeTracker;

internal static class Program
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int NoPackage = 15700;

    [STAThread]
    private static int Main(string[] args)
    {
        bool reportToUser = false;
        try
        {
            string family = GetPackageFamily();
            WinRT.ComWrappersSupport.InitializeComWrappers();
            var activation = family.Length == 0 ? null :
                Windows.ApplicationModel.AppInstance.GetActivatedEventArgs()?.Kind;
            bool startupRequested = activation == ActivationKind.StartupTask || args.Any(arg =>
                arg.Equals("--startup", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("/startup", StringComparison.OrdinalIgnoreCase) ||
                arg.Equals("-startup", StringComparison.OrdinalIgnoreCase));
            reportToUser = !startupRequested && Environment.UserInteractive &&
                (family.Length == 0 || activation == ActivationKind.Launch);

            string databasePath = Path.GetFullPath(DatabaseService.DefaultDatabasePath);
            Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
            using var process = Process.GetCurrentProcess();
            string identity = $"{process.SessionId}|{family}|{databasePath.ToUpperInvariant()}";
            string pipeName = "Screeny.Activate." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));

            var leaseOutcome = SingleInstanceActivation.AcquireOrActivate(
                startupRequested,
                () => OpenProfileLease(databasePath),
                (connectTimeout, ioTimeout) => TryActivateOwner(pipeName, connectTimeout, ioTimeout),
                SingleInstanceActivation.DefaultActivationTimeout,
                SingleInstanceActivation.DefaultConnectSlice,
                SingleInstanceActivation.DefaultRetryDelay);

            using var profileLease = leaseOutcome.Lease;
            if (profileLease is null)
            {
                return startupRequested || leaseOutcome.ActivatedOwner
                    ? 0
                    : ReportLaunchFailure("Screeny launch failed: activation owner lookup failed.", reportToUser);
            }

            using var user = WindowsIdentity.GetCurrent();
            var security = new PipeSecurity();
            security.SetOwner(user.Owner!);
            security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                PipeAccessRights.FullControl, AccessControlType.Deny));
            security.AddAccessRule(new PipeAccessRule(user.User!, PipeAccessRights.FullControl, AccessControlType.Allow));
            using var server = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, security);
            using var exiting = new CancellationTokenSource();
            using var stopping = new CancellationTokenSource();
            void MarkExiting()
            {
                try { exiting.Cancel(); }
                catch (ObjectDisposedException) { }
            }
            try
            {
                Application.Start(initialization =>
                {
                    var dispatcher = DispatcherQueue.GetForCurrentThread();
                    SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(dispatcher));
                    reportToUser = false;
                    var app = new App(startupRequested, MarkExiting);
                    _ = Task.Run(() => ListenAsync(server, dispatcher, app, exiting.Token, stopping.Token));
                });
            }
            finally
            {
                MarkExiting();
                stopping.Cancel();
            }
            return 0;
        }
        catch (Exception ex)
        {
            return ReportLaunchFailure($"Screeny launch failed: {ex.GetType().Name} (0x{ex.HResult:X8}).", reportToUser);
        }
    }

    private static FileStream? OpenProfileLease(string databasePath)
    {
        try
        {
            return File.Open(databasePath + ".owner", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when (ex.HResult == SharingViolation)
        {
            return null;
        }
    }

    private static ActivationAttemptResult TryActivateOwner(string pipeName, TimeSpan connectTimeout, TimeSpan ioTimeout)
    {
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, TokenImpersonationLevel.Anonymous);
        try
        {
            int connectMs = Math.Max(1, (int)Math.Ceiling(connectTimeout.TotalMilliseconds));
            client.Connect(connectMs);
        }
        catch (TimeoutException)
        {
            return ActivationAttemptResult.RetryLater;
        }
        catch (IOException)
        {
            return ActivationAttemptResult.Rejected;
        }

        if (!GetNamedPipeServerProcessId(client.SafePipeHandle, out uint ownerPid))
            return ActivationAttemptResult.OwnerLookupFailed;

        AllowSetForegroundWindow(ownerPid);
        return SingleInstanceActivation.ExchangeClient(client, ioTimeout);
    }

    private static int ReportLaunchFailure(string diagnostic, bool reportToUser)
    {
        App.WriteToLog(diagnostic);
        if (reportToUser) App.ShowLaunchError();
        return 1;
    }

    private static async Task ListenAsync(NamedPipeServerStream server, DispatcherQueue dispatcher,
        App app, CancellationToken exiting, CancellationToken stopping)
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                await server.WaitForConnectionAsync(stopping);
                try
                {
                    await SingleInstanceActivation.HandleServerConnectionAsync(
                        server,
                        ct => TryAcceptOnUiThreadAsync(dispatcher, app, ct),
                        exiting,
                        stopping,
                        SingleInstanceActivation.DefaultServerIoTimeout);
                }
                finally
                {
                    try { server.Disconnect(); }
                    catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException) { }
                }
            }
        }
        catch (Exception ex) when (stopping.IsCancellationRequested || ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            if (!stopping.IsCancellationRequested)
                App.WriteToLog($"Screeny activation listener stopped: 0x{ex.HResult:X8}.");
        }
    }

    private static Task<bool> TryAcceptOnUiThreadAsync(DispatcherQueue dispatcher, App app, CancellationToken cancellationToken)
    {
        var accepted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(() =>
        {
            try { accepted.TrySetResult(app.TryAcceptRelaunch()); }
            catch (Exception ex)
            {
                App.LogException("Activating the existing Screeny window failed", ex);
                accepted.TrySetResult(false);
            }
        }))
            return Task.FromResult(false);

        return accepted.Task.WaitAsync(cancellationToken);
    }

    private static string GetPackageFamily()
    {
        uint length = 65;
        var family = new StringBuilder((int)length);
        return GetCurrentPackageFamilyName(ref length, family) switch
        {
            0 => family.ToString(),
            NoPackage => string.Empty,
            int error => throw new Win32Exception(error)
        };
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFamilyName(ref uint length, StringBuilder family);

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);
}
