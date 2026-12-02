using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace Astrspire.Core;

public enum Direction { RX, TX }
public enum ExportKind { Log, Raw, Csv }
public enum DemoSignal { Serial, Sine, Square, Noise }
public sealed record LogRow(long Id, DateTimeOffset Time, Direction Direction, byte[] Bytes, string Text)
{
    public string Hex { get; } = ByteCodec.Hex(Bytes);
    public string Timestamp => Time.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
    public string LogLine => $"{Timestamp} {Direction} {Hex}\n";
}
public sealed record WaveFrame(double Start, double End, double AvailableStart, double AvailableEnd,
    long Count, Sample[][] Series, Sample?[] Cursors, ChannelStat[] Stats);
public sealed record CaptureState(LogRow[] Rows, long Received, long Sent, int Invalid, long Dropped,
    bool Recording, string? Error, WaveFrame? Wave);

public sealed class Capture : IAsyncDisposable
{
    public const int BacklogLimit = 8 * 1024 * 1024;
    public const long RecordLimit = 512L * 1024 * 1024;
    private const int LogCount = 1600;
    private readonly Channel<Action> queue = Channel.CreateUnbounded<Action>(new() { SingleReader = true });
    private readonly object gate = new();
    private readonly Task worker;
    private readonly string directory;
    private readonly long diskLimit;
    private readonly int backlogLimit;
    private readonly Queue<LogRow> rows = new(LogCount);
    private readonly StreamingUtf8 rxText = new();
    private readonly StreamingUtf8 txText = new();
    private long pending;
    private long dropped;
    private long observedDrops;
    private long rx;
    private long tx;
    private long nextId;
    private long diskBytes;
    private string? error;
    private Recording? recording;
    private StreamParser parser = new(WireProtocol.RawData);
    private SampleStore samples = new(0.01);
    private Sample[]? frozen;
    private WireProtocol mode;
    private DemoSignal source;
    private double phase;
    private int segment;

    public Capture(string directory, long diskLimit = RecordLimit, int backlogLimit = BacklogLimit)
    {
        (this.directory, this.diskLimit, this.backlogLimit) = (directory, diskLimit, backlogLimit);
        worker = Task.Run(async () =>
        {
            await foreach (var action in queue.Reader.ReadAllAsync().ConfigureAwait(false)) action();
        });
    }

    public bool Ingest(ReadOnlyMemory<byte> data, Direction direction, DateTimeOffset? timestamp = null)
    {
        if (data.IsEmpty) return true;
        var time = timestamp ?? DateTimeOffset.UtcNow;
        lock (gate)
        {
            if (dropped > 0 || data.Length > backlogLimit - pending)
            {
                dropped += data.Length;
                observedDrops += data.Length;
                return false;
            }
            byte[] owned = data.ToArray();
            pending += owned.Length;
            if (queue.Writer.TryWrite(() =>
            {
                try { Process(owned, direction, time); }
                finally { lock (gate) pending -= owned.Length; }
            })) return true;
            pending -= owned.Length;
            return false;
        }
    }

    public Task AcknowledgeBacklogAsync() => OnWorker(() => { lock (gate) dropped = observedDrops = 0; });
    public Task ClearAsync() => OnWorker(rows.Clear);
    public Task FreezeAsync(bool paused) => OnWorker(() => frozen = paused ? samples.Snapshot() : null);
    public Task FinishTextAsync(Direction direction) => OnWorker(() =>
    {
        var decoder = direction == Direction.RX ? rxText : txText;
        string remainder = decoder.Append([], true);
        if (remainder.Length > 0) AddRow(new(nextId++, DateTimeOffset.UtcNow, direction, [], remainder));
    });

    public Task BeginSegmentAsync(WireProtocol protocol, double interval, DemoSignal signal) => OnWorker(() =>
    {
        (mode, source, phase) = (protocol, signal, 0);
        parser = new(mode);
        samples = new(interval);
        frozen = null;
        segment++;
        if (recording is not null)
        {
            Guard(() => recording.OpenSegment(segment, source));
        }
    });

