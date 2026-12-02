using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Astrspire.Core;

namespace Astrspire.Serial;

public partial class MainWindow
{
    private byte[] InputPayload() => CommandPayload(CurrentCommand(""));
    private SavedCommand CurrentCommand(string title) => new(Guid.NewGuid(), title, Input.Text,
        Format.SelectedItem as string ?? "UTF-8", Ending.SelectedItem as string ?? "无");
    private static byte[] CommandPayload(SavedCommand command) => ByteCodec.Payload(command.Text,
        WorkOptions.ParseFormat(command.Format), WorkOptions.ParseEnding(command.Ending));

    private async void SendInput(object sender, RoutedEventArgs e) => await SendCommandAsync(CurrentCommand(""));

    private async Task SendCommandAsync(SavedCommand command)
    {
        if (link is not { } session) { ShowNotice("请先连接串口。"); return; }
        try
        {
            byte[] bytes = CommandPayload(command);
            await SubmitAsync(session, bytes, Slow.IsChecked == true, command);
        }
        catch (FormatException error) { ShowNotice(error.Message); }
    }

    private Task SubmitAsync(LinkSession session, byte[] bytes, bool slow, SavedCommand? command)
    {
        if (link != session || session.Operation is not null) return Task.CompletedTask;
        var token = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token);
        session.Operation = token;
        var operation = SendAsync(session, bytes, slow, token, command);
        session.Send = operation;
        UpdateButtons();
        return operation;
    }

    private async Task SendAsync(LinkSession session, byte[] bytes, bool slow, CancellationTokenSource token, SavedCommand? command)
    {
        try
        {
            var result = await session.Sender.SendAsync(session.Transport, bytes, slow,
                chunk =>
                {
                    if (!capture.Ingest(chunk, Direction.TX)) token.Cancel();
                }, token.Token);
            await capture.FinishTextAsync(Direction.TX);
            if (link != session) return;
            string label = result.Status switch
            {
                SendStatus.Completed => "发送已提交",
                SendStatus.Timeout => "发送超时",
                SendStatus.Failed => "发送失败",
                SendStatus.Canceled => "发送已取消",
                _ => "发送忙，已跳过"
            };
            SendState.Text = $"{label}   请求 {result.Requested:N0} B / 驱动接受 {result.Accepted:N0} B / 未提交 {result.NotSubmitted:N0} B";
            if (result.Error is { } message) ShowNotice(message);
            if (result.Accepted == bytes.Length && command is not null) AddHistory(command);
            if (result.Status is SendStatus.Failed or SendStatus.Timeout) session.Repeat?.Cancel();
        }
        finally
        {
            if (session.Operation == token) session.Operation = null;
            token.Dispose();
            UpdateButtons();
        }
    }

    private void AddHistory(SavedCommand command)
    {
        string label = command.Title.Length == 0 ? command.Text.ReplaceLineEndings(" ").Trim() : command.Title;
        if (label.Length == 0) label = command.Ending;
        if (label.Length > 55) label = label[..55];
        var history = settings.History.Where(x => (x.Text, x.Format, x.Ending) !=
            (command.Text, command.Format, command.Ending)).Prepend(command with { Title = label }).Take(20).ToList();
        settings = settings with { History = history };
        Persist();
    }

    private async void ToggleRepeat(object sender, RoutedEventArgs e)
    {
        if (link is not { } session) return;
        if (session.Repeat is not null) { await StopSendingAsync(session); return; }
        try
        {
            byte[] bytes = InputPayload();
            bool slow = Slow.IsChecked == true;
            int interval = ParseInt(RepeatMs.Text, 20, Sender.MaxIntervalMs, "定时间隔");
            int minimum = Sender.MinimumIntervalMs(bytes.Length, session.Options, slow);
            if (interval < minimum)
                throw new FormatException(minimum > Sender.MaxIntervalMs
                    ? "此帧的最短间隔超过 1 小时，请缩短内容或调整串口参数。"
                    : $"当前数据与串口参数的定时下限为 {minimum:N0} ms。");
            var token = CancellationTokenSource.CreateLinkedTokenSource(session.Stop.Token);
            session.Repeat = token;
            session.Repeating = RepeatAsync(session, bytes, slow, interval, token);
            settings = settings with { Current = settings.Current with { RepeatMs = interval } };
            UpdateButtons();
        }
        catch (FormatException error) { ShowNotice(error.Message); }
    }

    private async Task RepeatAsync(LinkSession session, byte[] bytes, bool slow, int interval, CancellationTokenSource token)
    {
        try
        {
            var schedule = new RepeatSchedule(elapsed.ElapsedMilliseconds, interval);
            while (!token.IsCancellationRequested && link == session)
            {
                await Task.Delay((int)Math.Clamp(schedule.Due - elapsed.ElapsedMilliseconds, 1, interval), token.Token);
                if (link == session && schedule.TrySend(elapsed.ElapsedMilliseconds, session.Operation is not null))
                    _ = SubmitAsync(session, bytes, slow, null);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            if (session.Repeat == token) session.Repeat = null;
            token.Dispose();
            UpdateButtons();
        }
    }

    private static async Task StopSendingAsync(LinkSession session)
    {
        session.Repeat?.Cancel();
        session.Operation?.Cancel();
        await session.Repeating;
        await session.Send;
    }

    private async void CancelSend(object sender, RoutedEventArgs e)
    {
        if (link is { } session) await StopSendingAsync(session);
    }

    private record DisplayRow(LogRow Row, string Time, string Direction, string Body);

    private void DrawTerminal()
    {
        string query = Search.Text;
        int direction = DirectionFilter.SelectedIndex;
        bool hex = HexDisplay.IsChecked == true;
        bool times = Timestamps.IsChecked == true;
        var display = visibleRows.Where(row =>
            (direction < 1 || (int)row.Direction == direction - 1) &&
            (query.Length == 0 || row.Text.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Hex.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .Select(row => new DisplayRow(row,
                times ? row.Time.LocalDateTime.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) : "",
                row.Direction.ToString(), hex ? row.Hex : row.Text.Replace("\0", "␀"))).ToArray();
        long? selected = (Terminal.SelectedItem as DisplayRow)?.Row.Id;
        Terminal.ItemsSource = display;
        if (selected is long id) Terminal.SelectedItem = display.FirstOrDefault(item => item.Row.Id == id);
        if (display.Length > 0 && AutoScroll.IsChecked == true) Terminal.ScrollIntoView(display[^1]);
    }

    private void FilterChanged(object sender, RoutedEventArgs e) { if (ready) DrawTerminal(); }
    private void TerminalOptionsChanged(object sender, RoutedEventArgs e) => DrawTerminal();
    private void PauseLog(object sender, RoutedEventArgs e)
    {
        pausedLog = !pausedLog;
        PauseLogButton.Content = pausedLog ? "恢复显示" : "暂停显示";
        if (!pausedLog && latest is { } state) { visibleRows = state.Rows; DrawTerminal(); }
    }

    private async void ClearLog(object sender, RoutedEventArgs e)
    {
        await capture.ClearAsync();
        visibleRows = [];
        DrawTerminal();
    }

    private void InspectBytes(object sender, MouseButtonEventArgs e)
    {
        if (Terminal.SelectedItem is not DisplayRow item) return;
        var bytes = item.Row.Bytes;
        ushort crc = 0xffff;
        byte xor = 0;
        byte sum = 0;
        foreach (byte value in bytes)
        {
            xor ^= value;
            sum += value;
            crc ^= value;
            for (int bit = 0; bit < 8; bit++) crc = (ushort)((crc >> 1) ^ ((crc & 1) == 1 ? 0xa001 : 0));
        }
        var dialog = NewDialog("字节详情", 630, 400);
        dialog.Content = new TextBox
        {
            Margin = new(12), TextWrapping = TextWrapping.Wrap, IsReadOnly = true,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top,
            Text = $"{item.Row.Timestamp}  {item.Row.Direction}  {bytes.Length} B\n" +
                $"XOR {xor:X2}   SUM8 {sum:X2}   CRC16 Modbus {crc:X4}\n\n{item.Row.Hex}\n\n{item.Row.Text.Replace("\0", "␀")}"
        };
        dialog.ShowDialog();
    }

    private async Task NewSegmentAsync()
    {
        waveEnd = cursorA = cursorB = null;
        pausedWave = false;
        if (PauseWaveButton is not null) PauseWaveButton.Content = "暂停";
        demoAt = elapsed.ElapsedMilliseconds;
        demoRemainder = 0;
        await capture.BeginSegmentAsync(Enum.Parse<WireProtocol>(settings.Current.Mode),
            settings.Current.SampleMs / 1000, (DemoSignal)Math.Max(0, Signal.SelectedIndex));
    }

    private async void WaveSourceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || applyingProfile || Mode.SelectedItem is not string mode) return;
        settings = settings with { Current = settings.Current with { Mode = mode } };
        await NewSegmentAsync();
    }

    private async void ApplySampleRate(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ready || exiting) return;
        try
        {
            double value = ParseNumber(SampleMs.Text, 0.001, 60_000, "采样间隔");
            if (value == settings.Current.SampleMs) return;
            settings = settings with { Current = settings.Current with { SampleMs = value } };
            await NewSegmentAsync();
        }
        catch (FormatException error) { ShowNotice(error.Message); }
    }

    private void ApplyViewDuration(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!ready || exiting) return;
        try
        {
            double seconds = ParseNumber(WindowSeconds.Text, 0.05, 3600, "时间窗口");
            settings = settings with { Current = settings.Current with { WindowSeconds = seconds } };
        }
        catch (FormatException error) { ShowNotice(error.Message); }
    }

    private void ChangeView(double end, double duration)
    {
        waveEnd = end;
        settings = settings with { Current = settings.Current with { WindowSeconds = duration } };
        WindowSeconds.Text = Number(duration);
    }

    private void OnCursor(double time) { if (currentCursor == 0) cursorA = time; else cursorB = time; }
    private void ToggleCursor(object sender, RoutedEventArgs e)
    {
        currentCursor = 1 - currentCursor;
        CursorButton.Content = currentCursor == 0 ? "游标 A" : "游标 B";
    }
    private void ClearCursors(object sender, RoutedEventArgs e) => cursorA = cursorB = null;
    private async void ClearWave(object sender, RoutedEventArgs e) => await NewSegmentAsync();
    private async void FollowWave(object sender, RoutedEventArgs e)
    {
        waveEnd = null;
        pausedWave = false;
        PauseWaveButton.Content = "暂停";
        await capture.FreezeAsync(false);
    }
    private async void PauseWave(object sender, RoutedEventArgs e)
    {
        pausedWave = !pausedWave;
        PauseWaveButton.Content = pausedWave ? "继续" : "暂停";
        if (!pausedWave) waveEnd = null;
        await capture.FreezeAsync(pausedWave);
    }

    private async void ToggleRecording(object sender, RoutedEventArgs e)
    {
        if (!recording && link is null && Signal.SelectedIndex == 0)
        {
            ShowNotice("请先连接串口，或在波形页选择内置信号。");
            return;
        }
        RecordButton.IsEnabled = false;
        try
        {
            if (recording) await capture.StopAsync();
            else { shownCaptureError = null; await capture.StartAsync(link?.Device.Port); }
            await UpdateDisplayAsync();
        }
        finally { RecordButton.IsEnabled = true; }
    }

    private async void OnKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            await SendCommandAsync(CurrentCommand(""));
        }
        else if (e.Key == Key.Escape && link is { } session && (session.Operation is not null || session.Repeat is not null))
        {
            e.Handled = true;
            await StopSendingAsync(session);
        }
        else if (e.Key == Key.L && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            e.Handled = true;
            SetTab(false);
            Search.Focus();
        }
    }

    private async void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (closeAccepted) return;
        e.Cancel = true;
        if (exiting) return;
        if ((recording || link is not null || transition || exports > 0) &&
            MessageBox.Show(this, "当前有连接、记录或导出任务。要结束任务并退出吗？", "退出 Astrspire Serial",
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        exiting = true;
        tick.Stop();
        try
        {
            await DisconnectAsync();
            while (ticking || exports > 0) await Task.Delay(25);
            await capture.DisposeAsync();
            try { settings = settings with { Current = ReadOptions() }; }
            catch (FormatException error) { ShowNotice(error.Message); }
            Persist();
            await settingsWrite;
        }
        finally
        {
            windowSource?.RemoveHook(DeviceChange);
            closeAccepted = true;
            _ = Dispatcher.BeginInvoke((Action)Application.Current.Shutdown);
        }
    }
}
