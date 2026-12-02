using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using Astrspire.Core;
using Astrspire.Transport;

namespace Astrspire.Serial;

public partial class MainWindow : Window
{
    private static readonly string DataRoot = Environment.GetEnvironmentVariable("ASTRSPIRE_SERIAL_TEST_DATA") is { Length: > 0 } testDirectory
        ? Path.GetFullPath(testDirectory)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Astrspire Serial");
    private static readonly string CapturesRoot = Path.Combine(DataRoot, "Captures");
    private static readonly string SettingsPath = Path.Combine(DataRoot, "settings.json");
    private static readonly string[] Formats = ["UTF-8", "HEX"];
    private static readonly string[] Endings = ["无", "CR", "LF", "CRLF"];
    private readonly Capture capture = new(CapturesRoot);
    private readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly SemaphoreSlim linkGate = new(1, 1);
    private readonly Stopwatch elapsed = Stopwatch.StartNew();
    private LocalSettings settings = new();
    private SerialDevice[] devices = [];
    private LinkSession? link;
    private SerialDevice? reconnectTo;
    private HwndSource? windowSource;
    private bool refreshing, ready, ticking, transition, exiting, closeAccepted;
    private bool recording, pausedLog, pausedWave;
    private long nextScan;
    private long demoAt;
    private double demoRemainder;
    private double? waveEnd, cursorA, cursorB;
    private int currentCursor;
    private CaptureState? latest;
    private LogRow[] visibleRows = [];
    private int exports;
    private string? shownCaptureError;
    private Task settingsWrite = Task.CompletedTask;

