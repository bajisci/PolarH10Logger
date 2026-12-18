using PolarH10.Protocol;
using Xunit;

namespace PolarH10.Protocol.Tests;

public sealed class HrvCalculatorTests
{
    [Fact]
    public void ComputeRmssdMs_AlternatingIntervals_ReturnsExactRmssd()
    {
        var calc = new HrvCalculator(TimeSpan.FromSeconds(60));
        var t = new DateTime(2026, 12, 17, 23, 20, 0, DateTimeKind.Utc);

        double[] beats = [1000, 1040, 1000, 1040, 1000, 1040, 1000];
        foreach (var rr in beats)
        {
            calc.AddBeat(t, rr);
            t = t.AddMilliseconds(rr);
        }

        var rmssd = calc.ComputeRmssdMs(t);
        Assert.NotNull(rmssd);
        Assert.Equal(40.0, rmssd.Value, precision: 6);
    }

    [Fact]
    public void ComputeRmssdMs_RequiresMinimumPairs_AndFiltersOutliersAndGaps()
    {
        var calc = new HrvCalculator(TimeSpan.FromSeconds(60));
        var t = new DateTime(2026, 12, 17, 23, 20, 0, DateTimeKind.Utc);

        // Too few beats
        calc.AddBeat(t, 900);
        calc.AddBeat(t.AddSeconds(1), 920);
        Assert.Null(calc.ComputeRmssdMs(t.AddSeconds(2)));

        // Add constant 1000ms beats with an impossible outlier (50ms) and a 10s dropout gap
        var t2 = t.AddSeconds(15);
        calc.AddBeat(t2, 50); // ignored outlier
        for (var i = 0; i < 6; i++)
            calc.AddBeat(t2.AddSeconds(i), 1000);

        // 1 valid pair (+20ms) from before the 14s gap + 5 zero-diff pairs after the gap;
        // both the 50ms outlier and the 14s gap pair (920 -> 1000) must be excluded.
        var rmssd = calc.ComputeRmssdMs(t2.AddSeconds(6));
        Assert.NotNull(rmssd);
        Assert.Equal(Math.Sqrt(400.0 / 6.0), rmssd.Value, precision: 6);

        // After 65s with no new beats, window prunes old beats -> null
        Assert.Null(calc.ComputeRmssdMs(t2.AddSeconds(75)));
    }
}
