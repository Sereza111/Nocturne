using System;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using Forms = System.Windows.Forms;

namespace Nocturne.Desktop;

public partial class App : Application
{
    private MainWindow? dashboard;
    private MonitorHost? monitor;
    private Forms.NotifyIcon? tray;
    private Forms.ContextMenuStrip? menu;
    private System.Drawing.Icon? icon;
    private Mutex? instance;
    private EventWaitHandle? activate;
    private RegisteredWaitHandle? registration;
    private bool exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        instance = new Mutex(false, @"Local\Nocturne.Desktop.v1", out bool first);
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Nocturne.Desktop.Show.v1");
        if (!first)
        {
            activate.Set();
            Shutdown();
            return;
        }
        dashboard = new MainWindow();
        MainWindow = dashboard;
        dashboard.Closing += OnClosing;
        dashboard.HideRequested += dashboard.Hide;
        monitor = new MonitorHost(dashboard);
        registration = ThreadPool.RegisterWaitForSingleObject(activate,
            (_, _) => Dispatcher.BeginInvoke(OpenDashboard), null, Timeout.Infinite, false);

        menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Открыть Nocturne", null, (_, _) => OpenDashboard());
        var pause = menu.Items.Add("Приостановить", null, (_, _) => monitor.TogglePause());
        var auto = menu.Items.Add("Запускать при входе в Windows", null, (_, _) => ToggleStartup()) as Forms.ToolStripMenuItem;
        menu.Opening += (_, _) =>
        {
            pause.Text = monitor.Paused ? "Продолжить наблюдение" : "Приостановить";
            if (auto != null) auto.Checked = StartupEnabled();
        };
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Выход", null, (_, _) => { exiting = true; Shutdown(); });
        using var iconData = GetResourceStream(new Uri("Nocturne.ico", UriKind.Relative)).Stream;
        icon = new System.Drawing.Icon(iconData);
        tray = new Forms.NotifyIcon { Icon = icon, Text = "Nocturne · монитор активности", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => OpenDashboard();
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        if (!e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase)) OpenDashboard();
        monitor.Start();
    }

    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static bool StartupEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue("Nocturne") is string value && value == StartupCommand();
    }
    private static string StartupCommand() => $"\"{Environment.ProcessPath}\" --tray";
    private void ToggleStartup()
    {
        try
        {
            bool enabled = StartupEnabled();
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (enabled) key.DeleteValue("Nocturne", false);
            else key.SetValue("Nocturne", StartupCommand());
            monitor?.Log(enabled ? "Автозапуск отключён." : "Автозапуск включён.");
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Автозапуск Nocturne"); }
    }

    private void OpenDashboard()
    {
        if (exiting || dashboard == null) return;
        monitor?.CloseClock();
        dashboard.Show();
        if (dashboard.WindowState == WindowState.Minimized) dashboard.WindowState = WindowState.Normal;
        dashboard.Activate();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        dashboard?.Hide();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.StatusChange)
            Dispatcher.BeginInvoke(() => monitor?.ResetAfterPowerChange());
    }

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e)
    {
        if (e.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.RemoteDisconnect or SessionSwitchReason.ConsoleDisconnect)
            Dispatcher.BeginInvoke(() => monitor?.SessionChanged(true));
        if (e.Reason is SessionSwitchReason.SessionUnlock or SessionSwitchReason.RemoteConnect or SessionSwitchReason.ConsoleConnect)
            Dispatcher.BeginInvoke(() => monitor?.SessionChanged(false));
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        exiting = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        exiting = true;
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        registration?.Unregister(null);
        monitor?.Dispose();
        tray?.Dispose();
        menu?.Dispose();
        icon?.Dispose();
        activate?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}
