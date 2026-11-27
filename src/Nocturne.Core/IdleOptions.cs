namespace Nocturne.Core;

public sealed record IdleOptions
{
    public bool RespectAudio { get; set; } = true;
    public bool RespectFullscreen { get; set; } = true;
    public bool SleepEnabled { get; set; } = true;
    public bool ScreenEnabled { get; set; } = true;
    public bool DisplayOffEnabled { get; set; }
    public bool CoolingEnabled { get; set; }
    public int ScreenIdleMinutes { get; set; } = 5;
    public int DisplayOffQuietMinutes { get; set; } = 10;
    public int SleepQuietMinutes { get; set; } = 15;
    public int CoolingQuietMinutes { get; set; } = 5;
    public double NetworkKiBPerSecond { get; set; } = 2;
    public double CpuPercent { get; set; } = 15;
    public double DiskMiBPerSecond { get; set; } = 2;
}

public sealed record ActivitySample(
    TimeSpan Uptime,
    TimeSpan InputIdle,
    double NetworkKiBPerSecond,
    double CpuPercent,
    double DiskMiBPerSecond,
    bool Valid,
    string Detail);

public sealed record IdleDecision(
    TimeSpan QuietFor,
    bool ShowClock,
    bool ShouldSleep,
    bool ShouldCool,
    string Reason)
{
    public bool ShouldTurnOffDisplay { get; init; }
    public bool CountingQuiet { get; init; }
}
