using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SuperlightWidget.Services;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using ColorConverter = System.Windows.Media.ColorConverter;
using Forms = System.Windows.Forms;
using Point = System.Windows.Point;

namespace SuperlightWidget;

public partial class MainWindow : Window
{
    private readonly LogitechHidppService _hid = new();
    private readonly MouseInputTelemetryService _mouse = new();
    private readonly DispatcherTimer _timer;
    private readonly Queue<double> _hzHistory = new();

    private Forms.NotifyIcon? _trayIcon;
    private int _tickCount;
    private int _currentDpi = 800;
    private int _currentTargetHz = 1000;
    private bool _hidPollInFlight;
    private bool _hidControlInFlight;
    private bool _isClosing;
    private bool _isUpdatingUi;
    private bool _isCompact;

    public MainWindow()
    {
        InitializeComponent();
        SetupTrayIcon();
        SwitchTab(0);

        for (int i = 0; i < 40; i++) _hzHistory.Enqueue(0);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += Timer_Tick;
        _timer.Start();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            _mouse.Attach(hwnd);
        };

        Loaded += async (_, _) =>
        {
            LoadWindowsPointerSettings();
            await PollHidAsync();
        };

        Closing += (_, _) =>
        {
            _isClosing = true;
            _timer.Stop();
            _trayIcon?.Dispose();
            _mouse.Dispose();
            _hid.Dispose();
        };
    }

    private void SetupTrayIcon()
    {
        _trayIcon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.SystemIcons.Application,
            Text = "Pro X Superlight Widget",
            Visible = true
        };
        _trayIcon.DoubleClick += (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        };

        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Show Widget", null, (_, _) =>
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        });
        menu.Items.Add("Exit", null, (_, _) => Close());
        _trayIcon.ContextMenuStrip = menu;
    }

    private void LoadWindowsPointerSettings()
    {
        _isUpdatingUi = true;
        try
        {
            int speed = MouseInputTelemetryService.GetPointerSpeed();
            PtrSpeedSlider.Value = speed;
            PtrSpeedText.Text = speed.ToString();
            AccelCheckBox.IsChecked = MouseInputTelemetryService.GetMouseAcceleration();
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private async void Timer_Tick(object? sender, EventArgs e)
    {
        if (_isClosing) return;
        UpdateMouseTelemetry();

        _tickCount++;
        if (_tickCount % 15 == 0 && !_hidPollInFlight)
        {
            await PollHidAsync();
        }
    }

    private async Task PollHidAsync()
    {
        if (_hidPollInFlight || _isClosing) return;
        _hidPollInFlight = true;
        try
        {
            var status = await Task.Run(() => _hid.ReadStatus());
            if (!_isClosing) ApplyHidStatus(status);
        }
        finally
        {
            _hidPollInFlight = false;
        }
    }

    private void UpdateMouseTelemetry()
    {
        var m = _mouse.Sample(_currentDpi);

        LiveHzText.Text = $"{m.LiveHz} Hz";
        TargetHzText.Text = $"{_currentTargetHz}Hz";
        ThroughputText.Text = $"Input: {m.ThroughputBytesPerSec:0} B/s · {m.InchesPerSec:0.0} IPS";

        PeakHzText.Text = $"Peak: {m.PeakHz} Hz";
        HzBar.Maximum = Math.Max(125, _currentTargetHz);
        HzBar.Value = Math.Min(m.LiveHz, HzBar.Maximum);

        IpsText.Text = $"Speed: {m.InchesPerSec:0.00} IPS";
        CpsText.Text = $"Counts/sec: {m.CountsPerSec:0}";
        DistText.Text = $"Distance: {m.TotalDistanceMeters:0.00} m";
        TotalReportsText.Text = $"Reports: {m.TotalReports:N0}";
        ClicksText.Text = $"Clicks: {m.TotalClicks:N0}";
        ScrollsText.Text = $"Scrolls: {m.TotalScrolls:N0}";

        _hzHistory.Enqueue(m.LiveHz);
        while (_hzHistory.Count > 40) _hzHistory.Dequeue();
        RenderSparkline(Math.Max(125, _currentTargetHz));
    }

    private void RenderSparkline(double maxScale)
    {
        double w = SparklineCanvas.ActualWidth > 10 ? SparklineCanvas.ActualWidth : 120;
        double h = SparklineCanvas.ActualHeight > 4 ? SparklineCanvas.ActualHeight : 22;
        var pts = new PointCollection();
        int count = _hzHistory.Count;
        int idx = 0;
        foreach (double val in _hzHistory)
        {
            double x = count > 1 ? (idx * w / (count - 1)) : w;
            double norm = Math.Clamp(val / maxScale, 0, 1);
            double y = h - 2 - (norm * (h - 4));
            pts.Add(new Point(x, y));
            idx++;
        }
        Sparkline.Points = pts;
    }

    private void ApplyHidStatus(SuperlightStatus s)
    {
        _currentDpi = s.CurrentDpi > 0 ? s.CurrentDpi : _currentDpi;
        _currentTargetHz = s.PollingRateHz > 0 ? s.PollingRateHz : _currentTargetHz;

        PortInfoText.Text = $"USB: {s.UsbLocationInfo}  ·  {_currentDpi} DPI · {_currentTargetHz} Hz";
        RawBatText.Text = s.RawBatteryHex;
        RawDpiText.Text = s.RawDpiHex;
        RawRateText.Text = s.RawRateHex;
        HidPathText.Text = string.IsNullOrEmpty(s.DevicePath) ? "--" : s.DevicePath;

        RttRangeText.Text = $"Min/Avg/Max RTT: {s.RttMinMs:0.00} / {s.RttAvgMs:0.00} / {s.RttMaxMs:0.00} ms";
        PacketsText.Text = $"HID++ Pkts Tx/Rx/Drop: {s.PacketsSent} / {s.PacketsReceived} / {s.PacketsDropped}";
        HidBpsText.Text = $"HID++ Bandwidth: {s.HidThroughputBytesPerSec:0} B/s";

        if (!s.ReceiverConnected)
        {
            SetBadge("NO RECEIVER", "#EF4444", "#3B1818");
            BatteryPercentText.Text = "--%";
            BatteryBar.Value = 0;
            BatteryStateText.Text = "No LIGHTSPEED dongle";
            BatteryEstText.Text = "Est: --";
            LinkQualityText.Text = "0%";
            RttText.Text = "RTT: -- ms";
            JitterText.Text = "Jitter: -- ms";
            UpdateSignalBars(0);
            if (_trayIcon is not null) _trayIcon.Text = "Superlight: Receiver Missing";
            return;
        }

        if (!s.MouseOnline)
        {
            SetBadge("SLEEP / IDLE", "#F59E0B", "#3B2D14");
            BatteryPercentText.Text = s.BatteryPercent > 0 ? $"{s.BatteryPercent}%" : "--%";
            BatteryBar.Value = s.BatteryPercent;
            BatteryStateText.Text = s.ChargingState;
            BatteryEstText.Text = s.BatteryPercent > 0 ? $"Last: ~{s.EstimatedHoursRemaining:0.#}h" : "Wake mouse";
            LinkQualityText.Text = "Standby";
            RttText.Text = "RTT: -- ms";
            JitterText.Text = $"Jitter: {s.JitterMs:0.00} ms";
            UpdateSignalBars(1);
        }
        else
        {
            SetBadge("LIGHTSPEED", "#4ADE80", "#1D3326");
            BatteryPercentText.Text = $"{s.BatteryPercent}%";
            BatteryBar.Value = s.BatteryPercent;
            BatteryBar.Foreground = s.BatteryPercent switch
            {
                <= 20 => new SolidColorBrush(Color.FromRgb(239, 68, 68)),
                <= 45 => new SolidColorBrush(Color.FromRgb(245, 158, 11)),
                _ => new SolidColorBrush(Color.FromRgb(34, 197, 94))
            };
            BatteryStateText.Text = s.ChargingState;
            BatteryEstText.Text = s.IsCharging ? "Charging via USB" : $"Est: ~{s.EstimatedHoursRemaining:0.#}h left";

            LinkQualityText.Text = $"{s.LinkReliabilityPercent:0.#}%";
            RttText.Text = $"RTT: {s.RttMs:0.00} ms";
            JitterText.Text = $"Jitter: {s.JitterMs:0.00} ms";
            int bars = s.LinkReliabilityPercent >= 95 ? 4 : s.LinkReliabilityPercent >= 75 ? 3 : 2;
            UpdateSignalBars(bars);

            if (_trayIcon is not null)
                _trayIcon.Text = $"Superlight: {s.BatteryPercent}% · {_currentDpi} DPI · {_currentTargetHz} Hz";
        }

        _isUpdatingUi = true;
        try
        {
            if (!DpiSlider.IsMouseCaptureWithin)
            {
                DpiSlider.Value = _currentDpi;
                DpiValueText.Text = $"{_currentDpi} DPI";
            }
            HighlightRateButton(_currentTargetHz);
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SetBadge(string text, string fgHex, string bgHex)
    {
        StatusBadgeText.Text = text;
        var fg = (Color)ColorConverter.ConvertFromString(fgHex);
        var bg = (Color)ColorConverter.ConvertFromString(bgHex);
        StatusBadgeText.Foreground = new SolidColorBrush(fg);
        StatusDot.Fill = new SolidColorBrush(fg);
        StatusBadge.Background = new SolidColorBrush(bg);
    }

    private void UpdateSignalBars(int activeBars)
    {
        var active = new SolidColorBrush(Color.FromRgb(0, 184, 252));
        var dim = new SolidColorBrush(Color.FromRgb(42, 49, 66));
        SigBar1.Fill = activeBars >= 1 ? active : dim;
        SigBar2.Fill = activeBars >= 2 ? active : dim;
        SigBar3.Fill = activeBars >= 3 ? active : dim;
        SigBar4.Fill = activeBars >= 4 ? active : dim;
    }

    private void HighlightRateButton(int hz)
    {
        Button[] btns = [Rate125Btn, Rate250Btn, Rate500Btn, Rate1000Btn];
        int[] rates = [125, 250, 500, 1000];
        for (int i = 0; i < btns.Length; i++)
        {
            bool active = rates[i] == hz;
            btns[i].Background = active
                ? new SolidColorBrush(Color.FromRgb(0, 184, 252))
                : new SolidColorBrush(Color.FromRgb(34, 40, 54));
            btns[i].Foreground = active
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(214, 220, 232));
        }
    }

    private void SwitchTab(int tabIndex)
    {
        PanelTelemetry.Visibility = tabIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelControls.Visibility = tabIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelRaw.Visibility = tabIndex == 2 ? Visibility.Visible : Visibility.Collapsed;

        Button[] tabs = [TabTelemetryBtn, TabControlsBtn, TabRawBtn];
        for (int i = 0; i < tabs.Length; i++)
        {
            bool active = i == tabIndex;
            tabs[i].Background = active
                ? new SolidColorBrush(Color.FromRgb(0, 184, 252))
                : new SolidColorBrush(Color.FromRgb(34, 40, 54));
            tabs[i].Foreground = active
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(214, 220, 232));
        }
    }

    private void TabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && int.TryParse(btn.Tag?.ToString(), out int idx)) SwitchTab(idx);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        Topmost = !Topmost;
        PinButton.Foreground = Topmost
            ? new SolidColorBrush(Color.FromRgb(0, 184, 252))
            : new SolidColorBrush(Color.FromRgb(142, 152, 176));
    }

    private void CompactButton_Click(object sender, RoutedEventArgs e)
    {
        _isCompact = !_isCompact;
        ExpandedBody.Visibility = _isCompact ? Visibility.Collapsed : Visibility.Visible;
        CompactButton.Content = _isCompact ? "▸" : "▾";
    }

    private void TrayButton_Click(object sender, RoutedEventArgs e) => Hide();
    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void DpiSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || DpiValueText is null) return;
        DpiValueText.Text = $"{(int)Math.Round(e.NewValue)} DPI";
    }

    private async void DpiPreset_Click(object sender, RoutedEventArgs e)
    {
        if (_hidControlInFlight || sender is not Button btn ||
            !int.TryParse(btn.Tag?.ToString(), out int dpi)) return;

        _hidControlInFlight = true;
        try
        {
            DpiSlider.Value = dpi;
            DpiValueText.Text = $"{dpi} DPI";
            await Task.Run(() => _hid.SetDpi(dpi));
            await PollHidAsync();
        }
        finally
        {
            _hidControlInFlight = false;
        }
    }

    private async void ApplyDpi_Click(object sender, RoutedEventArgs e)
    {
        if (_hidControlInFlight) return;
        _hidControlInFlight = true;
        try
        {
            int dpi = (int)Math.Round(DpiSlider.Value);
            await Task.Run(() => _hid.SetDpi(dpi));
            await PollHidAsync();
        }
        finally
        {
            _hidControlInFlight = false;
        }
    }

    private async void RateBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_hidControlInFlight || sender is not Button btn ||
            !int.TryParse(btn.Tag?.ToString(), out int hz)) return;

        _hidControlInFlight = true;
        try
        {
            HighlightRateButton(hz);
            await Task.Run(() => _hid.SetPollingRate(hz));
            await PollHidAsync();
        }
        finally
        {
            _hidControlInFlight = false;
        }
    }

    private void PtrSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || !IsLoaded || PtrSpeedText is null) return;
        int val = (int)Math.Round(e.NewValue);
        PtrSpeedText.Text = val.ToString();
        MouseInputTelemetryService.SetPointerSpeed(val);
    }

    private void AccelCheckBox_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || !IsLoaded) return;
        MouseInputTelemetryService.SetMouseAcceleration(AccelCheckBox.IsChecked == true);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || RootBorder is null || OpacityText is null) return;
        RootBorder.Opacity = e.NewValue;
        OpacityText.Text = $"{(int)Math.Round(e.NewValue * 100)}%";
    }
}
