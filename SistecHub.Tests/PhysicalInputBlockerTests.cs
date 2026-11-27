using SistecHub.Modulos.AcessoRemoto;
using Xunit;

namespace SistecHub.Tests;

[Collection("InputBlockerSequential")]
public sealed class PhysicalInputBlockerTests
{
    [Fact]
    public void SetBlocked_EnableAndDisable_SucceedsAndIsIdempotent()
    {
        try
        {
            var (ok1, err1) = AcessoRemotoPhysicalInputBlocker.SetBlocked(true);
            Assert.True(ok1, $"Expected first SetBlocked(true) to succeed, got: {err1}");
            Assert.Equal("", err1);
            Assert.True(AcessoRemotoPhysicalInputBlocker.IsBlockingActive);

            var (ok2, err2) = AcessoRemotoPhysicalInputBlocker.SetBlocked(true);
            Assert.True(ok2, $"Expected idempotent SetBlocked(true) to succeed, got: {err2}");
            Assert.True(AcessoRemotoPhysicalInputBlocker.IsBlockingActive);

            var (ok3, err3) = AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
            Assert.True(ok3, $"Expected SetBlocked(false) to succeed, got: {err3}");
            Assert.False(AcessoRemotoPhysicalInputBlocker.IsBlockingActive);

            var (ok4, err4) = AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
            Assert.True(ok4, $"Expected idempotent SetBlocked(false) to succeed, got: {err4}");
            Assert.False(AcessoRemotoPhysicalInputBlocker.IsBlockingActive);
        }
        finally
        {
            AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
        }
    }

    [Fact]
    public void SetBlocked_RapidToggleCycles_NeverHangsOrFails()
    {
        try
        {
            for (int i = 0; i < 5; i++)
            {
                var (okOn, errOn) = AcessoRemotoPhysicalInputBlocker.SetBlocked(true);
                Assert.True(okOn, $"Cycle {i} enable failed: {errOn}");

                var (okOff, errOff) = AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
                Assert.True(okOff, $"Cycle {i} disable failed: {errOff}");
            }
        }
        finally
        {
            AcessoRemotoPhysicalInputBlocker.SetBlocked(false);
        }
    }
}
