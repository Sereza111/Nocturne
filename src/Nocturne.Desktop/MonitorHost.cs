using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using Nocturne.Core;
using Nocturne.Desktop.Platform;

namespace Nocturne.Desktop;

internal sealed class MonitorHost : IDisposable
{
    private readonly MainWindow window;
    private readonly WindowsActivitySampler sampler = new();
    private readonly IdlePolicy policy = new();
    private readonly PowerController power = new();
    private readonly CoolingController cooling = new();
    private readonly DesktopClock clock = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(2) };
    private IdleOptions options = new();
    private bool locked;
    private bool preview;
    private bool disposed;
    private long monitoringSince = Environment.TickCount64;
    private string? lastError;
    private long nextCoolingTry;
    private bool displayOff;
    private long displayOffAt;
    private long nextDisplayTry;
    private long nextSleepTry;
    private string? sleepVeto;
    private long nextDiagnostic;
    private string? lastDiagnostic;
    private long? sensorFailureSince;
    public bool Paused { get; private set; }

    public MonitorHost(MainWindow window)
    {
        this.window = window;
        window.ClockPreviewRequested += PreviewClock;
        window.PauseRequested += TogglePause;
        window.SettingsRequested += Apply;
        timer.Tick += (_, _) => Tick();
    }

    public void Start()
    {
        try
        {
            foreach (var entry in LocalStore.ReadHistory().TakeLast(100))
                window.AddEntry(entry.When, entry.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { window.AddEntry(DateTime.Now, "Не удалось прочитать журнал: " + ex.Message); }
        try { options = LocalStore.Read(); }
        catch (Exception ex)
        {
            Paused = true;
            Log("Наблюдение приостановлено. Ошибка чтения настроек: " + ex.Message);
        }
        try { cooling.Recover(); }
        catch (Exception ex) { Log("Не удалось восстановить профиль питания: " + ex.Message); }
        window.DisplaySettings(options);
        Log("Приложение запущено.");
        Tick();
        timer.Start();
    }

    public void Log(string message)
    {
        var entry = new LocalStore.Entry(DateTime.Now, message);
        window.AddEntry(entry.When, message);
        try { LocalStore.Log(entry); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Apply(IdleOptions updated)
    {
        try { LocalStore.Write(updated); }
        catch (Exception ex)
        {
            Log("Настройки не сохранены: " + ex.Message);
            MessageBox.Show(window, ex.Message, "Настройки Nocturne");
            return;
        }
        options = updated with { };
        window.DisplaySettings(options);
        ResetAfterPowerChange();
        Log("Правила сохранены.");
        Tick();
    }

    public void TogglePause()
    {
        Paused = !Paused;
        ResetAfterPowerChange();
        Log(Paused ? "Наблюдение приостановлено." : "Наблюдение возобновлено.");
        Tick();
    }

    public void SessionChanged(bool isLocked)
    {
        locked = isLocked;
        ResetAfterPowerChange();
        Tick();
    }

    public void ResetAfterPowerChange()
    {
        if (disposed) return;
        policy.Reset();
        sampler.Reset();
        monitoringSince = Environment.TickCount64;
        displayOff = false;
        nextDisplayTry = 0;
        nextSleepTry = 0;
        sleepVeto = null;
        lastDiagnostic = null;
        nextDiagnostic = 0;
        sensorFailureSince = null;
        CloseClock();
        nextCoolingTry = 0;
        UpdateCooling(false);
    }

    public void CloseClock()
    {
        preview = false;
        if (clock.IsVisible) clock.Hide();
    }

    private void PreviewClock()
    {
        try
        {
            clock.Preview();
            preview = clock.IsVisible;
        }
        catch (Exception ex) { Log("Не удалось показать часы: " + ex.Message); }
    }

    private void UpdateCooling(bool enabled)
    {
        if (Environment.TickCount64 < nextCoolingTry) return;
        try
        {
            bool wasActive = cooling.IsActive;
            cooling.SetEnabled(enabled);
            if (wasActive != cooling.IsActive)
                Log(cooling.IsActive ? "Включён экономичный профиль питания." : "Завершён экономичный режим.");
        }
        catch (Exception ex)
        {
            Log("Профиль питания: " + ex.Message);
            nextCoolingTry = Environment.TickCount64 + 60000;
        }
    }

    private void Tick()
    {
        if (disposed) return;
        try
        {
            ActivitySample sample = sampler.Read();
            if (displayOff && sample.InputIdle.TotalMilliseconds + 100 < Environment.TickCount64 - displayOffAt)
                displayOff = false;
            bool manageDisplay = !Paused && !locked && (options.ScreenEnabled || options.DisplayOffEnabled);
            if (sample.Valid) sensorFailureSince = null;
            else sensorFailureSince ??= Environment.TickCount64;
            bool useWindowsTimers = sensorFailureSince is long since && Environment.TickCount64 - since >= 60000;
            power.SetAwake(!useWindowsTimers && !Paused && options.SleepEnabled,
                (!useWindowsTimers && manageDisplay && !displayOff) || preview);
            string? presentation = locked ? null : power.GetPresentationBlocker();
            string? blocker = options.RespectFullscreen ? presentation : null;
            blocker ??= options.RespectAudio ? PowerController.GetMediaBlocker() : null;
            if (Paused || blocker != null) policy.Reset();
            var state = policy.Evaluate(sample, options);
            string reason = Paused ? "Автоматика приостановлена" : blocker ?? state.Reason;
            if (useWindowsTimers && !Paused) reason = "Действуют таймеры Windows. " + state.Reason;

            if (!clock.IsVisible) preview = false;
            if (!preview)
            {
                bool showClock = !Paused && !locked && !displayOff && presentation == null && state.ShowClock &&
                    Environment.TickCount64 - monitoringSince >= TimeSpan.FromMinutes(options.ScreenIdleMinutes).TotalMilliseconds;
                if (showClock && !clock.IsVisible) { clock.Show(); if (clock.IsVisible) Log("Включены часы рабочего стола."); }
                if (!showClock && clock.IsVisible) CloseClock();
            }
            bool eligible = !Paused && !preview && blocker == null;
            if (!state.ShouldSleep || !eligible)
            {
                nextSleepTry = 0;
                sleepVeto = null;
            }
            UpdateCooling(eligible && state.ShouldCool);
            if (eligible && !locked && !displayOff && state.ShouldTurnOffDisplay && !state.ShouldSleep &&
                Environment.TickCount64 >= nextDisplayTry)
            {
                power.SetAwake(options.SleepEnabled, false);
                if (power.TryTurnOffDisplay(options.RespectAudio, options.RespectFullscreen))
                {
                    displayOff = true;
                    displayOffAt = Environment.TickCount64;
                    CloseClock();
                    Log("Запрошено отключение дисплея.");
                }
                else Log("Гашение отложено. " + power.LastVetoReason);
                nextDisplayTry = Environment.TickCount64 + 60000;
            }
            if (eligible && state.ShouldSleep && Environment.TickCount64 >= nextSleepTry)
            {
                nextSleepTry = Environment.TickCount64 + 30000;
                try
                {
                    if (power.Suspend(options.RespectAudio, options.RespectFullscreen,
                        () => Log("Покой подтверждён. Отправляется запрос перехода в сон.")))
                    {
                        Log("Windows приняла запрос перехода в сон.");
                        ResetAfterPowerChange();
                        return;
                    }
                    sleepVeto = power.LastVetoReason;
                }
                catch (Exception ex) { sleepVeto = "Ошибка перехода в сон: " + ex.Message; }
            }
            if (sleepVeto != null) reason = sleepVeto;
            bool quiet = eligible && state.CountingQuiet && sleepVeto == null;
            if (!Paused && options.SleepEnabled && (useWindowsTimers || sample.InputIdle >= TimeSpan.FromMinutes(1)) && !quiet &&
                (nextDiagnostic <= Environment.TickCount64 || (lastDiagnostic == null && sleepVeto != null)))
            {
                if (reason != lastDiagnostic || sleepVeto == null)
                    Log($"Сон отложен. {reason}. Без ввода {Duration(sample.InputIdle)}, сеть {sample.NetworkKiBPerSecond:N1} КиБ/с, ЦП {sample.CpuPercent:N0} %, диск {sample.DiskMiBPerSecond:N2} МиБ/с.");
                lastDiagnostic = reason;
                nextDiagnostic = Environment.TickCount64 + 60000;
            }
            if (quiet && options.SleepEnabled)
            {
                var remaining = TimeSpan.FromMinutes(options.SleepQuietMinutes) - state.QuietFor;
                if (remaining > TimeSpan.Zero) reason = "До сна " + Duration(remaining);
            }
            string title = Paused ? "Пауза" : !sample.Valid ? "Сбор данных" : sleepVeto != null ? "Сон отложен" : quiet
                ? "Система в покое" : "Система активна";
            window.DisplayStatus(new DashboardStatus
            {
                Title = title, Detail = reason, Paused = Paused,
                InputIdle = Duration(sample.InputIdle), Quiet = Duration(state.QuietFor),
                Network = sample.Valid ? $"{sample.NetworkKiBPerSecond:N1} КиБ/с" : "—",
                Disk = sample.Valid ? $"{sample.DiskMiBPerSecond:N2} МиБ/с" : "—",
                Cpu = sample.Valid ? $"{sample.CpuPercent:N0} %" : "—",
                Cooling = cooling.IsActive ? "Включён" : options.CoolingEnabled ? "Ожидание" : "Выключен"
            });
            lastError = null;
        }
        catch (Exception ex)
        {
            policy.Reset();
            if (lastError != ex.Message) Log("Ошибка наблюдения: " + ex.Message);
            lastError = ex.Message;
            window.DisplayStatus(new DashboardStatus { Title = "Ожидание", Detail = ex.Message, Paused = Paused });
        }
    }

    private static string Duration(TimeSpan value) => value.TotalHours >= 1 ? $"{(int)value.TotalHours} ч {value.Minutes} мин" :
        value.TotalMinutes >= 1 ? $"{(int)value.TotalMinutes} мин {value.Seconds} с" : $"{value.Seconds} с";

    public void Dispose()
    {
        disposed = true;
        timer.Stop();
        try { clock.Dispose(); } catch (Exception ex) { Log(ex.Message); }
        try { cooling.Dispose(); } catch (Exception ex) { Log("Восстановление профиля питания: " + ex.Message); }
        try { power.Dispose(); } catch (Exception ex) { Log(ex.Message); }
        sampler.Dispose();
    }
}