    public MainWindow()
    {
        InitializeComponent();
        Mode.ItemsSource = Enum.GetNames<WireProtocol>();
        Signal.ItemsSource = new[] { "串口", "正弦波", "方波", "随机" };
        Format.ItemsSource = Formats;
        Ending.ItemsSource = Endings;
        Signal.SelectedIndex = 0;
        Plot.CursorPlaced += OnCursor;
        Plot.ViewChanged += ChangeView;
        tick.Tick += OnTick;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (ready) return;
        try { settings = await Task.Run(() => Configuration.Load(SettingsPath)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { ShowNotice(error.Message); }
        if (exiting) return;
        ApplyOptions(settings.Current);
        SetTab(false);
        windowSource = PresentationSource.FromVisual(this) as HwndSource;
        windowSource?.AddHook(DeviceChange);
        StyleCaption(this);
        ready = true;
        await NewSegmentAsync();
        await RefreshAsync();
        if (!exiting) tick.Start();
    }

    private static void StyleCaption(Window window)
    {
        nint handle = new WindowInteropHelper(window).Handle;
        int dark = 1;
        int caption = 0x4B2A36;
        DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(handle, 35, ref caption, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, uint attribute, ref int value, int size);

    private IntPtr DeviceChange(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == 0x0219) nextScan = 0;
        return IntPtr.Zero;
    }

    private void ApplyOptions(WorkOptions value)
    {
        settings = settings with { Current = value };
        Baud.Text = Number(value.Serial.Baud);
        HexDisplay.IsChecked = value.HexLog;
        Timestamps.IsChecked = value.Timestamps;
        AutoScroll.IsChecked = value.Scroll;
        Mode.SelectedItem = value.Mode;
        SampleMs.Text = Number(value.SampleMs);
        WindowSeconds.Text = Number(value.WindowSeconds);
        Format.SelectedItem = WorkOptions.ParseFormat(value.Format) == SendFormat.Hex ? "HEX" : "UTF-8";
        Ending.SelectedItem = value.Ending == "None" ? "无" : value.Ending;
        Slow.IsChecked = value.Slow;
        RepeatMs.Text = Number(value.RepeatMs);
    }

    private WorkOptions ReadOptions()
    {
        var current = settings.Current;
        return current with
        {
            Serial = current.Serial with { Baud = ParseInt(Baud.Text, 50, 12_000_000, "波特率") },
            HexLog = HexDisplay.IsChecked == true,
            Timestamps = Timestamps.IsChecked == true,
            Scroll = AutoScroll.IsChecked == true,
            Mode = Mode.SelectedItem as string ?? current.Mode,
            SampleMs = ParseNumber(SampleMs.Text, 0.001, 60_000, "采样间隔"),
            WindowSeconds = ParseNumber(WindowSeconds.Text, 0.05, 3600, "时间窗口"),
            Format = Format.SelectedItem as string ?? "UTF-8",
            Ending = Ending.SelectedItem as string ?? "无",
            Slow = Slow.IsChecked == true,
            RepeatMs = ParseInt(RepeatMs.Text, 20, Sender.MaxIntervalMs, "定时间隔")
        };
    }

    private void Persist() => settingsWrite = PersistAsync(settingsWrite, settings);

    private async Task PersistAsync(Task previous, LocalSettings snapshot)
    {
        await previous;
        try { await Task.Run(() => Configuration.Save(SettingsPath, snapshot)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowNotice(error.Message); }
    }

    private static string Number<T>(T value) where T : IFormattable =>
        value.ToString(null, CultureInfo.InvariantCulture);

    private static int ParseInt(string text, int min, int max, string label)
    {
        if (int.TryParse(text, CultureInfo.InvariantCulture, out int value) && value >= min && value <= max) return value;
        throw new FormatException($"{label}须为 {min} 至 {max} 的整数。");
    }

    private static double ParseNumber(string text, double min, double max, string label)
    {
        if ((double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ||
            double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out value)) &&
            double.IsFinite(value) && value >= min && value <= max) return value;
        throw new FormatException($"{label}须在 {Number(min)} 至 {Number(max)} 之间。");
    }

    private void ShowNotice(string message)
    {
        Notice.Text = message;
        Notice.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowTerminal(object sender, RoutedEventArgs e) => SetTab(false);
    private void ShowWave(object sender, RoutedEventArgs e) => SetTab(true);
    private bool IsWave => WavePanel.Visibility == Visibility.Visible;
    private void SetTab(bool wave)
    {
        TerminalPanel.Visibility = wave ? Visibility.Collapsed : Visibility.Visible;
        WavePanel.Visibility = wave ? Visibility.Visible : Visibility.Collapsed;
        TerminalButton.BorderBrush = (System.Windows.Media.Brush)FindResource(wave ? "Border" : "Accent");
        WaveButton.BorderBrush = (System.Windows.Media.Brush)FindResource(wave ? "Accent" : "Border");
        if (!wave) DrawTerminal();
    }

    private async void OnTick(object? sender, EventArgs e)
    {
        if (ticking || exiting) return;
        ticking = true;
        try
        {
            long now = elapsed.ElapsedMilliseconds;
            if (now >= nextScan) await RefreshAsync();
            if (exiting) return;
            double delta = now - demoAt;
            demoAt = now;
            if (Signal.SelectedIndex > 0)
            {
                double wanted = demoRemainder + Math.Max(0, delta) / settings.Current.SampleMs;
                int count = (int)Math.Min(wanted, 2000);
                demoRemainder = wanted - Math.Floor(wanted);
                if (count > 0) await capture.GenerateAsync(count, (DemoSignal)Signal.SelectedIndex);
            }
            await UpdateDisplayAsync();
        }
        finally { ticking = false; }
    }

    private async Task UpdateDisplayAsync()
    {
        var state = await capture.SnapshotAsync(IsWave, settings.Current.WindowSeconds, waveEnd,
            (int)Plot.ActualWidth, cursorA, cursorB);
        if (exiting) return;
        var former = latest;
        latest = state;
        recording = state.Recording;
        RecordButton.Content = recording ? "停止记录" : "开始记录";
        Counters.Text = $"RX {state.Received:N0} B   TX {state.Sent:N0} B   无效帧 {state.Invalid:N0}";
        if (state.Error is { } error && shownCaptureError != error)
        {
            shownCaptureError = error;
            ShowNotice(error);
        }
        if (state.Dropped > 0 && link is { } current) await LinkLostAsync(current, $"采集积压超过 8 MiB，已停止连接。未处理 {state.Dropped:N0} B。");
        if (!pausedLog && (former is null || Changed(former.Rows, state.Rows)))
        {
            visibleRows = state.Rows;
            if (!IsWave) DrawTerminal();
        }
        if (state.Wave is { } wave)
        {
            var options = settings.Current;
            Plot.Update(wave, options.Channels, options.AutoY, options.YMin, options.YMax, cursorA, cursorB);
            string a = wave.Cursors[0] is { } av ? $"   A {av.Time:0.######} s  {CursorValues(av)}" : "";
            string b = wave.Cursors[1] is { } bv ? $"   B {bv.Time:0.######} s  {CursorValues(bv)}" : "";
            string diff = wave.Cursors[0] is { } left && wave.Cursors[1] is { } right
                ? $"   Δt {right.Time - left.Time:0.######} s" : "";
            WaveStats.Text = $"采样 {wave.Count:N0}{a}{b}{diff}";
        }
    }

    private string CursorValues(Sample value) => string.Join("  ", value.Values
        .Select((sample, index) => (sample, channel: settings.Current.Channels[index]))
        .Where(x => x.channel.Shown)
        .Select(x => $"{x.channel.Name} {x.sample:G5}{x.channel.Unit}"));

    private static bool Changed(LogRow[] left, LogRow[] right) => left.Length != right.Length ||
        (left.Length > 0 && left[^1].Id != right[^1].Id);

    private async void RefreshPortList(object sender, RoutedEventArgs e) => await RefreshAsync();
    private async Task RefreshAsync()
    {
        if (refreshing || exiting) return;
        refreshing = true;
        nextScan = elapsed.ElapsedMilliseconds + 1000;
        try
        {
            var available = await Task.Run(WinSerial.Devices);
            if (exiting) return;
            if (!devices.SequenceEqual(available))
            {
                var selected = Ports.SelectedItem as SerialDevice;
                devices = available;
                Ports.ItemsSource = available;
                Ports.SelectedItem = available.FirstOrDefault(device => selected is not null && device == selected)
                    ?? available.FirstOrDefault(device => device.Port == settings.Port &&
                        (settings.DeviceIdentity is null || device.Identity == settings.DeviceIdentity))
                    ?? (available.Length == 1 ? available[0] : null);
            }
            if (link is { } current && !available.Any(device => device.Port == current.Device.Port &&
                (current.Device.Identity is null || device.Identity == current.Device.Identity)))
                await LinkLostAsync(current, $"{current.Device.Port} 已移除。");
            if (link is null && reconnectTo?.Identity is { } identity && !transition &&
                settings.Current.Reconnect)
            {
                var matches = available.Where(device => device.Identity == identity).ToArray();
                if (matches.Length == 1) await ConnectAsync(matches[0], settings.Current.Serial, true);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ShowNotice(error.Message);
        }
        finally { refreshing = false; }
    }

    private void PortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || refreshing || Ports.SelectedItem is not SerialDevice port) return;
        reconnectTo = null;
        settings = settings with { Port = port.Port, DeviceIdentity = port.Identity };
        UpdateButtons();
    }

    private async void ToggleConnection(object sender, RoutedEventArgs e)
    {
        if (transition) return;
        if (link is not null || reconnectTo is not null)
        {
            if (link is { } active && (recording || active.Operation is not null || active.Repeat is not null) &&
                MessageBox.Show(this, "断开会停止当前发送和记录。继续断开？", "断开串口",
                    MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            await DisconnectAsync();
            return;
        }
        if (Ports.SelectedItem is not SerialDevice port) { ShowNotice("请选择串口。"); return; }
        try
        {
            var serial = settings.Current.Serial with { Baud = ParseInt(Baud.Text, 50, 12_000_000, "波特率") };
            await ConnectAsync(port, serial, false);
        }
        catch (FormatException error) { ShowNotice(error.Message); }
    }

    private async Task ConnectAsync(SerialDevice device, SerialOptions options, bool automatic)
    {
        await linkGate.WaitAsync();
        try
        {
            if (link is not null || exiting) return;
            transition = true;
            UpdateButtons();
            var transport = await Task.Run(() => WinSerial.Open(device.Port, options));
            if (exiting) { await transport.DisposeAsync(); return; }
            var connected = new LinkSession(transport, device, options);
            try
            {
                await capture.AcknowledgeBacklogAsync();
                await capture.StopAsync();
                await NewSegmentAsync();
            }
            catch
            {
                await transport.DisposeAsync();
                connected.Stop.Dispose();
                throw;
            }
            link = connected;
            reconnectTo = null;
            settings = settings with { Port = device.Port, DeviceIdentity = device.Identity,
                Current = settings.Current with { Serial = options } };
            Ports.SelectedItem = device;
            connected.Reader = Task.Run(() => ReadAsync(connected));
            ShowNotice("");
            Persist();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!automatic || Notice.Text != error.Message) ShowNotice(error.Message);
        }
        finally
        {
            transition = false;
            UpdateButtons();
            linkGate.Release();
        }
    }

    private async Task ReadAsync(LinkSession session)
    {
        byte[] buffer = new byte[8192];
        try
        {
            while (!session.Stop.IsCancellationRequested)
            {
                int count = await session.Transport.ReadAsync(buffer, session.Stop.Token).ConfigureAwait(false);
                if (count == 0 || capture.Ingest(buffer.AsMemory(0, count), Direction.RX)) continue;
                _ = Dispatcher.BeginInvoke(async () =>
                {
                    var snapshot = await capture.SnapshotAsync();
                    await LinkLostAsync(session, $"采集积压超过 8 MiB，已停止连接。未处理 {snapshot.Dropped:N0} B。");
                });
                break;
            }
        }
        catch (OperationCanceledException) when (session.Stop.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or ObjectDisposedException)
        {
            _ = Dispatcher.BeginInvoke(async () => await LinkLostAsync(session, error.Message));
        }
    }

    private async Task LinkLostAsync(LinkSession session, string reason)
    {
        if (link != session || exiting) return;
        await DisconnectAsync(session, reason);
    }

    private async Task DisconnectAsync(LinkSession? lost = null, string? reason = null)
    {
        await linkGate.WaitAsync();
        try
        {
            if (lost is not null && link != lost) return;
            transition = true;
            var current = link;
            link = null;
            reconnectTo = lost?.Device.Identity is not null && settings.Current.Reconnect &&
                reason?.Contains("积压", StringComparison.Ordinal) != true ? lost.Device : null;
            UpdateButtons();
            if (current is not null)
            {
                current.Stop.Cancel();
                await StopSendingAsync(current);
                await current.Reader;
                await current.Transport.DisposeAsync();
                current.Stop.Dispose();
                await capture.FinishTextAsync(Direction.RX);
            }
            await capture.StopAsync();
            recording = false;
            if (reason is not null)
            {
                var state = await capture.SnapshotAsync();
                ShowNotice(state.Dropped > 0
                    ? $"采集积压超过 8 MiB，已停止连接。未处理 {state.Dropped:N0} B。"
                    : reason);
            }
        }
        finally
        {
            transition = false;
            UpdateButtons();
            linkGate.Release();
        }
    }

    private void UpdateButtons()
    {
        ConnectionButton.Content = transition ? "处理中…" : link is null ? reconnectTo is null ? "连接" : "停止重连" : "断开";
        ConnectionButton.IsEnabled = !transition && !exiting;
        ConnectionState.Text = link is { } current ? $"已连接  {current.Device.Port}"
            : transition ? "正在处理" : reconnectTo is not null ? "等待重连" : "未连接";
        Ports.IsEnabled = Baud.IsEnabled = link is null && !transition;
        SendButton.IsEnabled = link is not null && !link.Sender.IsSending && !exiting;
        RepeatButton.IsEnabled = link is not null && !exiting;
        RepeatButton.Content = link?.Repeat is not null ? "停止定时" : "定时发送";
        CancelButton.IsEnabled = link?.Operation is not null || link?.Repeat is not null;
    }

    private sealed class LinkSession(WinSerial transport, SerialDevice device, SerialOptions options)
    {
        public WinSerial Transport { get; } = transport;
        public SerialDevice Device { get; } = device;
        public SerialOptions Options { get; } = options;
        public CancellationTokenSource Stop { get; } = new();
        public Sender Sender { get; } = new();
        public Task Reader { get; set; } = Task.CompletedTask;
        public Task Send { get; set; } = Task.CompletedTask;
        public Task Repeating { get; set; } = Task.CompletedTask;
        public CancellationTokenSource? Operation { get; set; }
        public CancellationTokenSource? Repeat { get; set; }
    }
}
