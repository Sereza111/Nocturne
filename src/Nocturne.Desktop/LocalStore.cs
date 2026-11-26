using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Nocturne.Core;

namespace Nocturne.Desktop;

internal static class LocalStore
{
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Nocturne");
    private static readonly string Config = Path.Combine(Folder, "settings.json");
    private static readonly string History = Path.Combine(Folder, "journal.jsonl");
    internal sealed record Entry(DateTime When, string Message);

    public static IdleOptions Read()
    {
        if (!File.Exists(Config)) return new();
        var options = JsonSerializer.Deserialize<IdleOptions>(File.ReadAllText(Config)) ?? throw new InvalidDataException("Пустой файл настроек.");
        Validate(options);
        return options;
    }

    public static void Write(IdleOptions options)
    {
        Validate(options);
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Config + ".tmp", JsonSerializer.Serialize(options, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(Config + ".tmp", Config, true);
    }

    private static void Validate(IdleOptions o)
    {
        if (o.ScreenIdleMinutes is < 1 or > 1440 || o.SleepQuietMinutes is < 1 or > 1440 || o.CoolingQuietMinutes is < 1 or > 1440 ||
            o.DisplayOffQuietMinutes is < 1 or > 1440 ||
            !(o.CpuPercent > 0 && o.CpuPercent <= 100) || !(o.NetworkKiBPerSecond > 0 && double.IsFinite(o.NetworkKiBPerSecond)) ||
            !(o.DiskMiBPerSecond > 0 && double.IsFinite(o.DiskMiBPerSecond)))
            throw new InvalidDataException("Проверьте интервалы (1–1440 минут), загрузку ЦП (до 100 %) и положительные пороги передачи.");
    }

    public static IEnumerable<Entry> ReadHistory()
    {
        foreach (var path in new[] { History + ".1", History })
        {
            if (!File.Exists(path)) continue;
            foreach (var line in File.ReadLines(path).TakeLast(100))
            {
                Entry? entry;
                try { entry = JsonSerializer.Deserialize<Entry>(line); }
                catch (JsonException) { continue; }
                if (entry != null) yield return entry;
            }
        }
    }

    public static void Log(Entry entry)
    {
        Directory.CreateDirectory(Folder);
        if (File.Exists(History) && new FileInfo(History).Length > 128 * 1024)
            File.Move(History, History + ".1", true);
        File.AppendAllText(History, JsonSerializer.Serialize(entry) + Environment.NewLine);
    }
}
