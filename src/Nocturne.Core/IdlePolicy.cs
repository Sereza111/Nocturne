namespace Nocturne.Core;

public sealed class IdlePolicy
{
    internal static readonly TimeSpan MaximumSampleGap = TimeSpan.FromSeconds(30);
    // At the usual 2-second polling cadence this also covers bursty transfers.
    private static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(15);
    private TimeSpan? previousSample;
    private TimeSpan? lastBusySample;
    private TimeSpan quietFor;

    public void Reset()
    {
        previousSample = null;
        lastBusySample = null;
        quietFor = TimeSpan.Zero;
    }

    public IdleDecision Evaluate(ActivitySample sample, IdleOptions options)
    {
        bool showClock = options.ScreenEnabled && options.ScreenIdleMinutes >= 1
            && sample.InputIdle >= TimeSpan.FromMinutes(options.ScreenIdleMinutes);
        if (!sample.Valid || !SensibleMetrics(sample))
        {
            Reset();
            string detail = string.IsNullOrWhiteSpace(sample.Detail) ? "Ожидание измерений" : sample.Detail;
            return new(TimeSpan.Zero, showClock, false, false, detail);
        }

        var elapsed = sample.Uptime - (previousSample ?? sample.Uptime);
        if (elapsed <= TimeSpan.Zero || elapsed > MaximumSampleGap)
        {
            Reset();
            elapsed = TimeSpan.Zero;
        }
        bool previousWasBusy = lastBusySample.HasValue && lastBusySample == previousSample;
        bool withinBurstWindow = lastBusySample.HasValue && sample.Uptime - lastBusySample.Value <= BurstWindow;
        previousSample = sample.Uptime;

        string? activity = FindActivity(sample, options);
        if (activity != null)
        {
            // One busy interval immediately blocks actions. A second hit confirms work
            // and discards preceding quiet time, even with idle samples between hits.
            if (withinBurstWindow || previousWasBusy || sample.InputIdle <= elapsed)
                quietFor = TimeSpan.Zero;
            lastBusySample = sample.Uptime;
            return new(quietFor, showClock, false, false, activity);
        }

        if (!previousWasBusy)
            quietFor += elapsed;
        // Input may have occurred between polls, including during a burst hold.
        if (sample.InputIdle < quietFor)
            quietFor = sample.InputIdle;
        if (withinBurstWindow)
            return new(quietFor, showClock, false, false, "Проверка после всплеска нагрузки");
        bool shouldSleep = options.SleepEnabled && options.SleepQuietMinutes >= 1
            && quietFor >= TimeSpan.FromMinutes(options.SleepQuietMinutes);
        bool shouldCool = options.CoolingEnabled && options.CoolingQuietMinutes >= 1
            && quietFor >= TimeSpan.FromMinutes(options.CoolingQuietMinutes);
        string reason = sample.InputIdle < TimeSpan.FromSeconds(3) ? "Ввод пользователя" : "Нагрузка ниже порогов";
        return new(quietFor, showClock, shouldSleep, shouldCool, reason)
        {
            CountingQuiet = sample.InputIdle >= TimeSpan.FromSeconds(3),
            ShouldTurnOffDisplay = options.DisplayOffEnabled && options.DisplayOffQuietMinutes >= 1
                && quietFor >= TimeSpan.FromMinutes(options.DisplayOffQuietMinutes)
        };
    }

    private static bool SensibleMetrics(ActivitySample s) =>
        s.Uptime >= TimeSpan.Zero && s.InputIdle >= TimeSpan.Zero &&
        double.IsFinite(s.NetworkKiBPerSecond) && s.NetworkKiBPerSecond >= 0 &&
        double.IsFinite(s.CpuPercent) && s.CpuPercent is >= 0 and <= 100 &&
        double.IsFinite(s.DiskMiBPerSecond) && s.DiskMiBPerSecond >= 0;

    private static string? FindActivity(ActivitySample s, IdleOptions o)
    {
        if (!double.IsFinite(o.NetworkKiBPerSecond) || o.NetworkKiBPerSecond <= 0 ||
            !double.IsFinite(o.CpuPercent) || o.CpuPercent is <= 0 or > 100 ||
            !double.IsFinite(o.DiskMiBPerSecond) || o.DiskMiBPerSecond <= 0)
            return "Проверьте пороги активности";
        if (s.NetworkKiBPerSecond >= o.NetworkKiBPerSecond)
            return "Идёт передача данных";
        if (s.CpuPercent >= o.CpuPercent)
            return "Занят процессор";
        if (s.DiskMiBPerSecond >= o.DiskMiBPerSecond)
            return "Занят диск";
        return null;
    }
}
