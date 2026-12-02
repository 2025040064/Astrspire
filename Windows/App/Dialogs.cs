using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Astrspire.Core;
using Microsoft.Win32;

namespace Astrspire.Serial;

public partial class MainWindow
{
    private bool applyingProfile;

    private Window NewDialog(string title, double width, double height)
    {
        var window = new Window
        {
            Owner = this, Title = title, Width = width, Height = height, MinWidth = Math.Min(400, width),
            MinHeight = Math.Min(240, height), FontFamily = FontFamily, FontSize = FontSize, Icon = Icon,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = (Brush)FindResource("Surface"), Foreground = (Brush)FindResource("Text")
        };
        window.SourceInitialized += (_, _) => StyleCaption(window);
        return window;
    }

    private static Button AddButton(Panel panel, string title, RoutedEventHandler handler)
    {
        var button = new Button { Content = title };
        button.Click += handler;
        panel.Children.Add(button);
        return button;
    }

    private static TextBox TextField(string value, double width = 180) => new() { Text = value, Width = width };

    private static ComboBox SelectBox<T>(IEnumerable<T> values, T selected, double width = 130) =>
        new() { ItemsSource = values.ToArray(), SelectedItem = selected, Width = width };

    private static CheckBox Check(string text, bool value) => new() { Content = text, IsChecked = value };

