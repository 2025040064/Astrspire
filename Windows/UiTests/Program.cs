using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Astrspire.Core;
using Astrspire.Serial;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        string directory = Path.Combine(Path.GetFullPath(args[0]), $"ui-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        Configuration.Save(Path.Combine(directory, "settings.json"), new LocalSettings
        {
            History = [new SavedCommand(Guid.NewGuid(), "历史测试", "AA 55", "HEX", "CRLF")]
        });
        Environment.SetEnvironmentVariable("ASTRSPIRE_SERIAL_TEST_DATA", directory);
        var application = new App();
        application.InitializeComponent();
        application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var window = new MainWindow { ShowActivated = false, ShowInTaskbar = false };
        application.MainWindow = window;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Loaded += (_, _) => ready.TrySetResult();
        window.Show();
        int exitCode = 0;
        _ = window.Dispatcher.InvokeAsync(RunAsync);
        Dispatcher.Run();
        Directory.Delete(directory, true);
        return exitCode;

        async Task RunAsync()
        {
            try
            {
                await ready.Task;
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                while (!(bool)typeof(MainWindow).GetField("ready", flags)!.GetValue(window)!)
                    await Task.Delay(20);
                var capture = (Capture)typeof(MainWindow).GetField("capture", flags)!.GetValue(window)!;
                var terminal = (ListBox)window.FindName("Terminal");
                var update = typeof(MainWindow).GetMethod("UpdateDisplayAsync", flags)!;
                void Click(string name)
                {
                    var button = (Button)window.FindName(name);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                }

                Click("WaveButton");
                capture.Ingest("received while waveform was visible"u8.ToArray(), Direction.RX);
                await (Task)update.Invoke(window, null)!;
                Click("TerminalButton");
                if (terminal.Items.Count != 1)
                    throw new InvalidOperationException("Switching back to the terminal must immediately show bytes received in the waveform tab.");
                Console.WriteLine("PASS terminal refreshes on tab selection");

                Click("PauseLogButton");
                Click("WaveButton");
                capture.Ingest("received during display pause"u8.ToArray(), Direction.RX);
                await (Task)update.Invoke(window, null)!;
                Click("TerminalButton");
                if (terminal.Items.Count != 1) throw new InvalidOperationException("Paused terminal changed on tab selection.");
                Click("PauseLogButton");
                if (terminal.Items.Count != 2) throw new InvalidOperationException("Resume must display buffered rows.");
                Console.WriteLine("PASS terminal pause survives tab selection and resume displays buffered rows");

                capture.Ingest("local TX fixture"u8.ToArray(), Direction.TX);
                await (Task)update.Invoke(window, null)!;
                ((TextBox)window.FindName("Search")).Text = "received during";
                if (terminal.Items.Count != 1) throw new InvalidOperationException("Search must select the matching buffered row.");
                ((TextBox)window.FindName("Search")).Clear();
                ((ComboBox)window.FindName("DirectionFilter")).SelectedIndex = 2;
                if (terminal.Items.Count != 1) throw new InvalidOperationException("TX filter must exclude RX rows.");
                ((ComboBox)window.FindName("DirectionFilter")).SelectedIndex = 0;
                Console.WriteLine("PASS terminal text search and direction filter");

                void Press(Window dialog, string label)
                {
                    var button = Descendants<Button>(dialog).Single(x => Equals(x.Content, label));
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent, button));
                }
                void Dialog(Action open, string title, Action<Window> exercise)
                {
                    Exception? failure = null;
                    _ = window.Dispatcher.InvokeAsync(() =>
                    {
                        Window? dialog = null;
                        try
                        {
                            dialog = application.Windows.OfType<Window>().Single(x => x.Title == title);
                            exercise(dialog);
                        }
                        catch (Exception error) { failure = error; }
                        finally { dialog?.Close(); }
                    }, DispatcherPriority.ApplicationIdle);
                    open();
                    if (failure is not null) throw new InvalidOperationException($"Dialog workflow failed: {title}", failure);
                }
                void Open(string method) =>
                    typeof(MainWindow).GetMethod(method, flags)!.Invoke(window, [null, new RoutedEventArgs()]);

                var input = (TextBox)window.FindName("Input");
                input.Text = "状态 🔌";
                Dialog(() => Open("ShowCommands"), "快捷指令", dialog =>
                {
                    Dialog(() => Press(dialog, "添加当前输入"), "添加快捷指令", editor =>
                    {
                        var fields = Descendants<TextBox>(editor).ToArray();
                        fields[0].Text = "查询状态";
                        Press(editor, "保存");
                    });
                    var commands = Descendants<ListBox>(dialog).Single();
                    commands.SelectedIndex = 0;
                    if (((SavedCommand)commands.SelectedItem).Text != "状态 🔌")
                        throw new InvalidOperationException("Saved command text changed.");
                    if (Descendants<Button>(dialog).Single(x => Equals(x.Content, "发送")).IsEnabled)
                        throw new InvalidOperationException("Command send must be disabled while disconnected.");
                    input.Clear();
                    Press(dialog, "载入");
                });
                if (input.Text != "状态 🔌") throw new InvalidOperationException("Command load did not restore the input.");
                Console.WriteLine("PASS add and load Unicode quick command through dialogs");

                Dialog(() => Open("ShowHistory"), "发送历史", dialog =>
                {
                    Descendants<ListBox>(dialog).Single().SelectedIndex = 0;
                    Press(dialog, "载入");
                });
                if (input.Text != "AA 55" || !Equals(((ComboBox)window.FindName("Format")).SelectedItem, "HEX") ||
                    !Equals(((ComboBox)window.FindName("Ending")).SelectedItem, "CRLF"))
                    throw new InvalidOperationException("History load did not restore payload format and ending.");
                Console.WriteLine("PASS persisted history loads HEX payload and line ending");

                var baud = (TextBox)window.FindName("Baud");
                baud.Text = "9600";
                Dialog(() => Open("ShowProfiles"), "预设管理", dialog =>
                {
                    Descendants<TextBox>(dialog).Single().Text = "学习配置";
                    Press(dialog, "另存当前");
                });
                baud.Text = "115200";
                Dialog(() => Open("ShowProfiles"), "预设管理", dialog =>
                {
                    Descendants<ListBox>(dialog).Single().SelectedIndex = 0;
                    Press(dialog, "应用");
                });
                while ((bool)typeof(MainWindow).GetField("applyingProfile", flags)!.GetValue(window)!)
                    await Task.Delay(10);
                if (baud.Text != "9600" || typeof(MainWindow).GetField("link", flags)!.GetValue(window) is not null)
                    throw new InvalidOperationException("Preset did not restore baud while staying disconnected.");
                await (Task)typeof(MainWindow).GetField("settingsWrite", flags)!.GetValue(window)!;
                var persisted = Configuration.Load(Path.Combine(directory, "settings.json"));
                if (persisted.Current.Serial.Baud != 9600 || persisted.Profiles.Count != 1 ||
                    persisted.Current.Commands.Single().Title != "查询状态")
                    throw new InvalidOperationException("Preset or command did not persist.");
                Console.WriteLine("PASS save, apply and persist learning preset without connecting");

                Dialog(() => Open("ShowSettings"), "设置", dialog =>
                {
                    var toggles = Descendants<CheckBox>(dialog).ToDictionary(x => (string)x.Content);
                    toggles["以 HEX 显示"].IsChecked = true;
                    toggles["显示时间"].IsChecked = false;
                    toggles["跟随新日志"].IsChecked = false;
                    Press(dialog, "保存");
                });
                await (Task)typeof(MainWindow).GetField("settingsWrite", flags)!.GetValue(window)!;
                persisted = Configuration.Load(Path.Combine(directory, "settings.json"));
                if (((CheckBox)window.FindName("HexDisplay")).IsChecked != true ||
                    ((CheckBox)window.FindName("Timestamps")).IsChecked != false ||
                    ((CheckBox)window.FindName("AutoScroll")).IsChecked != false ||
                    !persisted.Current.HexLog || persisted.Current.Timestamps || persisted.Current.Scroll)
                    throw new InvalidOperationException("Settings dialog did not update the terminal and saved preferences.");
                Console.WriteLine("PASS settings dialog updates and persists terminal display options");

                await capture.StartAsync("local UI fixture");
                capture.Ingest("before clear\n"u8.ToArray(), Direction.RX);
                await (Task)update.Invoke(window, null)!;
                Open("ClearLog");
                await (Task)update.Invoke(window, null)!;
                if (terminal.Items.Count != 0) throw new InvalidOperationException("Clear did not empty the displayed terminal.");
                capture.Ingest("after clear\n"u8.ToArray(), Direction.RX);
                await (Task)update.Invoke(window, null)!;
                var afterClear = await capture.SnapshotAsync();
                if (terminal.Items.Count != 1 || !afterClear.Recording)
                    throw new InvalidOperationException("Clear stopped capture or prevented new rows from appearing.");
                string rawExport = Path.Combine(directory, "clear-recording.bin");
                await capture.ExportAsync(ExportKind.Raw, rawExport, ChannelOptions.Defaults().Select(x => x.Name).ToArray());
                if (!File.ReadAllBytes(rawExport).AsSpan().SequenceEqual("before clear\nafter clear\n"u8))
                    throw new InvalidOperationException("Clearing the terminal changed the recorded RX export.");
                await capture.StopAsync();
                Console.WriteLine("PASS clearing the terminal preserves recording, later RX and raw export");
            }
            catch (Exception error)
            {
                Console.Error.WriteLine($"FAIL {error}");
                exitCode = 1;
            }
            finally
            {
                var flags = BindingFlags.Instance | BindingFlags.NonPublic;
                typeof(MainWindow).GetField("exiting", flags)!.SetValue(window, true);
                ((DispatcherTimer)typeof(MainWindow).GetField("tick", flags)!.GetValue(window)!).Stop();
                var capture = (Capture)typeof(MainWindow).GetField("capture", flags)!.GetValue(window)!;
                await capture.DisposeAsync();
                await (Task)typeof(MainWindow).GetField("settingsWrite", flags)!.GetValue(window)!;
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            }
        }
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        if (parent is T match) yield return match;
        foreach (var child in LogicalTreeHelper.GetChildren(parent).OfType<DependencyObject>())
            foreach (var item in Descendants<T>(child)) yield return item;
    }
}
