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
    Check(!decision.ShouldSleep && decision.QuietFor == TimeSpan.Zero, decision.Reason);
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
Check(!decision.ShouldTurnOffDisplay && decision.QuietFor == TimeSpan.Zero, "Download at display timeout resets quiet history");
for (int s = 65; s <= 120; s += 5)
    decision = policy.Evaluate(Sample(s), displayOnly);
decision = policy.Evaluate(Sample(124), displayOnly);
Check(!decision.ShouldTurnOffDisplay, "Display stays on just before the threshold");
decision = policy.Evaluate(Sample(125), displayOnly);
Check(decision.ShouldTurnOffDisplay && !decision.ShouldSleep && !decision.ShowClock, "Display timeout is independent of sleep and clock");
decision = policy.Evaluate(Sample(126), disabled);
Check(!decision.ShouldTurnOffDisplay, "Display power-off is opt-in");
decision = policy.Evaluate(Sample(127) with { InputIdle = TimeSpan.Zero }, displayOnly);
Check(!decision.ShouldTurnOffDisplay && decision.QuietFor == TimeSpan.Zero, "User input restarts display timeout");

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
