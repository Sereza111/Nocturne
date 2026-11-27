using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Runtime.InteropServices;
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
    private MemoryMappedFile? primaryPid;
    private RegisteredWaitHandle? registration;
    private WindowState restoreState = WindowState.Normal;
    private bool exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        bool trayOnly = e.Args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        // Publish the signal before electing a primary, so simultaneous launches can retain an early request.
        activate = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\Nocturne.Desktop.Show.v1");
        primaryPid = MemoryMappedFile.CreateOrOpen(@"Local\Nocturne.Desktop.PrimaryPID", sizeof(int));
        instance = new Mutex(false, @"Local\Nocturne.Desktop.v1", out bool first);
        using var identity = primaryPid.CreateViewAccessor();
        if (!first)
        {
            if (!trayOnly)
            {
                GrantActivation(identity);
                activate.Set();
            }
            Shutdown();
            return;
        }
        identity.Write(0, Environment.ProcessId);
        dashboard = new MainWindow();
        MainWindow = dashboard;
        dashboard.Closing += OnClosing;
        dashboard.HideRequested += dashboard.Hide;
        dashboard.StateChanged += (_, _) =>
        {
            if (dashboard.WindowState != WindowState.Minimized) restoreState = dashboard.WindowState;
        };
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
        tray.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left) OpenDashboard();
        };
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        if (!trayOnly) OpenDashboard();
        monitor.Start();
    }

    private static void GrantActivation(MemoryMappedViewAccessor identity)
    {
        // A foreground-launched secondary can pass its activation permission to the primary process.
        if (SpinWait.SpinUntil(() => identity.ReadInt32(0) > 0, 200))
        {
            _ = AllowSetForegroundWindow((uint)identity.ReadInt32(0));
            return;
        }

        // Earlier releases publish the show event only. Match their executable and interactive session.
        using var current = Process.GetCurrentProcess();
        foreach (var candidate in Process.GetProcessesByName(current.ProcessName))
        {
            using (candidate)
            {
                try
                {
                    if (candidate.Id != current.Id && candidate.SessionId == current.SessionId &&
                        string.Equals(candidate.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
                        _ = AllowSetForegroundWindow((uint)candidate.Id);
                }
                catch (InvalidOperationException) { } // The other launch has already exited.
                catch (Win32Exception) { } // Process metadata may be unavailable across elevation levels.
            }
        }
    }

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(uint processId);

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
        if (dashboard.WindowState == WindowState.Minimized) dashboard.WindowState = restoreState;
        dashboard.Activate();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (exiting) return;
        e.Cancel = true;
        if (dashboard != null) dashboard.WindowState = WindowState.Minimized;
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
        primaryPid?.Dispose();
        base.OnExit(e);
    }
}
