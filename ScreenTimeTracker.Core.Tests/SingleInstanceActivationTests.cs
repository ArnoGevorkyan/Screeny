using System.IO.Pipes;
using ScreenTimeTracker.Helpers;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public class SingleInstanceActivationTests
{
    private sealed class FakeLease;

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AcquireOrActivate_LeaseFree_AcquiresLeaseWithoutPipeActivation(bool startupRequested)
    {
        var expectedLease = new FakeLease();
        int activateCalls = 0;

        var outcome = SingleInstanceActivation.AcquireOrActivate(
            startupRequested,
            () => expectedLease,
            (_, _) =>
            {
                activateCalls++;
                return ActivationAttemptResult.Accepted;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50));

        Assert.AreSame(expectedLease, outcome.Lease);
        Assert.IsFalse(outcome.ActivatedOwner);
        Assert.IsFalse(outcome.OwnerLookupFailed);
        Assert.AreEqual(0, activateCalls);
    }

    [TestMethod]
    public void AcquireOrActivate_StartupContender_ExitsQuietlyWithoutActivatingOrSleeping()
    {
        int activateCalls = 0;
        int sleepCalls = 0;

        var outcome = SingleInstanceActivation.AcquireOrActivate<FakeLease>(
            startupRequested: true,
            () => null,
            (_, _) =>
            {
                activateCalls++;
                return ActivationAttemptResult.Accepted;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50),
            sleep: _ => sleepCalls++);

        Assert.IsNull(outcome.Lease);
        Assert.IsFalse(outcome.ActivatedOwner);
        Assert.IsFalse(outcome.OwnerLookupFailed);
        Assert.AreEqual(0, activateCalls);
        Assert.AreEqual(0, sleepCalls);
    }

    [TestMethod]
    public void AcquireOrActivate_RunningOwnerAccepts_ReturnsActivatedWithoutLease()
    {
        var outcome = SingleInstanceActivation.AcquireOrActivate<FakeLease>(
            startupRequested: false,
            () => null,
            (_, _) => ActivationAttemptResult.Accepted,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50));

        Assert.IsNull(outcome.Lease);
        Assert.IsTrue(outcome.ActivatedOwner);
        Assert.IsFalse(outcome.OwnerLookupFailed);
    }

    [TestMethod]
    public void AcquireOrActivate_OwnerExitingRejectsThenReleasesLease_ClaimsOwnership()
    {
        var clock = TimeSpan.Zero;
        var leaseHeldByExitingOwner = true;
        var takeoverLease = new FakeLease();
        int rejections = 0;

        var outcome = SingleInstanceActivation.AcquireOrActivate(
            startupRequested: false,
            () => leaseHeldByExitingOwner ? null : takeoverLease,
            (_, _) =>
            {
                rejections++;
                if (rejections == 2)
                    leaseHeldByExitingOwner = false;
                return ActivationAttemptResult.Rejected;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50),
            elapsed: () => clock,
            sleep: d => clock += d);

        Assert.AreSame(takeoverLease, outcome.Lease);
        Assert.IsFalse(outcome.ActivatedOwner);
        Assert.IsFalse(outcome.OwnerLookupFailed);
        Assert.AreEqual(2, rejections);
    }

    [TestMethod]
    public void AcquireOrActivate_LeaseReleasedDuringRetryDelay_ClaimsWithoutAnotherActivation()
    {
        var clock = TimeSpan.Zero;
        var leaseReleased = false;
        var takeoverLease = new FakeLease();
        int attempts = 0;

        var outcome = SingleInstanceActivation.AcquireOrActivate(
            startupRequested: false,
            () => leaseReleased ? takeoverLease : null,
            (_, _) =>
            {
                attempts++;
                return ActivationAttemptResult.Rejected;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50),
            elapsed: () => clock,
            sleep: d =>
            {
                clock += d;
                leaseReleased = true;
            });

        Assert.AreSame(takeoverLease, outcome.Lease);
        Assert.IsFalse(outcome.ActivatedOwner);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    public void AcquireOrActivate_OwnerLookupFails_StopsImmediatelyWithoutTimeout()
    {
        int attempts = 0;

        var outcome = SingleInstanceActivation.AcquireOrActivate<FakeLease>(
            startupRequested: false,
            () => null,
            (_, _) =>
            {
                attempts++;
                return ActivationAttemptResult.OwnerLookupFailed;
            },
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(200),
            TimeSpan.FromMilliseconds(50));

        Assert.IsNull(outcome.Lease);
        Assert.IsFalse(outcome.ActivatedOwner);
        Assert.IsTrue(outcome.OwnerLookupFailed);
        Assert.AreEqual(1, attempts);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public void AcquireOrActivate_StuckLeaseBeyondBudget_ThrowsTimeoutExceptionWithExpectedHResult(
        bool rejected)
    {
        var attemptResult = rejected ? ActivationAttemptResult.Rejected : ActivationAttemptResult.RetryLater;
        var clock = TimeSpan.Zero;
        int attempts = 0;

        var ex = Assert.ThrowsExactly<TimeoutException>(() =>
            SingleInstanceActivation.AcquireOrActivate<FakeLease>(
                startupRequested: false,
                () => null,
                (connectSlice, _) =>
                {
                    attempts++;
                    if (!rejected)
                        clock += connectSlice;
                    return attemptResult;
                },
                TimeSpan.FromSeconds(5),
                TimeSpan.FromMilliseconds(200),
                TimeSpan.FromMilliseconds(50),
                elapsed: () => clock,
                sleep: d => clock += d));

        Assert.AreEqual(unchecked((int)0x80131505), ex.HResult);
        Assert.IsTrue(attempts > 1);
    }

    [TestMethod]
    public async Task PipeHandshake_RunningOwnerAccepts_ClientReceivesAccepted()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);
        using var exiting = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        bool ownerInvoked = false;

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(stopping.Token);
            await SingleInstanceActivation.HandleServerConnectionAsync(
                server,
                _ =>
                {
                    ownerInvoked = true;
                    return Task.FromResult(true);
                },
                exiting.Token,
                stopping.Token,
                TimeSpan.FromSeconds(2));
        });

        ActivationAttemptResult result;
        using (var client = CreateClient(pipeName))
        {
            await client.ConnectAsync(2000);
            result = await SingleInstanceActivation.ExchangeClientAsync(client, CancellationToken.None);
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsTrue(ownerInvoked);
        Assert.AreEqual(ActivationAttemptResult.Accepted, result);
    }

    [TestMethod]
    public async Task PipeHandshake_ExitCommittedBeforeConnection_RejectsWithoutInvokingOwner()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);
        using var exiting = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        exiting.Cancel();
        bool ownerInvoked = false;

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(stopping.Token);
            await SingleInstanceActivation.HandleServerConnectionAsync(
                server,
                _ =>
                {
                    ownerInvoked = true;
                    return Task.FromResult(true);
                },
                exiting.Token,
                stopping.Token,
                TimeSpan.FromSeconds(2));
        });

        ActivationAttemptResult result;
        using (var client = CreateClient(pipeName))
        {
            await client.ConnectAsync(2000);
            result = await SingleInstanceActivation.ExchangeClientAsync(client, CancellationToken.None);
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(ownerInvoked);
        Assert.AreEqual(ActivationAttemptResult.Rejected, result);
    }

    [TestMethod]
    public async Task PipeHandshake_ExitCommittedDuringQueuedDispatch_UnblocksAndRejectsClient()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);
        using var exiting = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        var dispatchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalledUiThread = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(stopping.Token);
            await SingleInstanceActivation.HandleServerConnectionAsync(
                server,
                ct =>
                {
                    dispatchEntered.TrySetResult();
                    return stalledUiThread.Task.WaitAsync(ct);
                },
                exiting.Token,
                stopping.Token,
                TimeSpan.FromSeconds(2));
        });

        ActivationAttemptResult result;
        using (var client = CreateClient(pipeName))
        {
            await client.ConnectAsync(2000);
            var clientTask = SingleInstanceActivation.ExchangeClientAsync(client, CancellationToken.None);

            await dispatchEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            exiting.Cancel();

            result = await clientTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(ActivationAttemptResult.Rejected, result);
    }

    [TestMethod]
    public async Task PipeHandshake_ExitCancelledOnOwner_RejectsThenAcceptsNextConnection()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);
        using var exiting = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        bool ownerPausedForExit = true;

        var serverTask = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                await server.WaitForConnectionAsync(stopping.Token);
                try
                {
                    await SingleInstanceActivation.HandleServerConnectionAsync(
                        server,
                        _ => Task.FromResult(!ownerPausedForExit),
                        exiting.Token,
                        stopping.Token,
                        TimeSpan.FromSeconds(2));
                }
                finally
                {
                    server.Disconnect();
                }
            }
        });

        using (var firstClient = CreateClient(pipeName))
        {
            await firstClient.ConnectAsync(2000);
            Assert.AreEqual(ActivationAttemptResult.Rejected,
                await SingleInstanceActivation.ExchangeClientAsync(firstClient, CancellationToken.None));
        }

        ownerPausedForExit = false;

        using (var secondClient = CreateClient(pipeName))
        {
            await secondClient.ConnectAsync(2000);
            Assert.AreEqual(ActivationAttemptResult.Accepted,
                await SingleInstanceActivation.ExchangeClientAsync(secondClient, CancellationToken.None));
        }

        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [TestMethod]
    public async Task PipeHandshake_ServerDisconnectsWithoutAck_ClientReceivesRejected()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync();
            var buf = new byte[1];
            _ = await server.ReadAsync(buf);
            server.Disconnect();
        });

        using var client = CreateClient(pipeName);
        await client.ConnectAsync(2000);
        var result = await SingleInstanceActivation.ExchangeClientAsync(client, CancellationToken.None);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.AreEqual(ActivationAttemptResult.Rejected, result);
    }

    [TestMethod]
    public async Task PipeHandshake_UnknownCommandByte_DoesNotInvokeOwner()
    {
        string pipeName = CreatePipeName();
        using var server = CreateServer(pipeName);
        using var exiting = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        bool ownerInvoked = false;

        var serverTask = Task.Run(async () =>
        {
            await server.WaitForConnectionAsync(stopping.Token);
            try
            {
                await SingleInstanceActivation.HandleServerConnectionAsync(
                    server,
                    _ =>
                    {
                        ownerInvoked = true;
                        return Task.FromResult(true);
                    },
                    exiting.Token,
                    stopping.Token,
                    TimeSpan.FromSeconds(2));
            }
            finally
            {
                server.Disconnect();
            }
        });

        using var client = CreateClient(pipeName);
        await client.ConnectAsync(2000);
        await client.WriteAsync(new byte[] { 0x99 });
        var ack = new byte[1];
        using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        int read = await client.ReadAsync(ack, readTimeout.Token);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.IsFalse(ownerInvoked);
        Assert.AreEqual(0, read);
    }

    private static string CreatePipeName() => "Screeny.Test." + Guid.NewGuid().ToString("N");

    private static NamedPipeServerStream CreateServer(string pipeName) =>
        new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

    private static NamedPipeClientStream CreateClient(string pipeName) =>
        new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
}
