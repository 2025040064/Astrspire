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
                Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            }
        }
    }
}
