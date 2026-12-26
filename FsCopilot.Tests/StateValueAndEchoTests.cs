namespace FsCopilot.Tests;

using FsCopilot.Simulation;
using Xunit;

public class StateValueComparerTests
{
    [Fact]
    public void AreEqual_MatchesAcrossNumericAndBoolTypes()
    {
        Assert.True(StateValueComparer.AreEqual(1, 1.0f));
        Assert.True(StateValueComparer.AreEqual(1.0f, 1.0d));
        Assert.True(StateValueComparer.AreEqual(true, 1));
        Assert.True(StateValueComparer.AreEqual(false, 0.0f));
        Assert.True(StateValueComparer.AreEqual(1.00005, 1.0, epsilon: 1e-4));
        Assert.False(StateValueComparer.AreEqual(1.001, 1.0, epsilon: 1e-4));
        Assert.False(StateValueComparer.AreEqual(true, 0));
    }

    [Fact]
    public void ComputeDigest_IsOrderIndependentAndQuantizedByEpsilon()
    {
        var a = StateValueComparer.ComputeDigest([
            ("L:SW_B", 1.00002d, 1e-3),
            ("L:SW_A", 1, 1e-4),
            ("A:TITLE", "B777", 1e-4)
        ]);

        var b = StateValueComparer.ComputeDigest([
            ("A:TITLE", "B777", 1e-4),
            ("L:SW_A", true, 1e-4),
            ("L:SW_B", 1.0f, 1e-3)
        ]);

        var c = StateValueComparer.ComputeDigest([
            ("A:TITLE", "B777", 1e-4),
            ("L:SW_A", false, 1e-4),
            ("L:SW_B", 1.0f, 1e-3)
        ]);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void BinaryWriteAndRead_RoundTripsSupportedTypes()
    {
        object[] samples =
        [
            "hello",
            42,
            1234567890123L,
            3.14159d,
            2.5f,
            true,
            (short)-7,
            (ushort)65000,
            123u,
            999999UL,
            12.34m,
            (sbyte)-5,
            (byte)200
        ];

        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            foreach (var sample in samples)
                StateValueComparer.WriteValue(bw, sample);
        }

        ms.Position = 0;
        using var br = new BinaryReader(ms, System.Text.Encoding.UTF8);
        foreach (var sample in samples)
        {
            var decoded = StateValueComparer.ReadValue(br);
            Assert.Equal(sample, decoded);
        }
    }
}

public class EchoSuppressorTests
{
    [Fact]
    public void ExpectValue_SuppressesMatchingEchoOnly_DoesNotSwallowDifferentPilotInput()
    {
        var time = new FakeTimeProvider();
        var suppressor = new EchoSuppressor(time);

        suppressor.ExpectValue("L:SWITCH", 1, epsilon: 1e-4);

        // Pilot flips to 0 immediately -> must NOT be suppressed!
        Assert.False(suppressor.ShouldSuppress("L:SWITCH", 0));

        // Expected echo of 1 arrives -> suppressed once
        Assert.True(suppressor.ShouldSuppress("L:SWITCH", 1.0f));

        // Subsequent emission of 1 -> no longer suppressed
        Assert.False(suppressor.ShouldSuppress("L:SWITCH", 1.0f));
    }

    [Fact]
    public void ExpectValue_ExpiresAfterTtl()
    {
        var time = new FakeTimeProvider();
        var suppressor = new EchoSuppressor(time);

        suppressor.ExpectValue("L:SWITCH", 1, ttl: TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromSeconds(2.1));

        Assert.False(suppressor.ShouldSuppress("L:SWITCH", 1));
    }

    [Fact]
    public void ExpectAny_SuppressesStatelessEventOnce()
    {
        var time = new FakeTimeProvider();
        var suppressor = new EchoSuppressor(time);

        suppressor.ExpectAny("H:AS1000_PFD_SOFTKEYS_6");
        Assert.True(suppressor.ShouldSuppress("H:AS1000_PFD_SOFTKEYS_6", 1));
        Assert.False(suppressor.ShouldSuppress("H:AS1000_PFD_SOFTKEYS_6", 1));
    }
}