    public Task StartAsync(string? port) => OnWorker(() =>
    {
        if (recording is not null) return;
        error = null;
        Guard(() =>
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                platform = "Windows", port, startUtc = DateTimeOffset.UtcNow, protocol = mode.ToString()
            });
            CheckBudget(bytes.Length);
            string path = Path.Combine(directory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)
                + "-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(path);
            recording = new Recording(path);
            using var metadata = new FileStream(Path.Combine(path, "metadata.json"), FileMode.CreateNew, FileAccess.Write);
            Write(metadata, bytes);
            recording.OpenSegment(segment, source);
            parser.MarkRecordBoundary();
        });
    });

    public Task StopAsync() => OnWorker(Stop);

    private void Stop()
    {
        var active = recording;
        recording = null;
        try { active?.Dispose(); }
        catch (IOException e) { error ??= $"采集关闭失败：{e.Message}"; }
    }

    public Task GenerateAsync(int count, DemoSignal signal) => OnWorker(() =>
    {
        if (signal != source || signal == DemoSignal.Serial) return;
        var csv = recording is null ? null : new StringBuilder();
        for (int index = 0; index < count; index++)
        {
            var values = new float[8];
            for (int channel = 0; channel < 8; channel++)
            {
                double sine = Math.Sin(phase * (channel + 1));
                values[channel] = signal switch
                {
                    DemoSignal.Sine => (float)sine,
                    DemoSignal.Square => sine < 0 ? -1 : 1,
                    _ => (float)(2 * Random.Shared.NextDouble() - 1)
                };
            }
            var sample = samples.Add(values);
            phase += samples.Interval * Math.Tau;
            csv?.Append(CsvLine(sample.Time, values));
        }
        if (csv is not null) Guard(() => Write(recording!.Csv, Encoding.UTF8.GetBytes(csv.ToString())));
    });

    private void Process(byte[] data, Direction direction, DateTimeOffset time)
    {
        bool incoming = direction == Direction.RX;
        var csv = recording is null ? null : new StringBuilder();
        if (incoming)
        {
            rx += data.Length;
            if (source == DemoSignal.Serial)
            {
                var recorded = recording is null ? null : new List<int>();
                var decoded = parser.Append(data, recorded);
                foreach (var values in decoded) samples.Add(values);
                if (recorded is not null)
                {
                    foreach (int index in recorded)
                    {
                        long sampleIndex = samples.Count - decoded.Count + index;
                        csv!.Append(CsvLine(sampleIndex * samples.Interval, decoded[index]));
                    }
                }
            }
        }
        else tx += data.Length;
        var log = recording is null ? null : new StringBuilder();
        var decoder = incoming ? rxText : txText;
        for (int offset = 0; offset < data.Length; offset += 256)
        {
            var bytes = data.AsSpan(offset, Math.Min(256, data.Length - offset)).ToArray();
            var row = new LogRow(nextId++, time, direction, bytes, decoder.Append(bytes));
            AddRow(row);
            log?.Append(row.LogLine);
        }
        if (recording is null) return;
        Guard(() =>
        {
            byte[] logBytes = Encoding.UTF8.GetBytes(log!.ToString());
            byte[] csvBytes = Encoding.UTF8.GetBytes(csv!.ToString());
            CheckBudget(logBytes.Length + csvBytes.Length + (incoming ? data.Length : 0));
            if (incoming) Write(recording.Raw, data);
            Write(recording.Log, logBytes);
            Write(recording.Csv, csvBytes);
        });
    }

    private void AddRow(LogRow row)
    {
        if (rows.Count == LogCount) rows.Dequeue();
        rows.Enqueue(row);
    }

    private void CheckBudget(long count)
    {
        if (count > diskLimit - diskBytes) throw new IOException("本次运行已达到采集上限（默认 512 MiB）。");
    }

    private void Write(FileStream stream, byte[] data)
    {
        CheckBudget(data.Length);
        stream.Write(data);
        diskBytes += data.Length;
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            error = $"记录已停止：{e.Message}";
            Stop();
        }
    }

    public Task<CaptureState> SnapshotAsync(bool wave = false, double duration = 10, double? viewEnd = null,
        int width = 350, double? cursorA = null, double? cursorB = null) => OnWorker(() =>
    {
        long missing;
        lock (gate) missing = observedDrops;
        WaveFrame? display = null;
        if (wave)
        {
            double first = frozen is null ? samples.FirstTime : frozen.FirstOrDefault()?.Time ?? 0;
            double last = frozen is null ? samples.LastTime : frozen.LastOrDefault()?.Time ?? 0;
            double end = Math.Max(duration, viewEnd ?? last);
            double start = Math.Max(0, end - duration);
            Sample? Cursor(double? time)
            {
                if (time is not double value || value < first || value > last) return null;
                if (frozen is null) return samples.Nearest(value);
                if (frozen.Length == 0) return null;
                return frozen[Math.Clamp((int)Math.Round((value - first) / samples.Interval,
                    MidpointRounding.AwayFromZero), 0, frozen.Length - 1)];
            }
            display = new(start, end, first, last, samples.Count, samples.Envelope(start, end, width, frozen),
                [Cursor(cursorA), Cursor(cursorB)], samples.Statistics);
        }
        return new CaptureState(rows.ToArray(), rx, tx, parser.InvalidFrames, missing, recording is not null, error, display);
    });

    public async Task ExportAsync(ExportKind kind, string destination, string[] channels)
    {
        string target = Path.GetFullPath(destination);
        if (target.StartsWith(Path.GetFullPath(directory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("请导出到采集目录以外的位置。");
        var export = await OnWorker(() =>
        {
            string header = kind == ExportKind.Csv ? "\uFEFFtime_s," +
                string.Join(",", channels.Select(name => "\"" + name.Replace("\"", "\"\"") + "\"")) + "\n" : "";
            if (recording is not null)
            {
                var file = kind == ExportKind.Log ? recording.Log : kind == ExportKind.Raw ? recording.Raw : recording.Csv;
                file.Flush();
                return (header, path: file.Name, length: file.Position, snapshot: (object?)null);
            }
            object snapshot = kind == ExportKind.Csv ? samples.Snapshot() : rows.ToArray();
            return (header, path: (string?)null, length: 0L, snapshot: (object?)snapshot);
        }).ConfigureAwait(false);
        await Task.Run(async () =>
        {
            string temp = Path.Combine(Path.GetDirectoryName(target)!, $".{Guid.NewGuid():N}.tmp");
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65_536, true))
                {
                    await output.WriteAsync(Encoding.UTF8.GetBytes(export.header)).ConfigureAwait(false);
                    if (export.path is { } path)
                    {
                        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65_536, true);
                        byte[] buffer = new byte[65_536];
                        for (long left = export.length; left > 0;)
                        {
                            int read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(left, buffer.Length))).ConfigureAwait(false);
                            if (read == 0) throw new IOException("采集文件已被截断。");
                            await output.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
                            left -= read;
                        }
                    }
                    else if (export.snapshot is Sample[] values)
                    {
                        using var writer = new StreamWriter(output, new UTF8Encoding(false), 65_536, true);
                        foreach (var sample in values) writer.Write(CsvLine(sample.Time, sample.Values));
                    }
                    else if (export.snapshot is LogRow[] entries)
                    {
                        foreach (var row in entries)
                        {
                            if (kind == ExportKind.Log && row.Bytes.Length > 0)
                                await output.WriteAsync(Encoding.UTF8.GetBytes(row.LogLine)).ConfigureAwait(false);
                            if (kind == ExportKind.Raw && row.Direction == Direction.RX)
                                await output.WriteAsync(row.Bytes).ConfigureAwait(false);
                        }
                    }
                }
                File.Move(temp, target, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }).ConfigureAwait(false);
    }

    private static string CsvLine(double time, float[] values)
    {
        var columns = values.Select(value => SwiftNumber(value.ToString("R", CultureInfo.InvariantCulture)))
            .Concat(Enumerable.Repeat("", 8 - values.Length));
        return SwiftNumber(time.ToString("R", CultureInfo.InvariantCulture)) + "," + string.Join(",", columns) + "\n";
    }

    private static string SwiftNumber(string value) => value.Contains('E')
        ? value.ToLowerInvariant() : value.Contains('.') ? value : value + ".0";

    private Task OnWorker(Action action) => OnWorker(() => { action(); return true; });

    private Task<T> OnWorker<T>(Func<T> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(() =>
        {
            try { result.SetResult(action()); }
            catch (Exception e) { result.SetException(e); }
        })) result.SetException(new ObjectDisposedException(nameof(Capture)));
        return result.Task;
    }

    public async ValueTask DisposeAsync()
    {
        if (queue.Writer.TryWrite(Stop)) queue.Writer.TryComplete();
        await worker.ConfigureAwait(false);
    }

    private sealed class Recording : IDisposable
    {
        private readonly string location;
        public FileStream Log { get; }
        public FileStream Raw { get; }
        public FileStream Csv { get; private set; } = null!;

        public Recording(string location)
        {
            this.location = location;
            Log = Create("serial.txt");
            try { Raw = Create("rx.bin"); }
            catch { Log.Dispose(); throw; }
        }

        private FileStream Create(string name) =>
            new(Path.Combine(location, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65_536);

        public void OpenSegment(int segment, DemoSignal signal)
        {
            Csv?.Dispose();
            Csv = Create($"wave-{segment}-{(signal == DemoSignal.Serial ? "serial" : "demo")}.csv");
        }

        public void Dispose()
        {
            try { Csv?.Dispose(); }
            finally
            {
                try { Raw.Dispose(); }
                finally { Log.Dispose(); }
            }
        }
    }
}
