using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Nocturne.Desktop.Platform;

/// <summary>The execution state is per thread. Use this controller on the dispatcher thread.</summary>
public sealed class PowerController : IDisposable
{
    private const uint Continuous = 0x80000000;
    private const uint SystemRequired = 1;
    private const uint DisplayRequired = 2;
    private uint current = Continuous;

    public void SetAwake(bool system, bool display)
    {
        uint next = Continuous | (system ? SystemRequired : 0) | (display ? DisplayRequired : 0);
        if (next != current) Update(next);
    }

    private void Update(uint value)
    {
        if (SetThreadExecutionState(value) == 0)
            throw new InvalidOperationException("Windows отклонила запрос управления простоем.");
        current = value;
    }

    public string? LastVetoReason { get; private set; }
    public bool IsPresentationActive() => GetPresentationBlocker() != null;
    public static bool IsMediaActive() => GetMediaBlocker() != null;
    public static string? GetMediaBlocker() => AudioMeter.GetBlocker();

    public string? GetPresentationBlocker()
    {
        if (SHQueryUserNotificationState(out int state) != 0) return null;
        if (state == 4) return "В Windows включён режим презентации";
        if (state is not (2 or 3)) return null;

        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || hwnd == GetShellWindow() || IsIconic(hwnd)) return null;
        var className = new StringBuilder(128);
        GetClassNameW(hwnd, className, className.Capacity);
        if (className.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd")
            return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        string? name = ProcessName(pid);
        if (pid == Environment.ProcessId || IsWallpaperRenderer(name) || name is "LockApp" or "LogonUI")
            return null;
        // QUNS_BUSY also covers notification suppression. Confirm an actual full-monitor window.
        if (state == 2)
        {
            var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(MonitorFromWindow(hwnd, 2), ref monitor) || !GetWindowRect(hwnd, out var frame))
                return null;
            var bounds = monitor.Bounds;
            if (frame.Left > bounds.Left || frame.Top > bounds.Top || frame.Right < bounds.Right || frame.Bottom < bounds.Bottom)
                return null;
            // Maximized framed windows can extend behind an auto-hidden taskbar.
            if (IsZoomed(hwnd) && (GetWindowLongW(hwnd, -16) & 0x00C00000) != 0) return null;
        }
        return name is null ? "Полноэкранное приложение" : $"Полноэкранное приложение · {name}.exe";
    }

    internal static bool IsWallpaperRenderer(string? name) =>
        name?.ToLowerInvariant() is "wallpaper32" or "wallpaper64" or "webwallpaper32" or
            "webwallpaper64" or "edgewallpaper32" or "edgewallpaper64";

    internal static string? ProcessName(uint pid)
    {
        if (pid == 0) return null;
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public uint Size; public Rect Bounds, WorkArea; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint process);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetClassNameW(IntPtr hwnd, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint fallback);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect frame);

    private static uint ReadExecutionState()
    {
        int result = CallNtPowerInformation(16, IntPtr.Zero, 0, out uint state, sizeof(uint));
        if (result != 0)
            throw new InvalidOperationException($"Не удалось проверить запросы питания (0x{result:X8}).");
        return state;
    }

    private bool IsBlocked(uint mask, bool respectAudio, bool respectFullscreen)
    {
        LastVetoReason = respectFullscreen ? GetPresentationBlocker() : null;
        if (LastVetoReason == null && respectAudio) LastVetoReason = GetMediaBlocker();
        if (LastVetoReason == null)
        {
            uint requests = ReadExecutionState() & mask;
            LastVetoReason = requests switch
            {
                SystemRequired => "Windows удерживает компьютер включённым (SYSTEM_REQUIRED)",
                DisplayRequired => "Windows удерживает дисплей включённым (DISPLAY_REQUIRED)",
                SystemRequired | DisplayRequired => "Windows удерживает компьютер и дисплей включёнными (SYSTEM_REQUIRED, DISPLAY_REQUIRED)",
                _ => null
            };
        }
        return LastVetoReason != null;
    }

    public bool TryTurnOffDisplay(bool respectAudio = true, bool respectFullscreen = true)
    {
        SetAwake((current & SystemRequired) != 0, false);
        if (IsBlocked(DisplayRequired, respectAudio, respectFullscreen))
            return false;

        IntPtr shell = GetShellWindow();
        if (shell == IntPtr.Zero)
            throw new InvalidOperationException("Рабочий стол Windows недоступен.");
        // Send WM_SYSCOMMAND / SC_MONITORPOWER to one desktop window so a hung application
        // cannot multiply the timeout by the total number of top-level windows.
        if (SendMessageTimeoutW(shell, 0x0112, 0xF170, 2, 0x0002, 1500, out _) == IntPtr.Zero)
            throw new InvalidOperationException("Windows не подтвердила получение запроса отключения экрана.");
        return true;
    }

    public bool Suspend(bool respectAudio = true, bool respectFullscreen = true, Action? beforeSuspend = null)
    {
        uint previous = current;
        try
        {
            SetAwake(false, false);
            // Read aggregate execution state only after clearing this thread's own requirements.
            if (IsBlocked(SystemRequired | DisplayRequired, respectAudio, respectFullscreen))
                return false;

            using var privilege = new ShutdownPrivilege();
            beforeSuspend?.Invoke();
            if (!SetSuspendState(false, false, false))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return true;
        }
        finally
        {
            if (current != previous) Update(previous);
        }
    }

    public void Dispose() => SetAwake(false, false);

    private sealed class ShutdownPrivilege : IDisposable
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct TokenPrivileges
        {
            public uint Count;
            public uint LuidLow;
            public int LuidHigh;
            public uint Attributes;
        }
        private readonly SafeAccessTokenHandle token;
        private TokenPrivileges previous;
        public ShutdownPrivilege()
        {
            if (!OpenProcessToken(GetCurrentProcess(), 0x28, out token))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var requested = new TokenPrivileges { Count = 1, Attributes = 2 };
                if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                requested.LuidLow = (uint)luid;
                requested.LuidHigh = (int)(luid >> 32);
                bool success = AdjustTokenPrivileges(token, false, ref requested, (uint)Marshal.SizeOf<TokenPrivileges>(), out previous, out _);
                int error = Marshal.GetLastWin32Error();
                if (!success || error != 0) throw new Win32Exception(error);
            }
            catch
            {
                token.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (previous.Count != 0)
                AdjustTokenPrivileges(token, false, ref previous, (uint)Marshal.SizeOf<TokenPrivileges>(), out _, out _);
            token.Dispose();
        }

        [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)] private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, ref TokenPrivileges requested, uint size, out TokenPrivileges previous, out uint used);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint message, nuint wParam, nint lParam, uint flags, uint timeout, out nuint result);
    [DllImport("kernel32.dll")] private static extern uint SetThreadExecutionState(uint state);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("powrprof.dll")] private static extern int CallNtPowerInformation(int level, IntPtr input, uint inputSize, out uint state, uint size);
    [DllImport("powrprof.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate, [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);
}

internal static class AudioMeter
{
    // Use the multimedia render endpoint's peak level. Release every reference each poll
    // so Bluetooth reconnects and default-endpoint changes are picked up immediately.
    public static string? GetBlocker()
    {
        object? enumerator = null, device = null, meter = null;
        try
        {
            enumerator = new DeviceEnumerator();
            ((IMMDeviceEnumerator)enumerator).GetDefaultAudioEndpoint(0, 1, out var output);
            device = output;
            Guid iid = typeof(IAudioMeterInformation).GUID;
            output.Activate(ref iid, 23, IntPtr.Zero, out meter);
            ((IAudioMeterInformation)meter).GetPeakValue(out float peak);
            return peak > 0.0001f && IsEndpointAudible(output) ? GetSessionBlocker(output) : null;
        }
        catch (COMException) { return null; }
        finally
        {
            if (meter != null) Marshal.ReleaseComObject(meter);
            if (device != null) Marshal.ReleaseComObject(device);
            if (enumerator != null) Marshal.ReleaseComObject(enumerator);
        }
    }

    private static bool IsEndpointAudible(IMMDevice output)
    {
        object? volume = null;
        try
        {
            var iid = typeof(IAudioEndpointVolume).GUID;
            output.Activate(ref iid, 23, IntPtr.Zero, out volume);
            var control = (IAudioEndpointVolume)volume;
            control.GetMute(out bool muted);
            control.GetMasterVolumeLevelScalar(out float gain);
            return !muted && gain > 0;
        }
        catch (COMException) { return true; }
        finally { if (volume != null) Marshal.ReleaseComObject(volume); }
    }

    private static string? GetSessionBlocker(IMMDevice output)
    {
        object? manager = null;
        IAudioSessionEnumerator? sessions = null;
        try
        {
            Guid iid = typeof(IAudioSessionManager2).GUID;
            output.Activate(ref iid, 23, IntPtr.Zero, out manager);
            ((IAudioSessionManager2)manager).GetSessionEnumerator(out sessions);
            sessions.GetCount(out int count);
            bool hasActiveSession = false;
            for (int i = 0; i < count; i++)
            {
                sessions.GetSession(i, out object session);
                try
                {
                    var control = (IAudioSessionControl2)session;
                    control.GetState(out int state);
                    if (state != 1) continue;
                    hasActiveSession = true;
                    control.GetProcessId(out uint pid);
                    string? name = PowerController.ProcessName(pid);
                    if (PowerController.IsWallpaperRenderer(name)) continue;
                    var volume = (ISimpleAudioVolume)session;
                    volume.GetMute(out bool muted);
                    volume.GetMasterVolume(out float gain);
                    if (muted || gain <= 0) continue;
                    ((IAudioMeterInformation)session).GetPeakValue(out float level);
                    if (level > 0.0001f)
                        return name is null ? "Воспроизводится звук" : $"Воспроизводится звук · {name}.exe";
                }
                catch (COMException)
                {
                    // Sessions may expire or disconnect between enumeration and reading their state.
                }
                finally { Marshal.ReleaseComObject(session); }
            }
            // Preserve endpoint-only activity, e.g. renderers exposing no shared session.
            return hasActiveSession ? null : "Воспроизводится звук на устройстве вывода";
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return "Воспроизводится звук на устройстве вывода";
        }
        finally
        {
            if (sessions != null) Marshal.ReleaseComObject(sessions);
            if (manager != null) Marshal.ReleaseComObject(manager);
        }
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify();
        void UnregisterControlChangeNotify();
        void GetChannelCount();
        void SetMasterVolumeLevel();
        void SetMasterVolumeLevelScalar();
        void GetMasterVolumeLevel();
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel();
        void SetChannelVolumeLevelScalar();
        void GetChannelVolumeLevel();
        void GetChannelVolumeLevelScalar();
        void SetMute();
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8")]
    private interface ISimpleAudioVolume
    {
        void SetMasterVolume(float level, IntPtr context);
        void GetMasterVolume(out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, IntPtr context);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F")]
    private interface IAudioSessionManager2
    {
        void GetAudioSessionControl();
        void GetSimpleAudioVolume();
        void GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8")]
    private interface IAudioSessionEnumerator
    {
        void GetCount(out int count);
        void GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D")]
    private interface IAudioSessionControl2
    {
        void GetState(out int state);
        void GetDisplayName();
        void SetDisplayName();
        void GetIconPath();
        void SetIconPath();
        void GetGroupingParam();
        void SetGroupingParam();
        void RegisterAudioSessionNotification();
        void UnregisterAudioSessionNotification();
        void GetSessionIdentifier();
        void GetSessionInstanceIdentifier();
        void GetProcessId(out uint pid);
    }
    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class DeviceEnumerator { }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(int flow, uint mask, out IntPtr collection);
        void GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
    }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    private interface IMMDevice
    {
        void Activate(ref Guid iid, uint context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object result);
    }
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064")]
    private interface IAudioMeterInformation
    {
        void GetPeakValue(out float value);
    }
}
