using System.Diagnostics;
using System.IO.Pipes;

namespace ScreenTimeTracker.Helpers;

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
        if (lease is not null)
            return new(lease, ActivatedOwner: false, OwnerLookupFailed: false);

        if (startupRequested)
            return new(null, ActivatedOwner: false, OwnerLookupFailed: false);

        var maxIo = serverIoTimeout ?? DefaultServerIoTimeout;
        Stopwatch? timer = elapsed is null ? Stopwatch.StartNew() : null;
        elapsed ??= () => timer!.Elapsed;
        sleep ??= Thread.Sleep;

        while (true)
        {
            var remaining = timeout - elapsed();
            if (remaining <= TimeSpan.Zero)
                throw new TimeoutException();

            var slice = remaining < connectSlice ? remaining : connectSlice;
            var ioTimeout = remaining < maxIo ? remaining : maxIo;
            var attempt = tryActivateOwner(slice, ioTimeout);
            switch (attempt)
            {
                case ActivationAttemptResult.Accepted:
                    return new(null, ActivatedOwner: true, OwnerLookupFailed: false);

                case ActivationAttemptResult.OwnerLookupFailed:
                    return new(null, ActivatedOwner: false, OwnerLookupFailed: true);

                case ActivationAttemptResult.Rejected:
                case ActivationAttemptResult.RetryLater:
                    lease = tryAcquireLease();
                    if (lease is not null)
                        return new(lease, ActivatedOwner: false, OwnerLookupFailed: false);

                    remaining = timeout - elapsed();
                    if (remaining <= TimeSpan.Zero)
                        throw new TimeoutException();

                    if (attempt == ActivationAttemptResult.Rejected)
                    {
                        var wait = remaining < retryDelay ? remaining : retryDelay;
                        if (wait > TimeSpan.Zero)
                            sleep(wait);

                        lease = tryAcquireLease();
                        if (lease is not null)
                            return new(lease, ActivatedOwner: false, OwnerLookupFailed: false);
                    }
                    break;
            }
        }
    }

    internal static ActivationAttemptResult ExchangeClient(PipeStream client, TimeSpan ioTimeout)
    {
        var deadline = ioTimeout > TimeSpan.Zero ? ioTimeout : TimeSpan.FromMilliseconds(1);
        using var cts = new CancellationTokenSource(deadline);
        return ExchangeClientAsync(client, cts.Token).GetAwaiter().GetResult();
    }

    internal static async Task<ActivationAttemptResult> ExchangeClientAsync(
        PipeStream client,
        CancellationToken cancellationToken)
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
        catch (IOException)
        {
            return ActivationAttemptResult.Rejected;
        }
        catch (ObjectDisposedException)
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

            var ack = new byte[] { accepted ? ActivationAccepted : ActivationRejected };
            await server.WriteAsync(ack, deadline.Token);
            _ = await server.ReadAsync(command, deadline.Token);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
