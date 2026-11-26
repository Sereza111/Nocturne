using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Nocturne.Desktop.Platform;

/// <summary>Manage a private copy of the selected plan, with a recovery record written before creation.</summary>
public sealed class CoolingController : IDisposable
{
    private sealed record Lease(Guid Original, Guid Temporary);
    private readonly string journal = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nocturne", "cooling.json");
    private Lease? lease;
    private bool yieldedToUser;
    public bool IsActive => lease is not null && GetActive() == lease.Temporary;

    private static readonly Guid Processor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid Minimum = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid Maximum = new("bc5038f7-23e0-4960-96da-33abaf5935ec");

    public void Recover()
    {
        if (!File.Exists(journal)) return;
        var entry = JsonSerializer.Deserialize<Lease>(File.ReadAllText(journal));
        if (entry is null || entry.Temporary == Guid.Empty || entry.Original == Guid.Empty || entry.Original == entry.Temporary)
            throw new InvalidDataException("Повреждена запись восстановления схемы питания.");
        lease = entry;
        Restore();
    }

    public void SetEnabled(bool enabled)
    {
        if (!enabled)
        {
            yieldedToUser = false;
            Restore();
            return;
        }

        if (yieldedToUser) return;
        if (lease != null)
        {
            if (GetActive() == lease.Temporary) return;
            yieldedToUser = true;
            Restore();
            return;
        }
        if (File.Exists(journal)) Recover();
        var entry = new Lease(GetActive(), Guid.NewGuid());
        Save(entry);
        lease = entry;
        try
        {
            Duplicate(entry.Original, entry.Temporary);
            byte[] name = Encoding.Unicode.GetBytes("Nocturne · Охлаждение\0");
            Check(PowerWriteFriendlyName(IntPtr.Zero, entry.Temporary, IntPtr.Zero, IntPtr.Zero, name, (uint)name.Length));
            WriteProcessorLimit(entry.Temporary, Minimum, 5);
            WriteProcessorLimit(entry.Temporary, Maximum, 35);

            if (GetActive() != entry.Original)
            {
                yieldedToUser = true;
                Restore();
                return;
            }
            Check(PowerSetActiveScheme(IntPtr.Zero, entry.Temporary));
        }
        catch
        {
            Restore();
            throw;
        }
    }

    private void Save(Lease entry)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        string temporaryPath = journal + ".new";
        using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, entry);
            stream.Flush(true);
        }
        File.Move(temporaryPath, journal, false);
    }

    private void Restore()
    {
        if (lease is not { } entry) return;
        if (GetActive() == entry.Temporary)
            Check(PowerSetActiveScheme(IntPtr.Zero, entry.Original));
        uint result = PowerDeleteScheme(IntPtr.Zero, entry.Temporary);
        // File/path not found also occurs if the process died before duplication.
        if (result is not (0 or 2 or 3)) Check(result);
        File.Delete(journal);
        lease = null;
    }

    public void Dispose() => Restore();

    private static Guid GetActive()
    {
        Check(PowerGetActiveScheme(IntPtr.Zero, out IntPtr pointer));
        try { return Marshal.PtrToStructure<Guid>(pointer); }
        finally { LocalFree(pointer); }
    }

    private static void Duplicate(Guid source, Guid destination)
    {
        IntPtr allocated = Marshal.AllocHGlobal(Marshal.SizeOf<Guid>());
        try
        {
            Marshal.StructureToPtr(destination, allocated, false);
            var pointer = allocated;
            Check(PowerDuplicateScheme(IntPtr.Zero, source, ref pointer));
        }
        finally { Marshal.FreeHGlobal(allocated); }
    }

    private static void WriteProcessorLimit(Guid scheme, Guid setting, uint percent)
    {
        Check(PowerWriteACValueIndex(IntPtr.Zero, scheme, Processor, setting, percent));
        Check(PowerWriteDCValueIndex(IntPtr.Zero, scheme, Processor, setting, percent));
    }

    private static void Check(uint result)
    {
        if (result != 0) throw new Win32Exception((int)result);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr pointer);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(IntPtr root, in Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerDuplicateScheme(IntPtr root, in Guid scheme, ref IntPtr destination);
    [DllImport("powrprof.dll")] private static extern uint PowerDeleteScheme(IntPtr root, in Guid scheme);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteFriendlyName(IntPtr root, in Guid scheme, IntPtr subgroup, IntPtr setting, byte[] name, uint size);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteACValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);
    [DllImport("powrprof.dll")] private static extern uint PowerWriteDCValueIndex(IntPtr root, in Guid scheme, in Guid subgroup, in Guid setting, uint value);
}
