using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Label = System.Windows.Controls.TextBlock;
using Brush = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using FontFamily = System.Windows.Media.FontFamily;
using HAlignment = System.Windows.HorizontalAlignment;

namespace Nocturne.Desktop.Platform;

/// <summary>Small click-through windows leave the actual desktop and its wallpaper visible.</summary>
public sealed class DesktopClock : IDisposable
{
    private readonly List<Face> faces = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private long previewUntil;
    private uint inputAtShow;
    public bool IsVisible => faces.Count != 0;

    public DesktopClock() => timer.Tick += Tick;

    public void Show() => Open(preview: false);

    public void Preview()
    {
        Hide();
        Open(preview: true);
    }

    private void Open(bool preview)
    {
        if (IsVisible || !OnInteractiveDesktop() || !ReadInput(out inputAtShow)) return;
        IntPtr desktop = preview ? IntPtr.Zero : FindDesktopLayer();
        if (!preview && desktop == IntPtr.Zero) return;
        previewUntil = preview ? Environment.TickCount64 + 5000 : 0;
        try
        {
            var monitors = new List<Rect>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr monitor, IntPtr dc, ref Rect bounds, IntPtr data) =>
            {
                monitors.Add(bounds);
                return true;
            }, IntPtr.Zero);
            if (monitors.Count == 0) throw new InvalidOperationException("Windows не вернула список мониторов.");
            foreach (Rect bounds in monitors)
            {
                var face = new Face();
                faces.Add(face);
                face.Open(bounds, desktop, preview);
            }
            SystemEvents.DisplaySettingsChanged += DisplaySettingsChanged;
            timer.Start();
        }
        catch
        {
            Hide();
            throw;
        }
    }

    public void Hide()
    {
        timer.Stop();
        SystemEvents.DisplaySettingsChanged -= DisplaySettingsChanged;
        foreach (Face face in faces) face.Window.Close();
        faces.Clear();
        previewUntil = 0;
    }

    private void Tick(object? sender, EventArgs e)
    {
        if (!ReadInput(out uint last) || last != inputAtShow ||
            (previewUntil != 0 && Environment.TickCount64 >= previewUntil))
        {
            Hide();
            return;
        }
        foreach (Face face in faces) face.Update();
    }

    private void DisplaySettingsChanged(object? sender, EventArgs e) =>
        timer.Dispatcher.BeginInvoke(new Action(Hide));

    public void Dispose()
    {
        Hide();
        timer.Tick -= Tick;
    }

    private sealed class Face
    {
        public Window Window { get; }
        private readonly Label time;
        private readonly Label date;
        private DateTime rendered;

        public Face()
        {
            time = new Label { Foreground = Brush.White, FontFamily = new FontFamily("Segoe UI Variable Display, Segoe UI"),
                FontWeight = FontWeights.Bold, FontSize = 74, HorizontalAlignment = HAlignment.Center };
            date = new Label { Foreground = Brush.Gainsboro, FontFamily = new FontFamily("Segoe UI"),
                FontWeight = FontWeights.SemiBold, FontSize = 14, HorizontalAlignment = HAlignment.Center };
            var stack = new StackPanel();
            stack.Children.Add(time);
            stack.Children.Add(date);
            Window = new Window
            {
                Width = 286, Height = 150, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, ShowActivated = false, Focusable = false, IsHitTestVisible = false,
                AllowsTransparency = true, Background = Brush.Transparent, Opacity = 0,
                Content = new Border
                {
                    BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(155, 230, 230, 230)),
                    Background = new SolidColorBrush(Color.FromArgb(165, 12, 12, 12)),
                    Child = stack, Padding = new Thickness(8, 6, 8, 8)
                }
            };
            Update();
        }

        public void Open(Rect bounds, IntPtr desktop, bool preview)
        {
            var hwnd = new WindowInteropHelper(Window).EnsureHandle();
            const int extendedStyle = -20;
            // WS_EX_TOOLWINDOW, WS_EX_TRANSPARENT, WS_EX_NOACTIVATE
            SetWindowLongW(hwnd, extendedStyle, GetWindowLongW(hwnd, extendedStyle) | 0x080000A0);
            Window.Show();
            // Moving the HWND first lets Windows apply the destination monitor's DPI.
            SetWindowPos(hwnd, IntPtr.Zero, bounds.Left, bounds.Top, 0, 0, 0x15);
            GetWindowRect(hwnd, out Rect own);
            int x = bounds.Left + ((bounds.Right - bounds.Left) - (own.Right - own.Left)) / 2;
            int y = bounds.Top + ((bounds.Bottom - bounds.Top) - (own.Bottom - own.Top)) / 2;
            if (preview)
            {
                SetWindowPos(hwnd, new IntPtr(-1), x, y, 0, 0, 0x11); // HWND_TOPMOST, no activation
            }
            else
            {
                // Only move this clock. Place it between regular application windows and Explorer's icons.
                IntPtr aboveDesktop = GetWindow(desktop, 3); // GW_HWNDPREV
                uint flags = 0x11; // SWP_NOSIZE | SWP_NOACTIVATE
                if (aboveDesktop == hwnd) flags |= 4; // already in place
                if (!SetWindowPos(hwnd, aboveDesktop, x, y, 0, 0, flags))
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            Window.Opacity = 1;
        }

        public void Update()
        {
            DateTime now = DateTime.Now;
            if (rendered.Date == now.Date && rendered.Hour == now.Hour && rendered.Minute == now.Minute) return;
            rendered = now;
            time.Text = now.ToString("HH:mm");
            date.Text = now.ToString("dddd, d MMMM", CultureInfo.GetCultureInfo("ru-RU")).ToUpperInvariant();
        }
    }

    private static bool ReadInput(out uint tick)
    {
        var input = new InputInfo { Size = (uint)Marshal.SizeOf<InputInfo>() };
        bool valid = GetLastInputInfo(ref input);
        tick = input.Tick;
        return valid;
    }

    private static bool OnInteractiveDesktop()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new StringBuilder(128);
            return GetUserObjectInformationW(desktop, 2, name, (uint)name.Capacity * 2, out _) &&
                string.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }

    private static IntPtr FindDesktopLayer()
    {
        var shell = GetShellWindow();
        if (shell == IntPtr.Zero) return IntPtr.Zero;
        if (FindWindowExW(shell, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero) return shell;
        // The classic Explorer desktop puts its icon view in a separate top-level WorkerW.
        var worker = IntPtr.Zero;
        while ((worker = FindWindowExW(IntPtr.Zero, worker, "WorkerW", null)) != IntPtr.Zero)
            if (IsWindowVisible(worker) && FindWindowExW(worker, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
                return worker;
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct InputInfo { public uint Size, Tick; }
    private delegate bool MonitorEnum(IntPtr monitor, IntPtr dc, ref Rect bounds, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, MonitorEnum visitor, IntPtr data);
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref InputInfo input);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string className, string? title);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect bounds);
    [DllImport("user32.dll")] private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, StringBuilder value, uint size, out uint needed);
}
