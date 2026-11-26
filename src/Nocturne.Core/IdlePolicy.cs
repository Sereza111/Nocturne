namespace Nocturne.Core;

public sealed class IdlePolicy
{
    internal static readonly TimeSpan MaximumSampleGap = TimeSpan.FromSeconds(30);
    private TimeSpan? previousSample;
    private TimeSpan? quietSince;

    public void Reset()
    {
        previousSample = null;
        quietSince = null;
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
            quietSince = null;
        previousSample = sample.Uptime;

        string? activity = FindActivity(sample, options);
        if (activity != null)
        {
            quietSince = null;
            return new(TimeSpan.Zero, showClock, false, false, activity);
        }

        quietSince ??= sample.Uptime;
        // An input event may land between two polls, including the first poll after a stall.
        var lastInput = sample.Uptime - sample.InputIdle;
        if (lastInput > quietSince.Value)
            quietSince = lastInput;

        var quietFor = sample.Uptime - quietSince.Value;
        bool shouldSleep = options.SleepEnabled && options.SleepQuietMinutes >= 1
            && quietFor >= TimeSpan.FromMinutes(options.SleepQuietMinutes);
        bool shouldCool = options.CoolingEnabled && options.CoolingQuietMinutes >= 1
            && quietFor >= TimeSpan.FromMinutes(options.CoolingQuietMinutes);
        string reason = sample.InputIdle < TimeSpan.FromSeconds(3) ? "Ввод пользователя" : "Нагрузка ниже порогов";
        return new(quietFor, showClock, shouldSleep, shouldCool, reason)
        {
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
