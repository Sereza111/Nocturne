using Nocturne.Core;

var options = new IdleOptions { ScreenIdleMinutes = 1, SleepQuietMinutes = 2, CoolingEnabled = true, CoolingQuietMinutes = 1 };
var policy = new IdlePolicy();
ActivitySample Sample(int second) => new(TimeSpan.FromSeconds(second), TimeSpan.FromHours(1), 0, 0, 0, true, "");

void Check(bool ok, string name)
{
    if (!ok) throw new InvalidOperationException(name);
    Console.WriteLine($"PASS  {name}");
}

IdleDecision decision = policy.Evaluate(Sample(0), options);
Check(decision.ShowClock && !decision.ShouldSleep && !decision.ShouldCool, "First observation cannot trigger sleep or cooling");
for (int s = 5; s <= 300; s += 5)
{
    decision = policy.Evaluate(Sample(s) with { NetworkKiBPerSecond = 2 }, options);
    if (decision.ShouldSleep || decision.ShouldCool || !decision.ShowClock) throw new Exception("Download guard");
}
Check(decision.QuietFor == TimeSpan.Zero, "Slow ongoing transfer holds sleep and cooling while the desktop clock is available");
for (int s = 305; s <= 365; s += 5)
    decision = policy.Evaluate(Sample(s), options);
Check(decision.ShouldCool && !decision.ShouldSleep, "Cooling begins after a full quiet minute");
for (int s = 370; s <= 425; s += 5)
    decision = policy.Evaluate(Sample(s), options);
Check(decision.ShouldSleep, "Two uninterrupted quiet minutes after download allow sleep");
decision = policy.Evaluate(Sample(430) with { InputIdle = TimeSpan.FromSeconds(1) }, options);
Check(!decision.ShouldSleep && !decision.ShowClock && !decision.ShouldCool && decision.QuietFor.TotalSeconds == 1, "Intervening input exits idle modes");
foreach (var load in new[] { Sample(435) with { DiskMiBPerSecond = 10 }, Sample(440) with { CpuPercent = 50 } })
{
    decision = policy.Evaluate(load, options);
    Check(!decision.ShouldSleep && !decision.ShouldCool, decision.Reason);
}
for (int s = 445; s <= 510; s += 5)
    decision = policy.Evaluate(Sample(s), options);
decision = policy.Evaluate(Sample(650), options);
Check(!decision.ShouldCool && decision.QuietFor == TimeSpan.Zero, "Missed polls discard quiet history");
for (int s = 655; s <= 775; s += 5)
    decision = policy.Evaluate(Sample(s), options);
decision = policy.Evaluate(Sample(780) with { Valid = false, Detail = "PDH unavailable" }, options);
Check(!decision.ShouldSleep && decision.Reason == "PDH unavailable", "Unavailable sensor blocks sleep");
decision = policy.Evaluate(Sample(785), options);
Check(decision.QuietFor == TimeSpan.Zero, "Sensor recovery starts a fresh window");
decision = policy.Evaluate(Sample(790) with { CpuPercent = double.NaN }, options);
Check(!decision.ShouldCool && !decision.ShouldSleep, "Nonfinite measurement blocks sleep");
var disabled = options with { SleepEnabled = false, CoolingEnabled = false, ScreenEnabled = false };
for (int s = 795; s <= 1000; s += 5)
    decision = policy.Evaluate(Sample(s), disabled);
Check(!decision.ShouldCool && !decision.ShouldSleep && !decision.ShowClock, "Independent feature switches");

var displayOnly = disabled with { DisplayOffEnabled = true, DisplayOffQuietMinutes = 1 };
policy.Reset();
for (int s = 0; s <= 55; s += 5)
    decision = policy.Evaluate(Sample(s), displayOnly);
decision = policy.Evaluate(Sample(60) with { NetworkKiBPerSecond = 8 }, displayOnly);
Check(!decision.ShouldTurnOffDisplay && decision.QuietFor.TotalSeconds == 55, "First busy interval blocks the display timeout immediately");
decision = policy.Evaluate(Sample(65) with { NetworkKiBPerSecond = 8 }, displayOnly);
Check(decision.QuietFor == TimeSpan.Zero, "Repeated network activity discards previous quiet time");
for (int s = 70; s <= 125; s += 5)
    decision = policy.Evaluate(Sample(s), displayOnly);
