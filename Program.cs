using System.Diagnostics;
using System.IO.Pipes;
#if !UNIT_TEST
using System.ComponentModel;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Services;
using Windows.ApplicationModel.Activation;
#endif

namespace ScreenTimeTracker;

internal enum ActivationAttemptResult
{
    Accepted,
    Rejected,
    RetryLater,
    OwnerLookupFailed
}

internal readonly record struct SingleInstanceOutcome<TLease>(
    TLease? Lease,
    bool ActivatedOwner,
    bool OwnerLookupFailed)
    where TLease : class;

internal static class SingleInstanceActivation
{
    internal const byte ShowWindowCommand = 1;
    internal const byte ActivationAccepted = 1;
    internal const byte ActivationRejected = 2;

    internal static readonly TimeSpan DefaultActivationTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan DefaultConnectSlice = TimeSpan.FromMilliseconds(200);
    internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(50);
    internal static readonly TimeSpan DefaultServerIoTimeout = TimeSpan.FromSeconds(2);

    internal static SingleInstanceOutcome<TLease> AcquireOrActivate<TLease>(
        bool startupRequested,
        Func<TLease?> tryAcquireLease,
        Func<TimeSpan, TimeSpan, ActivationAttemptResult> tryActivateOwner,
        TimeSpan timeout,
        TimeSpan connectSlice,
        TimeSpan retryDelay,
        TimeSpan? serverIoTimeout = null,
        Func<TimeSpan>? elapsed = null,
        Action<TimeSpan>? sleep = null)
        where TLease : class
    {
        var lease = tryAcquireLease();
        if (lease is not null || startupRequested)
            return new(lease, ActivatedOwner: false, OwnerLookupFailed: false);

        var maxIo = serverIoTimeout ?? DefaultServerIoTimeout;
        Stopwatch? timer = elapsed is null ? Stopwatch.StartNew() : null;
        elapsed ??= () => timer!.Elapsed;
        sleep ??= Thread.Sleep;

        while (true)
        {
            var remaining = RemainingOrThrow(timeout, elapsed);
            var attempt = tryActivateOwner(
                remaining < connectSlice ? remaining : connectSlice,
                remaining < maxIo ? remaining : maxIo);
            if (attempt is ActivationAttemptResult.Accepted or ActivationAttemptResult.OwnerLookupFailed)
            {
                return new(null,
                    ActivatedOwner: attempt == ActivationAttemptResult.Accepted,
                    OwnerLookupFailed: attempt == ActivationAttemptResult.OwnerLookupFailed);
            }

            lease = tryAcquireLease();
            remaining = lease is null ? RemainingOrThrow(timeout, elapsed) : TimeSpan.Zero;
            if (lease is null && attempt == ActivationAttemptResult.Rejected)
            {
                sleep(remaining < retryDelay ? remaining : retryDelay);
                lease = tryAcquireLease();
            }

            if (lease is not null)
                return new(lease, ActivatedOwner: false, OwnerLookupFailed: false);
        }
    }

    private static TimeSpan RemainingOrThrow(TimeSpan timeout, Func<TimeSpan> elapsed)
    {
        var remaining = timeout - elapsed();
        return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException();
    }

    internal static ActivationAttemptResult ExchangeClient(PipeStream client, TimeSpan ioTimeout)
    {
        using var cts = new CancellationTokenSource(ioTimeout > TimeSpan.Zero ? ioTimeout : TimeSpan.FromMilliseconds(1));
        return ExchangeClientAsync(client, cts.Token).GetAwaiter().GetResult();
    }

    internal static async Task<ActivationAttemptResult> ExchangeClientAsync(
        PipeStream client, CancellationToken cancellationToken)
    {
        var command = new byte[] { ShowWindowCommand };
        var response = new byte[1];
        try
        {
            await client.WriteAsync(command, cancellationToken);
            int read = await client.ReadAsync(response, cancellationToken);
            return read == 1 && response[0] == ActivationAccepted
                ? ActivationAttemptResult.Accepted
                : ActivationAttemptResult.Rejected;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ActivationAttemptResult.RetryLater;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return ActivationAttemptResult.Rejected;
        }
    }

    internal static async Task HandleServerConnectionAsync(
        PipeStream server,
        Func<CancellationToken, Task<bool>> tryAcceptOnOwnerThread,
        CancellationToken exiting,
        CancellationToken stopping,
        TimeSpan ioTimeout)
    {
        var command = new byte[1];
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        deadline.CancelAfter(ioTimeout);
        try
        {
            if (await server.ReadAsync(command, deadline.Token) != 1 || command[0] != ShowWindowCommand)
                return;

            bool accepted = false;
            if (!exiting.IsCancellationRequested)
            {
                using var acceptCts = CancellationTokenSource.CreateLinkedTokenSource(exiting, deadline.Token);
                try
                {
                    accepted = await tryAcceptOnOwnerThread(acceptCts.Token);
                }
                catch (OperationCanceledException) when (acceptCts.IsCancellationRequested)
                {
                    accepted = false;
                }
            }

            await server.WriteAsync(new byte[] { accepted ? ActivationAccepted : ActivationRejected }, deadline.Token);
            _ = await server.ReadAsync(command, deadline.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException ||
            (ex is OperationCanceledException && deadline.IsCancellationRequested)) { }
    }
}

#if !UNIT_TEST
internal static class Program
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int NoPackage = 15700;
    private static readonly string[] StartupFlags = ["--startup", "/startup", "-startup"];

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
            bool startupRequested = activation == ActivationKind.StartupTask ||
                args.Any(arg => StartupFlags.Contains(arg, StringComparer.OrdinalIgnoreCase));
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

        if (!Win32Interop.GetNamedPipeServerProcessId(client.SafePipeHandle, out uint ownerPid))
            return ActivationAttemptResult.OwnerLookupFailed;

        Win32Interop.AllowSetForegroundWindow(ownerPid);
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
        return Win32Interop.GetCurrentPackageFamilyName(ref length, family) switch
        {
            0 => family.ToString(),
            NoPackage => string.Empty,
            int error => throw new Win32Exception(error)
        };
    }
}
#endif
