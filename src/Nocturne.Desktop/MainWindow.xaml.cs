using System;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Nocturne.Core;

namespace Nocturne.Desktop;

public sealed record DashboardStatus
{
    public string Title { get; init; } = "Запуск наблюдения";
    public string Detail { get; init; } = "";
    public string InputIdle { get; init; } = "—";
    public string Network { get; init; } = "—";
    public string Disk { get; init; } = "—";
    public string Cpu { get; init; } = "—";
    public string Quiet { get; init; } = "—";
    public string Cooling { get; init; } = "";
    public bool Paused { get; init; }
}

public partial class MainWindow : Window
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");
    private readonly ObservableCollection<JournalRow> history = new();
    private bool applying;
    private bool editing;

    public event Action? PauseRequested;
    public event Action? ClockPreviewRequested;
    public event Action? HideRequested;
    public event Action<IdleOptions>? SettingsRequested;

    public MainWindow()
    {
        InitializeComponent();
        HistoryList.ItemsSource = history;
        foreach (var field in new[] { ScreenMinutes, DisplayOffMinutes, CoolingMinutes, SleepMinutes, NetworkThreshold, CpuThreshold, DiskThreshold })
            field.TextChanged += OnEdit;
        foreach (var toggle in new[] { ScreenCheck, DisplayOffCheck, CoolingCheck, SleepCheck, RespectAudioCheck, RespectFullscreenCheck })
        {
            toggle.Checked += OnEdit;
            toggle.Unchecked += OnEdit;
        }
        DateLabel.Text = DateTime.Now.ToString("d MMMM yyyy", Russian);
        SourceInitialized += (_, _) =>
        {
            int enabled = 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref enabled, sizeof(int));
        };
        DisplaySettings(new IdleOptions());
    }

    public void DisplaySettings(IdleOptions options)
    {
        applying = true;
        ScreenCheck.IsChecked = options.ScreenEnabled;
        DisplayOffCheck.IsChecked = options.DisplayOffEnabled;
        DisplayOffMinutes.Text = options.DisplayOffQuietMinutes.ToString(Russian);
        DisplayOffPlan.Text = DescribeDelay(options.DisplayOffEnabled, options.DisplayOffQuietMinutes);
        CoolingCheck.IsChecked = options.CoolingEnabled;
        SleepCheck.IsChecked = options.SleepEnabled;
        RespectAudioCheck.IsChecked = options.RespectAudio;
        RespectFullscreenCheck.IsChecked = options.RespectFullscreen;
        ScreenMinutes.Text = options.ScreenIdleMinutes.ToString(Russian);
        CoolingMinutes.Text = options.CoolingQuietMinutes.ToString(Russian);
        SleepMinutes.Text = options.SleepQuietMinutes.ToString(Russian);
        NetworkThreshold.Text = options.NetworkKiBPerSecond.ToString("G", Russian);
        CpuThreshold.Text = options.CpuPercent.ToString("G", Russian);
        DiskThreshold.Text = options.DiskMiBPerSecond.ToString("G", Russian);
        ClockPlan.Text = DescribeDelay(options.ScreenEnabled, options.ScreenIdleMinutes);
        CoolPlan.Text = DescribeDelay(options.CoolingEnabled, options.CoolingQuietMinutes);
        SleepPlan.Text = DescribeDelay(options.SleepEnabled, options.SleepQuietMinutes);
        SaveFeedback.Text = editing ? "Правила сохранены." : "";
        editing = false;
        applying = false;
    }

    private static string DescribeDelay(bool enabled, int minutes) => enabled ? $"Через {minutes} мин" : "Выключено";

    public void DisplayStatus(DashboardStatus status)
    {
        StatusTitle.Text = status.Title;
        StatusDetail.Text = status.Detail;
        InputIdleValue.Text = status.InputIdle;
        NetworkValue.Text = status.Network;
        CpuValue.Text = status.Cpu;
        DiskValue.Text = status.Disk;
        QuietValue.Text = $"Время покоя · {status.Quiet}";
        if (!string.IsNullOrWhiteSpace(status.Cooling))
            QuietValue.Text += $"     ·     Профиль охлаждения: {status.Cooling.ToLower(Russian)}";
        PauseButton.Content = status.Paused ? "Возобновить" : "Пауза";
        MonitorValue.Text = status.Paused ? "Автоматика приостановлена" : "Наблюдение включено";
        LiveDot.Fill = status.Paused ? Brushes.DimGray : Brushes.LightGray;
        var now = DateTime.Now;
        DateLabel.Text = now.ToString("d MMMM yyyy", Russian);
        UpdateValue.Text = "Обновлено в " + now.ToString("HH:mm:ss", Russian);
    }

    public void AddEntry(DateTime when, string message)
    {
        history.Insert(0, new JournalRow(when.ToString("dd.MM.yy  HH:mm:ss", Russian), message));
        if (history.Count > 200) history.RemoveAt(history.Count - 1);
        EmptyHistory.Visibility = Visibility.Collapsed;
    }

    private void OnEdit(object sender, RoutedEventArgs e)
    {
        if (applying) return;
        editing = true;
        SaveFeedback.Text = "Есть несохранённые изменения.";
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!Minutes(ScreenMinutes, out var screen) || !Minutes(DisplayOffMinutes, out var displayOff) || !Minutes(CoolingMinutes, out var cool) ||
            !Minutes(SleepMinutes, out var sleep))
        {
            SaveFeedback.Text = "Укажите целое число от 1 до 1440 минут.";
            return;
        }
        if (!Positive(NetworkThreshold, out var network) || !Positive(DiskThreshold, out var disk))
        {
            SaveFeedback.Text = "Сетевой и дисковый пороги должны быть больше нуля.";
            return;
        }
        if (!Positive(CpuThreshold, out var cpu) || cpu > 100)
        {
            SaveFeedback.Text = "Порог процессора должен быть больше 0 и не выше 100 %.";
            CpuThreshold.Focus();
            return;
        }
        SettingsRequested?.Invoke(new IdleOptions
        {
            ScreenEnabled = ScreenCheck.IsChecked == true,
            CoolingEnabled = CoolingCheck.IsChecked == true,
            SleepEnabled = SleepCheck.IsChecked == true,
            RespectAudio = RespectAudioCheck.IsChecked == true,
            RespectFullscreen = RespectFullscreenCheck.IsChecked == true,
            ScreenIdleMinutes = screen,
            DisplayOffEnabled = DisplayOffCheck.IsChecked == true,
            DisplayOffQuietMinutes = displayOff,
            CoolingQuietMinutes = cool,
            SleepQuietMinutes = sleep,
            NetworkKiBPerSecond = network,
            DiskMiBPerSecond = disk,
            CpuPercent = cpu
        });
    }

    private static bool Minutes(TextBox field, out int result)
    {
        if (int.TryParse(field.Text.Trim(), out result) && result is >= 1 and <= 1440) return true;
        field.Focus();
        field.SelectAll();
        return false;
    }

    private static bool Positive(TextBox field, out double result)
    {
        var normalized = field.Text.Trim().Replace(',', '.');
        if (double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out result)
            && double.IsFinite(result) && result > 0) return true;
        field.Focus();
        field.SelectAll();
        return false;
    }

    private void Navigate(object sender, RoutedEventArgs e)
    {
        if (OverviewPage is null) return;
        OverviewPage.Visibility = OverviewTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        RulesPage.Visibility = RulesTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = HistoryTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OpenRules_Click(object sender, RoutedEventArgs e) => RulesTab.IsChecked = true;
    private void Pause_Click(object sender, RoutedEventArgs e) => PauseRequested?.Invoke();
    private void Preview_Click(object sender, RoutedEventArgs e) => ClockPreviewRequested?.Invoke();
    private void Hide_Click(object sender, RoutedEventArgs e) => HideRequested?.Invoke();

    public sealed record JournalRow(string Timestamp, string Message);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
