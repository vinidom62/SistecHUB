using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using SistecHub.Modulos.AcessoRemoto;
using Xunit;

namespace SistecHub.Tests;

[CollectionDefinition("InputBlockerSequential", DisableParallelization = true)]
public sealed class InputBlockerCollectionDefinition { }

[Collection("InputBlockerSequential")]
public sealed class SystemHelperPipeTests
{
    [Fact]
    public void CreateSecurePipeServer_GrantsAuthenticatedUsersAndWorldReadWrite()
    {
        var originalPipe = AcessoRemotoSystemHelper.ActivePipeName;
        AcessoRemotoSystemHelper.ActivePipeName = $"SistecHub.Test.Acl.{Guid.NewGuid():N}";
        try
        {
            using var server = AcessoRemotoSystemHelper.CreateSecurePipeServer();
            var security = server.GetAccessControl();
            var rules = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<PipeAccessRule>()
                .ToList();

            var authSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
            var worldSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);

            Assert.Contains(rules, r =>
                r.IdentityReference.Equals(authSid)
                && r.AccessControlType == AccessControlType.Allow
                && (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);

            Assert.Contains(rules, r =>
                r.IdentityReference.Equals(worldSid)
                && r.AccessControlType == AccessControlType.Allow
                && (r.PipeAccessRights & PipeAccessRights.ReadWrite) == PipeAccessRights.ReadWrite);
        }
        finally
        {
            AcessoRemotoSystemHelper.ActivePipeName = originalPipe;
        }
    }

    [Fact]
    public async Task TryBlockInputViaHelper_OverNamedPipe_BlocksUnblocksAndRecoversAfterServerRestart()
    {
        var originalPipe = AcessoRemotoSystemHelper.ActivePipeName;
        var testPipeName = $"SistecHub.Test.Helper.{Guid.NewGuid():N}";
        AcessoRemotoSystemHelper.ActivePipeName = testPipeName;
        AcessoRemotoSystemHelper.ResetBlockInputClientLocked();

        using var cts1 = new CancellationTokenSource();
        var serverTask1 = Task.Run(() => AcessoRemotoSystemHelper.ServerLoop(cts1.Token));

        try
        {
            await Task.Delay(150);

            bool reached = AcessoRemotoSystemHelper.TryBlockInputViaHelper(true, out bool ok, out string err);
            Assert.True(reached, "Expected TryBlockInputViaHelper to connect to test pipe server.");
            Assert.True(ok, $"Expected CmdBlockInputV2(true) to succeed, got error: {err}");

            bool reachedOff = AcessoRemotoSystemHelper.TryBlockInputViaHelper(false, out bool okOff, out string errOff);
            Assert.True(reachedOff);
            Assert.True(okOff, $"Expected CmdBlockInputV2(false) to succeed, got error: {errOff}");

            // Simulate helper restart and verify cached client pipe recovers cleanly
            cts1.Cancel();
            await Task.WhenAny(serverTask1, Task.Delay(1500));

            using var cts2 = new CancellationTokenSource();
            var serverTask2 = Task.Run(() => AcessoRemotoSystemHelper.ServerLoop(cts2.Token));
            try
            {
                await Task.Delay(150);

                bool reachedAfterRestart = AcessoRemotoSystemHelper.TryBlockInputViaHelper(true, out bool ok2, out string err2);
                Assert.True(reachedAfterRestart, "Expected client to recover after helper pipe restart.");
                Assert.True(ok2, $"Expected CmdBlockInputV2(true) after restart to succeed, got: {err2}");

                bool reachedOff2 = AcessoRemotoSystemHelper.TryBlockInputViaHelper(false, out bool okOff2, out _);
                Assert.True(reachedOff2);
                Assert.True(okOff2);
            }
            finally
            {
                cts2.Cancel();
                await Task.WhenAny(serverTask2, Task.Delay(1500));
            }
        }
        finally
        {
            cts1.Cancel();
            await Task.WhenAny(serverTask1, Task.Delay(1500));
            AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
            AcessoRemotoSystemHelper.ResetBlockInputClientLocked();
            AcessoRemotoSystemHelper.ActivePipeName = originalPipe;
        }
    }

    [Fact]
    public void BlockUserInput_WhenHelperUnreachable_UnblockSucceeds_AndBlockRespectsElevation()
    {
        var originalPipe = AcessoRemotoSystemHelper.ActivePipeName;
        AcessoRemotoSystemHelper.ActivePipeName = $"SistecHub.Test.Missing.{Guid.NewGuid():N}";
        AcessoRemotoSystemHelper.ResetBlockInputClientLocked();

        try
        {
            var (unblockOk, unblockErr) = AcessoRemotoInputHandler.BlockUserInput(false);
            Assert.True(unblockOk, $"Unblocking when helper is missing should still succeed cleanly, got: {unblockErr}");

            var (blockOk, blockErr) = AcessoRemotoInputHandler.BlockUserInput(true);
            if (AcessoRemotoInputHandler.IsCurrentProcessElevatedOrSystem())
            {
                Assert.True(blockOk, $"Elevated process fallback should succeed, got: {blockErr}");
            }
            else
            {
                Assert.False(blockOk);
                Assert.Contains("SistecHubService", blockErr, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
            AcessoRemotoSystemHelper.ResetBlockInputClientLocked();
            AcessoRemotoSystemHelper.ActivePipeName = originalPipe;
        }
    }

    [Fact]
    public async Task TryBlockInputViaHelper_FallsBackToLegacyCmdBlockInput_WhenServerClosesOnV2()
    {
        var originalPipe = AcessoRemotoSystemHelper.ActivePipeName;
        var testPipeName = $"SistecHub.Test.Legacy.{Guid.NewGuid():N}";
        AcessoRemotoSystemHelper.ActivePipeName = testPipeName;
        AcessoRemotoSystemHelper.ResetBlockInputClientLocked();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var legacyServerTask = Task.Run(async () =>
        {
            // Connection 1: reject CmdBlockInputV2 (0x07) like an older helper binary by closing the pipe
            using (var srv1 = new NamedPipeServerStream(testPipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                await srv1.WaitForConnectionAsync(cts.Token);
                var buf1 = new byte[2];
                int n1 = await srv1.ReadAsync(buf1, cts.Token);
                Assert.Equal(2, n1);
                Assert.Equal((byte)0x07, buf1[0]);
            }

            // Connection 2: accept legacy CmdBlockInput (0x03) and return 1 (success)
            using (var srv2 = new NamedPipeServerStream(testPipeName, PipeDirection.InOut, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                await srv2.WaitForConnectionAsync(cts.Token);
                var buf2 = new byte[2];
                int n2 = await srv2.ReadAsync(buf2, cts.Token);
                Assert.Equal(2, n2);
                Assert.Equal((byte)0x03, buf2[0]);
                Assert.Equal((byte)1, buf2[1]);
                await srv2.WriteAsync(new byte[] { 1 }, cts.Token);
                await srv2.FlushAsync(cts.Token);
            }
        }, cts.Token);

        try
        {
            await Task.Delay(50);
            bool reached = AcessoRemotoSystemHelper.TryBlockInputViaHelper(true, out bool ok, out string err);
            Assert.True(reached, "Expected legacy fallback to reach pipe server.");
            Assert.True(ok, $"Expected legacy fallback to succeed, got: {err}");
            await legacyServerTask;
        }
        finally
        {
            AcessoRemotoSystemHelper.ResetBlockInputClientLocked();
            AcessoRemotoSystemHelper.ActivePipeName = originalPipe;
        }
    }
}
