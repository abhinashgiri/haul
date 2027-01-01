namespace Haul.Core.Tests;

/// <summary>
/// The adaptive ramp's decisions on a simulated clock: no sockets, no timing noise. Each simulated connection needs
/// <c>firstByteDelay</c> seconds before data flows; the server's total speed is a function of how many flow.
/// The engine calls Evaluate every 0.25 s, like here.
/// </summary>
public sealed class NetTestsRamp
{
    sealed class Sim
    {
        public readonly ConnectionRamp Ramp = new() { MaxLevel = 8 };
        public double Time;
        public long Bytes;
        public readonly List<double> Started = [];
        public readonly List<int> Levels = [];
        public required Func<int, double> Speed;       // bytes/s for this many flowing connections
        public double FirstByteDelay;
        public Func<double, int, bool> Refuses = (_, _) => false; // (time, connections open already): refused with 429/503
        public readonly List<double> Refusals = [];
        public Func<double, bool> Stalled = _ => false; // no data at all during these times (a busy machine)

        public void Run(double seconds, int start = 1, Func<bool>? until = null)
        {
            SetLevel(start);
            for (double end = Time + seconds; Time < end && until?.Invoke() != true;)
            {
                const double tick = 0.25;
                int flowing = Started.Count(s => Time >= s + FirstByteDelay);
                if (!Stalled(Time)) Bytes += (long)(Speed(flowing) * tick);
                Time += tick;
                bool allFlowing = Started.TrueForAll(s => Time >= s + FirstByteDelay);
                if (Ramp.Evaluate(Time, Bytes, allFlowing) is { } target) SetLevel(target);
            }
        }

        void SetLevel(int target)
        {
            target = Math.Clamp(target, 1, Ramp.MaxLevel);
            while (Started.Count < target) Started.Add(Time);
            while (Started.Count > target) Started.RemoveAt(Started.Count - 1);
            Ramp.LevelSet(Time, target);
            Levels.Add(target);
            // The newest connections are the refused ones; the engine closes them one by one.
            while (Started.Count > 1 && Started[^1] == Time && Refuses(Time, Started.Count - 1))
            {
                Ramp.ServerPushedBack(Time, Started.Count);
                Refusals.Add(Time);
                Started.RemoveAt(Started.Count - 1);
            }
        }
    }

