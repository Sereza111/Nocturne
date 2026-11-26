using System.ComponentModel;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Nocturne.Core;

public sealed class WindowsActivitySampler : IDisposable
{
    private sealed record Snapshot(TimeSpan Uptime, ulong CpuTotal, ulong CpuIdle, Dictionary<string, long> Network);

    private Snapshot? previous;
    private readonly DiskCounter disk = new();

    // Read and Reset run serially on the application's monitoring thread.
    public ActivitySample Read()
    {
        var now = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var idle = TimeSpan.Zero;
        try
        {
            var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
            if (!GetLastInputInfo(ref input))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Недоступен счётчик ввода");
            // LASTINPUTINFO uses a wrapping 32-bit timestamp.
            idle = TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - input.Tick));
            if (!GetSystemTimes(out var idleTicks, out var kernelTicks, out var userTicks))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Недоступен счётчик процессора");

            var network = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback || adapter.OperationalStatus != OperationalStatus.Up)
                    continue;
                var stats = adapter.GetIPStatistics();
                network.Add(adapter.Id, checked(stats.BytesReceived + stats.BytesSent));
            }

            var current = new Snapshot(now, kernelTicks + userTicks, idleTicks, network);
            var before = previous;
            previous = current;
            var diskMiB = disk.ReadMiBPerSecond();
            if (before is null || diskMiB is null)
                return new(now, idle, 0, 0, 0, false, "Первое измерение");
            var interval = now - before.Uptime;
            if (interval <= TimeSpan.Zero || interval > IdlePolicy.MaximumSampleGap ||
                before.CpuTotal >= current.CpuTotal || before.CpuIdle > current.CpuIdle ||
                current.Network.Count != before.Network.Count)
                return new(now, idle, 0, 0, 0, false, "Обновление счётчиков");
            long bytes = 0;
            foreach (var (key, total) in network)
            {
                if (!before.Network.TryGetValue(key, out long previousTotal) || total < previousTotal)
                    return new(now, idle, 0, 0, 0, false, "Изменилась сеть");
                bytes = checked(bytes + total - previousTotal);
            }
            ulong totalCpu = current.CpuTotal - before.CpuTotal;
            ulong idleCpu = current.CpuIdle - before.CpuIdle;
            if (idleCpu > totalCpu)
                return new(now, idle, 0, 0, 0, false, "Обновление счётчика процессора");

            double cpu = 100.0 * (totalCpu - idleCpu) / totalCpu;
            double kiB = bytes / (1024.0 * interval.TotalSeconds);
            return new(now, idle, kiB, cpu, diskMiB.Value, true, "");
        }
        catch (Exception e) when (e is Win32Exception or UnauthorizedAccessException or OverflowException or InvalidOperationException)
        {
            Reset();
            return new(now, idle, 0, 0, 0, false, e.Message);
        }
    }

    public void Reset()
    {
        previous = null;
        disk.Dispose();
    }

    public void Dispose() => Reset();

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Tick; }

    [DllImport("user32", SetLastError = true)]
    private static extern bool GetLastInputInfo(ref LastInput input);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong idle, out ulong kernel, out ulong user);
}

internal sealed class DiskCounter : IDisposable
{
    private IntPtr query;
    private IntPtr counter;

    public double? ReadMiBPerSecond()
    {
        bool firstReading = query == IntPtr.Zero;
        if (firstReading)
        {
            Check(PdhOpenQueryW(null, IntPtr.Zero, out query));
            Check(PdhAddEnglishCounterW(query, @"\PhysicalDisk(_Total)\Disk Bytes/sec", IntPtr.Zero, out counter));
        }
        Check(PdhCollectQueryData(query));
        if (firstReading)
            return null;

        const uint doubleFormat = 0x200;
        Check(PdhGetFormattedCounterValue(counter, doubleFormat, IntPtr.Zero, out var result));
        if (result.Status > 1)
            Check(result.Status);
        if (!double.IsFinite(result.Value) || result.Value < 0)
            throw new InvalidOperationException("Недоступна скорость диска");
        return result.Value / (1024 * 1024);
    }

    private static void Check(uint status)
    {
        if (status != 0)
            throw new InvalidOperationException($"Недоступен счётчик диска (PDH 0x{status:X8})");
    }

    public void Dispose()
    {
        if (query == IntPtr.Zero)
            return;
        PdhCloseQuery(query);
        query = IntPtr.Zero;
        counter = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CounterValue { public uint Status; public double Value; }

    [DllImport("pdh", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out CounterValue value);
    [DllImport("pdh")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