decision = policy.Evaluate(Sample(129), displayOnly);
Check(!decision.ShouldTurnOffDisplay, "Display stays on just before the threshold");
decision = policy.Evaluate(Sample(130), displayOnly);
Check(decision.ShouldTurnOffDisplay && !decision.ShouldSleep && !decision.ShowClock, "Display timeout is independent of sleep and clock");
decision = policy.Evaluate(Sample(131), disabled);
Check(!decision.ShouldTurnOffDisplay, "Display power-off is opt-in");
decision = policy.Evaluate(Sample(132) with { InputIdle = TimeSpan.Zero }, displayOnly);
Check(!decision.ShouldTurnOffDisplay && decision.QuietFor == TimeSpan.Zero, "User input restarts display timeout");

var oneMinute = options with { SleepQuietMinutes = 1, DisplayOffEnabled = true, DisplayOffQuietMinutes = 1 };
policy.Reset();
for (int s = 0; s <= 80; s += 2)
{
    // Two unrelated, isolated CPU spikes. Exclude both busy intervals and the
    // first quiet sample after each spike; delay actions until the burst window ends.
    var sample = s is 30 or 58 ? Sample(s) with { CpuPercent = 55 } : Sample(s);
    decision = policy.Evaluate(sample, oneMinute);
    bool eligible = s >= 74;
    if (decision.ShouldSleep != eligible || decision.ShouldCool != eligible || decision.ShouldTurnOffDisplay != eligible)
        throw new Exception($"Isolated spikes at {s}: {decision}");
}
Check(decision.QuietFor.TotalSeconds == 72, "Isolated spikes preserve only observed quiet intervals");
policy.Reset();
for (int s = 0; s <= 600; s += 2)
{
    // 14 seconds between packets, with quiet samples in between. First hit
    // is two seconds before eligibility, testing protection of an old idle balance.
    var sample = s >= 58 && (s - 58) % 14 == 0 ? Sample(s) with { NetworkKiBPerSecond = 2 } : Sample(s);
    decision = policy.Evaluate(sample, oneMinute);
    if (decision.ShouldSleep || decision.ShouldCool || decision.ShouldTurnOffDisplay)
        throw new Exception($"Bursty transfer at {s}: {decision}");
}
Check(decision.QuietFor < TimeSpan.FromSeconds(14), "Frequent small transfer bursts indefinitely block all three actions");
foreach (var load in new[] { "CPU", "Disk" })
{
    policy.Reset();
    for (int s = 0; s <= 600; s += 2)
    {
        var sample = load == "CPU" ? Sample(s) with { CpuPercent = 15 } : Sample(s) with { DiskMiBPerSecond = 2 };
        decision = policy.Evaluate(sample, oneMinute);
        if (decision.ShouldSleep || decision.ShouldCool || decision.ShouldTurnOffDisplay || decision.QuietFor != TimeSpan.Zero)
            throw new Exception($"Sustained {load} work at {s}: {decision}");
    }
    Check(decision.QuietFor == TimeSpan.Zero, $"Continuous {load} activity at its threshold holds all three actions");
}
policy.Reset();
for (int s = 0; s <= 58; s += 2)
    decision = policy.Evaluate(Sample(s), oneMinute);
decision = policy.Evaluate(Sample(60) with { CpuPercent = 55, InputIdle = TimeSpan.Zero }, oneMinute);
Check(decision.QuietFor == TimeSpan.Zero && !decision.ShouldSleep, "Input resets accumulated quiet time during a CPU spike");
for (int s = 62; s <= 120; s += 2)
    decision = policy.Evaluate(Sample(s), oneMinute);
Check(!decision.ShouldSleep, "A full observed quiet interval is required after input during a spike");
decision = policy.Evaluate(Sample(122), oneMinute);
Check(decision.ShouldSleep, "After input and a spike the full configured quiet interval permits sleep");

if (args.Contains("--live"))
{
    using var sampler = new WindowsActivitySampler();
    var sample = sampler.Read();
    for (int attempt = 0; !sample.Valid && attempt < 4; attempt++)
    {
        Thread.Sleep(1200);
        sample = sampler.Read();
    }
    Check(sample.Valid, "Windows native sensors: " + sample);
    sampler.Reset();
    Check(!sampler.Read().Valid, "Reset rebases native counters");
}