    private static void Field(Panel panel, string label, UIElement value)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        line.Children.Add(new TextBlock { Text = label, Width = 110 });
        line.Children.Add(value);
        panel.Children.Add(line);
    }

    private static DockPanel DialogBody(Window window, out WrapPanel buttons)
    {
        var root = new DockPanel { Margin = new Thickness(12) };
        buttons = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        root.Children.Add(buttons);
        window.Content = root;
        return root;
    }

    private static void Error(Window owner, string message) =>
        MessageBox.Show(owner, message, "Astrspire Serial", MessageBoxButton.OK, MessageBoxImage.Warning);

    private void ShowPortSettings(object sender, RoutedEventArgs e)
    {
        var open = link;
        var serial = settings.Current.Serial;
        var dialog = NewDialog("串口参数", 430, 340);
        var root = DialogBody(dialog, out var buttons);
        var fields = new StackPanel();
        root.Children.Add(fields);
        var bits = SelectBox(new[] { 5, 6, 7, 8 }, serial.DataBits);
        var parity = SelectBox(new[] { "无", "奇", "偶" }, serial.Parity switch
        {
            Parity.Odd => "奇", Parity.Even => "偶", _ => "无"
        });
        var stops = SelectBox(new[] { 1, 2 }, serial.StopBits);
        var flow = SelectBox(new[] { "无", "RTS/CTS" }, serial.Flow == FlowControl.RtsCts ? "RTS/CTS" : "无");
        var dtr = Check("DTR", serial.Dtr);
        var rts = Check("RTS", serial.Rts);
        rts.IsEnabled = flow.SelectedIndex == 0;
        flow.SelectionChanged += (_, _) => rts.IsEnabled = flow.SelectedIndex == 0;
        bits.IsEnabled = parity.IsEnabled = stops.IsEnabled = flow.IsEnabled = open is null;
        Field(fields, "数据位", bits);
        Field(fields, "校验", parity);
        Field(fields, "停止位", stops);
        Field(fields, "硬件流控", flow);
        var lines = new StackPanel { Orientation = Orientation.Horizontal };
        lines.Children.Add(dtr);
        lines.Children.Add(rts);
        Field(fields, "控制线", lines);
        var reconnect = Check("仅自动重连原设备及接口", settings.Current.Reconnect);
        fields.Children.Add(reconnect);
        AddButton(buttons, "应用", async (_, _) =>
        {
            var updated = serial with
            {
                DataBits = (int)bits.SelectedItem,
                Parity = parity.SelectedIndex switch { 1 => Parity.Odd, 2 => Parity.Even, _ => Parity.None },
                StopBits = (int)stops.SelectedItem,
                Flow = flow.SelectedIndex == 1 ? FlowControl.RtsCts : FlowControl.None,
                Dtr = dtr.IsChecked == true,
                Rts = flow.SelectedIndex == 0 && rts.IsChecked == true
            };
            try
            {
                if (open is not null && link == open)
                {
                    await linkGate.WaitAsync();
                    try
                    {
                        if (link == open) await Task.Run(() => open.Transport.SetLines(updated.Dtr, updated.Rts));
                    }
                    finally { linkGate.Release(); }
                }
                settings = settings with { Current = settings.Current with { Serial = updated, Reconnect = reconnect.IsChecked == true } };
                if (!settings.Current.Reconnect) reconnectTo = null;
                Persist();
                UpdateButtons();
                dialog.Close();
            }
            catch (IOException error) { Error(dialog, error.Message); }
        });
        AddButton(buttons, "取消", (_, _) => dialog.Close()).IsCancel = true;
        dialog.ShowDialog();
    }

    private void ShowExports(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        void Item(string label, RoutedEventHandler action)
        {
            var item = new MenuItem { Header = label };
            item.Click += action;
            menu.Items.Add(item);
        }
        Item("串口日志 TXT…", async (_, _) => await ExportAsync(ExportKind.Log));
        Item("原始 RX…", async (_, _) => await ExportAsync(ExportKind.Raw));
        Item("当前采集段 CSV…", async (_, _) => await ExportAsync(ExportKind.Csv));
        Item("打开历史记录目录", (_, _) => OpenCaptureFolder());
        menu.IsOpen = true;
    }

    private async Task ExportAsync(ExportKind kind)
    {
        string extension = kind switch { ExportKind.Log => "txt", ExportKind.Raw => "bin", _ => "csv" };
        var dialog = new SaveFileDialog { FileName = $"Astrspire-{DateTime.Now:yyyyMMdd-HHmmss}.{extension}",
            Filter = $"{extension.ToUpperInvariant()} 文件|*.{extension}", AddExtension = true };
        if (dialog.ShowDialog(this) != true) return;
        exports++;
        try
        {
            await capture.ExportAsync(kind, dialog.FileName, settings.Current.Channels.Select(channel => channel.Name).ToArray());
            ShowNotice($"已导出 {Path.GetFileName(dialog.FileName)}");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { ShowNotice(error.Message); }
        finally { exports--; }
    }

    private void OpenCaptureFolder()
    {
        if (!Directory.Exists(CapturesRoot)) { ShowNotice("还没有采集记录。"); return; }
        try { Process.Start(new ProcessStartInfo(CapturesRoot) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception error) { ShowNotice(error.Message); }
    }

    private void ShowChannels(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("通道与纵轴", 650, 520);
        var root = DialogBody(dialog, out var buttons);
        var content = new StackPanel();
        root.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var options = settings.Current;
        var auto = Check("自动纵轴", options.AutoY);
        var low = TextField(Number(options.YMin), 95);
        var high = TextField(Number(options.YMax), 95);
        var axis = new StackPanel { Orientation = Orientation.Horizontal };
        foreach (UIElement field in new UIElement[] { auto, new TextBlock { Text = "下限" }, low, new TextBlock { Text = "上限" }, high })
            axis.Children.Add(field);
        content.Children.Add(axis);
        content.Children.Add(new TextBlock { Text = "显示        名称                                   单位                 颜色（RRGGBB）", Margin = new Thickness(3, 12, 0, 0) });
        var fields = new List<(CheckBox visible, TextBox name, TextBox unit, TextBox rgb)>();
        foreach (var channel in options.Channels)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            var entry = (Check($"CH{channel.Id + 1}", channel.Shown), TextField(channel.Name, 175),
                TextField(channel.Unit, 94), TextField($"{channel.Rgb:X6}", 93));
            foreach (UIElement field in new UIElement[] { entry.Item1, entry.Item2, entry.Item3, entry.Item4 }) row.Children.Add(field);
            fields.Add(entry);
            content.Children.Add(row);
        }
        AddButton(buttons, "保存", (_, _) =>
        {
            try
            {
                double min = ParseNumber(low.Text, -1e300, 1e300, "下限");
                double max = ParseNumber(high.Text, -1e300, 1e300, "上限");
                if (min >= max) throw new FormatException("纵轴下限须小于上限。");
                var values = fields.Select((x, index) =>
                {
                    if (x.name.Text.Trim().Length is < 1 or > 100 || x.unit.Text.Length > 30 ||
                        x.rgb.Text.Length != 6 || !uint.TryParse(x.rgb.Text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
                        throw new FormatException($"CH{index + 1} 的名称、单位或六位颜色码无效。");
                    return new ChannelOptions(index, x.name.Text.Trim(), x.unit.Text.Trim(), x.visible.IsChecked == true, rgb);
                }).ToArray();
                settings = settings with { Current = settings.Current with
                    { Channels = values, AutoY = auto.IsChecked == true, YMin = min, YMax = max } };
                Persist();
                dialog.Close();
            }
            catch (FormatException error) { Error(dialog, error.Message); }
        });
        AddButton(buttons, "取消", (_, _) => dialog.Close()).IsCancel = true;
        dialog.ShowDialog();
    }

    private void ShowProfiles(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("预设管理", 600, 430);
        var root = DialogBody(dialog, out var buttons);
        var name = TextField("");
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };
        Field(heading, "预设名称", name);
        DockPanel.SetDock(heading, Dock.Top);
        root.Children.Add(heading);
        var list = new ListBox { ItemsSource = settings.Profiles };
        root.Children.Add(list);
        list.SelectionChanged += (_, _) => { if (list.SelectedItem is Profile item) name.Text = item.Name; };
        void Refresh(Profile? selected = null)
        {
            list.ItemsSource = settings.Profiles;
            list.SelectedItem = selected;
            Persist();
        }
        AddButton(buttons, "另存当前", (_, _) =>
        {
            try
            {
                string title = name.Text.Trim();
                if (title.Length is < 1 or > 100) throw new FormatException("预设名须为 1 到 100 字。");
                if (settings.Profiles.Any(p => p.Name.Equals(title, StringComparison.OrdinalIgnoreCase)))
                    throw new FormatException("该名称已存在，请输入新名称。");
                var current = ReadOptions();
                var profile = new Profile(Guid.NewGuid(), title, current);
                settings = settings with { Profiles = settings.Profiles.Append(profile).ToList() };
                Refresh(profile);
            }
            catch (FormatException error) { Error(dialog, error.Message); }
        });
        Profile? apply = null;
        AddButton(buttons, "应用", (_, _) => { if (list.SelectedItem is Profile item) { apply = item; dialog.Close(); } });
        AddButton(buttons, "删除", (_, _) =>
        {
            if (list.SelectedItem is not Profile item) return;
            if (MessageBox.Show(dialog, $"删除预设“{item.Name}”？", "删除预设", MessageBoxButton.OKCancel,
                MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            settings = settings with { Profiles = settings.Profiles.Where(p => p.Id != item.Id).ToList() };
            Refresh();
        });
        AddButton(buttons, "导入 JSON…", async (sender, _) =>
        {
            var picker = new OpenFileDialog { Filter = "JSON 预设|*.json" };
            if (picker.ShowDialog(dialog) != true) return;
            var import = (Button)sender;
            import.IsEnabled = false;
            try
            {
                var existing = settings.Profiles.ToArray();
                var imported = await Task.Run(() => Configuration.Import(picker.FileName, existing));
                settings = settings with { Profiles = settings.Profiles.Append(imported).ToList() };
                Refresh(imported);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { Error(dialog, error.Message); }
            finally { import.IsEnabled = true; }
        });
        AddButton(buttons, "导出 JSON…", async (_, _) =>
        {
            if (list.SelectedItem is not Profile item) return;
            var picker = new SaveFileDialog { FileName = string.Concat(item.Name.Select(ch =>
                Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)) + ".json", Filter = "JSON 预设|*.json" };
            if (picker.ShowDialog(dialog) != true) return;
            try { await Task.Run(() => Configuration.Export(picker.FileName, item)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Error(dialog, error.Message); }
        });
        dialog.ShowDialog();
        if (apply is not null) _ = ApplyProfileAsync(apply);
    }

    private async Task ApplyProfileAsync(Profile profile)
    {
        applyingProfile = true;
        try
        {
            await DisconnectAsync();
            ApplyOptions(profile.Settings);
            await NewSegmentAsync();
            DrawTerminal();
            Persist();
            ShowNotice($"已应用预设 {profile.Name}");
        }
        finally { applyingProfile = false; }
    }

    private void ShowCommands(object sender, RoutedEventArgs e) => CommandDialog(false);
    private void ShowHistory(object sender, RoutedEventArgs e) => CommandDialog(true);

    private void CommandDialog(bool history)
    {
        var dialog = NewDialog(history ? "发送历史" : "快捷指令", 645, 430);
        var root = DialogBody(dialog, out var buttons);
        var list = new ListBox { DisplayMemberPath = nameof(SavedCommand.Title),
            ItemsSource = history ? settings.History : settings.Current.Commands };
        var command = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 90, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalContentAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(command, Dock.Bottom);
        root.Children.Add(command);
        root.Children.Add(list);
        list.SelectionChanged += (_, _) => command.Text = list.SelectedItem is SavedCommand item
            ? $"{item.Format} / {item.Ending}\n{item.Text}" : "";
        void Load(SavedCommand item)
        {
            Input.Text = item.Text;
            Format.SelectedItem = WorkOptions.ParseFormat(item.Format) == SendFormat.Hex ? "HEX" : "UTF-8";
            Ending.SelectedItem = item.Ending == "None" ? "无" : item.Ending;
            dialog.Close();
        }
        AddButton(buttons, "载入", (_, _) => { if (list.SelectedItem is SavedCommand item) Load(item); });
        AddButton(buttons, "发送", async (_, _) =>
        {
            if (list.SelectedItem is not SavedCommand item) return;
            dialog.Close();
            await SendCommandAsync(item);
        }).IsEnabled = link is not null;
        if (!history)
        {
            AddButton(buttons, "添加当前输入", (_, _) => EditCommand(dialog, list, CurrentCommand(""), true));
            AddButton(buttons, "编辑", (_, _) =>
            {
                if (list.SelectedItem is SavedCommand item) EditCommand(dialog, list, item, false);
            });
            AddButton(buttons, "删除", (_, _) =>
            {
                if (list.SelectedItem is SavedCommand item) SaveCommands(list, settings.Current.Commands.Where(x => x.Id != item.Id));
            });
        }
        list.MouseDoubleClick += (_, _) => { if (list.SelectedItem is SavedCommand item) Load(item); };
        dialog.ShowDialog();
    }

    private void EditCommand(Window owner, ListBox list, SavedCommand item, bool add)
    {
        var dialog = NewDialog(add ? "添加快捷指令" : "编辑快捷指令", 510, 350);
        dialog.Owner = owner;
        var root = DialogBody(dialog, out var buttons);
        var fields = new StackPanel();
        root.Children.Add(fields);
        var title = TextField(item.Title, 235);
        var format = SelectBox(Formats, WorkOptions.ParseFormat(item.Format) == SendFormat.Hex ? "HEX" : "UTF-8");
        var ending = SelectBox(Endings, item.Ending == "None" ? "无" : item.Ending);
        var body = TextField(item.Text, 310);
        body.Height = 105;
        body.TextWrapping = TextWrapping.Wrap;
        body.AcceptsReturn = true;
        body.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        Field(fields, "名称", title);
        Field(fields, "格式", format);
        Field(fields, "换行", ending);
        Field(fields, "内容", body);
        AddButton(buttons, "保存", (_, _) =>
        {
            try
            {
                string name = title.Text.Trim();
                if (name.Length is < 1 or > 100) throw new FormatException("名称须为 1 到 100 字。");
                var edited = item with { Title = name, Text = body.Text, Format = (string)format.SelectedItem,
                    Ending = (string)ending.SelectedItem };
                _ = CommandPayload(edited);
                var existing = settings.Current.Commands;
                SaveCommands(list, add ? existing.Append(edited) : existing.Select(command => command.Id == item.Id ? edited : command));
                list.SelectedItem = edited;
                dialog.Close();
            }
            catch (FormatException error) { Error(dialog, error.Message); }
        });
        AddButton(buttons, "取消", (_, _) => dialog.Close()).IsCancel = true;
        dialog.ShowDialog();
    }

    private void SaveCommands(ListBox list, IEnumerable<SavedCommand> commands)
    {
        settings = settings with { Current = settings.Current with { Commands = commands.ToList() } };
        list.ItemsSource = settings.Current.Commands;
        Persist();
    }

    private void ShowSettings(object sender, RoutedEventArgs e)
    {
        var dialog = NewDialog("设置", 515, 340);
        var root = DialogBody(dialog, out var buttons);
        var sections = new TabControl { Background = (Brush)FindResource("Panel"), BorderBrush = (Brush)FindResource("Border") };
        root.Children.Add(sections);
        var terminal = new StackPanel { Margin = new Thickness(10) };
        var hex = Check("以 HEX 显示", HexDisplay.IsChecked == true);
        var timestamp = Check("显示时间", Timestamps.IsChecked == true);
        var scrolling = Check("跟随新日志", AutoScroll.IsChecked == true);
        foreach (var control in new[] { hex, timestamp, scrolling }) terminal.Children.Add(control);
        sections.Items.Add(new TabItem { Header = "终端", Content = terminal });
        var data = new StackPanel { Margin = new Thickness(10) };
        data.Children.Add(new TextBlock { Text = DataRoot, TextWrapping = TextWrapping.Wrap });
        AddButton(data, "打开采集目录", (_, _) => OpenCaptureFolder()).HorizontalAlignment = HorizontalAlignment.Left;
        sections.Items.Add(new TabItem { Header = "记录与数据", Content = data });
        sections.Items.Add(new TabItem { Header = "关于", Content = new TextBlock { Margin = new Thickness(10),
            Text = "Astrspire Serial\nWindows 11 x64 便携版", TextWrapping = TextWrapping.Wrap } });
        AddButton(buttons, "保存", (_, _) =>
        {
            HexDisplay.IsChecked = hex.IsChecked;
            Timestamps.IsChecked = timestamp.IsChecked;
            AutoScroll.IsChecked = scrolling.IsChecked;
            settings = settings with { Current = settings.Current with { HexLog = hex.IsChecked == true,
                Timestamps = timestamp.IsChecked == true, Scroll = scrolling.IsChecked == true } };
            DrawTerminal();
            Persist();
            dialog.Close();
        });
        AddButton(buttons, "关闭", (_, _) => dialog.Close()).IsCancel = true;
        dialog.ShowDialog();
    }
}