    const double PerConnection = 500_000;

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.6)]
    [InlineData(1.5)]
    [InlineData(5.0)] // slower than the 3 s wait: measured anyway, still finds the gain
    public void ClimbsToTheMaximumWhenEveryConnectionAdds(double firstByteDelay)
    {
        var sim = new Sim { Speed = n => n * PerConnection, FirstByteDelay = firstByteDelay };
        sim.Run(60);
        Assert.Equal([1, 2, 4, 8], sim.Levels);
        Assert.Equal(8, sim.Ramp.Learned);
    }

    [Fact]
    public void ReachesFourInAboutSevenSecondsWithSlowStartingConnections()
    {
        // The engine test's setup (500 KB/s per connection, 0.6 s to the first byte): 4 well within its file.
        var sim = new Sim { Speed = n => n * PerConnection, FirstByteDelay = 0.6 };
        sim.Run(30, until: () => sim.Ramp.Learned >= 4);
        Assert.True(sim.Ramp.Learned >= 4, $"learned {sim.Ramp.Learned}");
        Assert.InRange(sim.Time, 4, 7.5);
        Assert.InRange(sim.Bytes, 2_000_000, 7_000_000);
    }

    [Fact]
    public void StaysAtOneWhenTheServerGivesNoMore()
    {
        var sim = new Sim { Speed = _ => 2_000_000, FirstByteDelay = 0.3 };
        sim.Run(60);
        Assert.Equal(1, sim.Ramp.Learned);
        Assert.Equal(1, sim.Levels[^1]);
        // Tried 2, went back, held 10 s, tried again, held 20 s, …: never more than 2.
        Assert.All(sim.Levels, l => Assert.InRange(l, 1, 2));
        Assert.InRange(sim.Levels.Count(l => l == 2), 2, 4);
    }

    [Fact]
    public void SettlesWhereTheServerStopsGivingMore()
    {
        // A server that throttles per IP above 2 connections.
        var sim = new Sim { Speed = n => Math.Min(n, 2) * PerConnection, FirstByteDelay = 0.2 };
        sim.Run(40);
        Assert.True(sim.Ramp.Learned == 2, $"levels {string.Join(",", sim.Levels)}");
        // 1 → 2 → 4 (no gain) → back to 2, hold 10 s → retry 4 → back to 2, hold 20 s …
        Assert.Equal([1, 2, 4, 2, 4, 2], sim.Levels.Take(6));
        Assert.DoesNotContain(8, sim.Levels);
    }

    [Fact]
    public void JustUnderFifteenPercentIsNotWorthIt()
    {
        var sim = new Sim { Speed = n => n == 1 ? 1_000_000 : 1_140_000 };
        sim.Run(30);
        Assert.Equal(1, sim.Ramp.Learned);
        var more = new Sim { Speed = n => n == 1 ? 1_000_000 : 1_160_000 };
        more.Run(30);
        Assert.Equal(2, more.Ramp.Learned);
    }

    [Fact]
    public void OneStalledSecondDoesNotPinTheDownloadLow()
    {
        // The machine stalls for a second right while 4 connections are measured (what a busy 4-core CI runner can
        // do). Without a second look, the ramp went back to 2 and held there for 10 s.
        var sim = new Sim { Speed = n => n * PerConnection, FirstByteDelay = 0.6 };
        bool stalledOnce = false;
        double? stallFrom = null;
        sim.Stalled = t =>
        {
            if (!stalledOnce && sim.Started.Count == 4 && sim.Started.TrueForAll(s => t >= s + 0.6))
            {
                stallFrom ??= t;
                if (t < stallFrom + 0.75) return true;
                stalledOnce = true;
            }
            return false;
        };
        sim.Run(15);
        Assert.True(stallFrom is not null, "the stall never happened");
        Assert.Equal([1, 2, 4, 8], sim.Levels);
    }

    [Fact]
    public void SpeedLimitStopsTheRamp()
    {
        var sim = new Sim { Speed = n => n * PerConnection };
        sim.Ramp.LevelSet(0, 1);
        for (int i = 1; i <= 80; i++)
        {
            sim.Ramp.Limited();
            sim.Bytes += 125_000;
            Assert.Null(sim.Ramp.Evaluate(i * 0.25, sim.Bytes, allFlowing: true));
        }
        Assert.Equal(1, sim.Ramp.Learned);
    }

    [Fact]
    public void ABadMomentDoesNotPinTheDownloadLow()
    {
        // The server refuses everything new for the first 5 s. Without another try, it stayed at 1 for good.
        var sim = new Sim { Speed = n => n * PerConnection, Refuses = (time, _) => time < 5 };
        sim.Run(40);
        Assert.Single(sim.Refusals);
        Assert.Equal(8, sim.Ramp.Learned);
        Assert.Contains(8, sim.Levels);
    }

    [Fact]
    public void ARealLimitIsTriedTwiceMoreAndThenLeftAlone()
    {
        var sim = new Sim { Speed = n => n * PerConnection, Refuses = (_, open) => open >= 4 };
        sim.Run(1200);
        // 4 → 8: four refused; then two tries with a single connection, 10 and 20 s later.
        Assert.Equal(6, sim.Refusals.Count);
        Assert.True(sim.Refusals[^1] < 60, $"refused at {string.Join(",", sim.Refusals)}");
        Assert.Equal(4, sim.Ramp.MaxLevel);
        Assert.Equal(4, sim.Ramp.Learned);
    }

    [Fact]
    public void RefusalsThatComeBackDoNotGoOnForever()
    {
        // One more is always taken, more than that never: each try works, the next step is refused.
        var sim = new Sim { Speed = n => n * PerConnection };
        sim.Refuses = (_, open) => open >= 2 && !(sim.Refusals.Count > 0 && open == 2 && sim.Started.Count == 3);
        sim.Run(1200);
        Assert.InRange(sim.Refusals.Count, 1, 12);
        Assert.True(sim.Refusals[^1] < 200, $"refused at {string.Join(",", sim.Refusals)}");
    }

    [Fact]
    public void ABadMomentFollowedByARealLimitSettlesAtTheLimit()
    {
        var sim = new Sim { Speed = n => n * PerConnection, Refuses = (time, open) => time < 5 || open >= 6 };
        sim.Run(300);
        Assert.Equal(6, sim.Ramp.Learned);
        Assert.Equal(4, sim.Refusals.Count);   // 1, then 8 → 6 (soon after a try that worked, so it counts as one), then one try
    }

    [Fact]
    public void RetryAfterLengthensTheHold()
    {
        var ramp = new ConnectionRamp { MaxLevel = 8 };
        ramp.LevelSet(0, 2);
        ramp.ServerPushedBack(0, workers: 2, retryAfter: 60);
        double t = 0.25;
        for (; t < 60; t += 0.25) Assert.Null(ramp.Evaluate(t, (long)(t * 1_000_000), true));
        for (; t < 62 && ramp.MaxLevel == 1; t += 0.25) ramp.Evaluate(t, (long)(t * 1_000_000), true);
        Assert.Equal(2, ramp.MaxLevel);
    }

    [Fact]
    public void ServerPushBackLowersTheCeiling()
    {
        var ramp = new ConnectionRamp { MaxLevel = 8 };
        ramp.LevelSet(0, 4);
        ramp.ServerPushedBack(0, workers: 4);
        Assert.Equal(3, ramp.MaxLevel);
        Assert.Equal(3, ramp.Level);
        Assert.Equal(1, ramp.Learned);
        // Held for 10 s: no decisions.
        for (double t = 0.25; t < 10; t += 0.25) Assert.Null(ramp.Evaluate(t, (long)(t * 1_000_000), true));
    }
}
