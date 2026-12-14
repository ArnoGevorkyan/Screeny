using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Tests;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class PropertyCheckTests
{
    [TestMethod]
    public void ForAll_FailingListProperty_ShrinksToMinimalCounterexampleDeterministically()
    {
        AssertFailedException RunOnce() => Assert.ThrowsExactly<AssertFailedException>(() =>
            PropertyCheck.ForAll(
                generate: rng => Enumerable.Range(0, rng.NextInt(5, 12)).Select(_ => rng.NextInt(0, 100)).ToArray(),
                shrink: arr => PropertyShrink.Array(arr, x => PropertyShrink.Int(x, 0), minLength: 0),
                format: arr => $"[{string.Join(",", arr)}]",
                property: arr => Assert.IsFalse(arr.Any(x => x >= 42), "Element >= 42 found."),
                trials: 50,
                seed: 0x123456789ABCDEF0UL));

        var first = RunOnce();
        var second = RunOnce();

        Assert.AreEqual(first.Message, second.Message, "Same seed must produce identical failure and minimal counterexample.");
        StringAssert.Contains(first.Message, "Minimal counterexample: [42]");
        StringAssert.Contains(first.Message, "seed=0x123456789ABCDEF0");
    }
}
