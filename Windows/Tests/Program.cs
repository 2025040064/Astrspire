using System.Globalization;
using System.Text;
using Astrspire.Core;

string root = args.Length > 0 ? Path.GetFullPath(args[0]) : Path.GetTempPath();
string temporary = Path.Combine(root, $"Astrspire-tests-{Guid.NewGuid():N}");
Directory.CreateDirectory(temporary);
var tests = new (string Name, Func<Task> Run)[]
{
    ("Swift HEX + UTF-8 fixtures and payload limits", Codec),
    ("FireWater split points, invalid frames and resynchronization", FireWater),
    ("JustFloat split points, float bits, oversize and resynchronization", JustFloat),
    ("Sample retention, full statistics and drawing envelope", Samples),
    ("Send timing, busy exclusion and partial writes", Send),
    ("Send cancellation, timeout and compatibility chunks", StopSending),
    ("Capture boundaries, snapshots and invariant export", Record),
    ("Swift 23000-frame eight-channel capture, frozen view and lossless export", ContinuousCapture),
    ("Capture quota, overflow and nonfatal disk error", CaptureLimits),
    ("Portable and local JSON validation", Portable)
};
int failures = 0;
try
{
    foreach (var (name, run) in tests)
    {
        try { await run(); Console.WriteLine($"PASS {name}"); }
        catch (Exception error) { failures++; Console.Error.WriteLine($"FAIL {name}: {error}"); }
    }
}
finally { Directory.Delete(temporary, true); }
Console.WriteLine($"{tests.Length - failures}/{tests.Length} suites passed");
return failures == 0 ? 0 : 1;

static void Verify(bool result, string message = "assertion failed")
{
    if (!result) throw new InvalidOperationException(message);
}

static void Reject<TException>(Action action) where TException : Exception
{
    try { action(); }
    catch (TException) { return; }
    throw new InvalidOperationException($"expected {typeof(TException).Name}");
}

static Task Codec()
{
    Verify(ByteCodec.Payload("AA 55 01 02 0D 0A", SendFormat.Hex, LineEnding.None)
        .SequenceEqual(new byte[] { 170, 85, 1, 2, 13, 10 }));
    byte[] all = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    Verify(ByteCodec.Payload(ByteCodec.Hex(all), SendFormat.Hex, LineEnding.None).SequenceEqual(all));
    foreach (string invalid in new[] { "AA 5 Z0", "0xAB", "A A", "AA,BB", "ＡＡ", "FFGZ", "99\0" })
        Reject<FormatException>(() => ByteCodec.Payload(invalid, SendFormat.Hex, LineEnding.None));
    Verify(ByteCodec.Payload("状态", SendFormat.Text, LineEnding.CRLF).SequenceEqual("状态\r\n"u8.ToArray()));
    Verify(ByteCodec.Payload("", SendFormat.Hex, LineEnding.CR).SequenceEqual("\r"u8.ToArray()));
    Verify(ByteCodec.Payload("", SendFormat.Text, LineEnding.LF).SequenceEqual("\n"u8.ToArray()));
    Verify(ByteCodec.Payload(new string('a', 65_534), SendFormat.Text, LineEnding.CRLF).Length == 65_536);
    Reject<FormatException>(() => ByteCodec.Payload(new string('a', 65_535), SendFormat.Text, LineEnding.CRLF));
    Reject<FormatException>(() => ByteCodec.Payload(new string('A', 131_074), SendFormat.Hex, LineEnding.None));
    Reject<FormatException>(() => ByteCodec.Payload("", SendFormat.Text, LineEnding.None));
    const string message = "ASCII 波形 🔌";
    var bytes = Encoding.UTF8.GetBytes(message);
    for (int index = 0; index <= bytes.Length; index++)
    {
        var utf = new StreamingUtf8();
        Verify(utf.Append(bytes.AsSpan(0, index)) + utf.Append(bytes.AsSpan(index)) + utf.Append([], true) == message);
    }
    var broken = new StreamingUtf8();
    Verify(broken.Append([0xff, 0xe4, 0xb8]) == "�");
    Verify(broken.Append([], true) == "�");
    return Task.CompletedTask;
}

static Task FireWater()
{
    var bytes = "channels: 1.386578,0.977929,-0.628913,-0.942729\r\n1.386578,0.977929,-0.628913,-0.942729\n\rd:1.2,2.35,3.6\n"u8;
    float[] reference = [1.386578f, 0.977929f, -0.628913f, -0.942729f];
    for (int index = 0; index <= bytes.Length; index++)
    {
        var parser = new StreamParser(WireProtocol.FireWater);
        var frames = parser.Append(bytes[..index]).Concat(parser.Append(bytes[index..])).ToArray();
        Verify(frames.Length == 3 && frames[0].SequenceEqual(reference) && frames[1].SequenceEqual(reference));
        Verify(frames[2].SequenceEqual(new float[] { 1.2f, 2.35f, 3.6f }) && parser.InvalidFrames == 0);
    }
    var limited = new StreamParser(WireProtocol.FireWater, 10);
    Verify(limited.Append("d:12,"u8).Count == 0);
    var rest = limited.Append("2\nimage:1\nd:1,nan\n0123456789bad\n1,2\n"u8);
    Verify(rest.Count == 2 && rest[0].SequenceEqual(new float[] { 12, 2 }) && limited.InvalidFrames == 3);
    var channels = new StreamParser(WireProtocol.FireWater);
    Verify(channels.Append("1,2,3,4,5,6,7,8\n1,2,3,4,5,6,7,8,9\n"u8).Single().Length == 8);
    Verify(channels.InvalidFrames == 1);
    return Task.CompletedTask;
}

static Task JustFloat()
{
    byte[] official = [0xbf, 0x10, 0x59, 0x3f, 0xb1, 0x02, 0x95, 0x3e,
        0x57, 0xa6, 0x16, 0xbe, 0x7b, 0x4d, 0x7f, 0xbf, 0, 0, 128, 127];
    uint[] reference = [0x3f5910bf, 0x3e9502b1, 0xbe16a657, 0xbf7f4d7b];
    for (int index = 0; index <= official.Length; index++)
    {
        var parser = new StreamParser(WireProtocol.JustFloat);
        var frames = parser.Append(official.AsSpan(0, index));
        frames.AddRange(parser.Append(official[index..].Concat(official).ToArray()));
        Verify(frames.Count == 2 && frames.All(frame => frame.Select(BitConverter.SingleToUInt32Bits).SequenceEqual(reference)));
    }
    byte[] single = [0, 0, 128, 63, 0, 0, 128, 127];
    byte[] nan = [0, 0, 192, 127, 0, 0, 128, 127];
    var recover = new StreamParser(WireProtocol.JustFloat);
    byte[] stream = Enumerable.Repeat((byte)0xaa, 100_000).Concat(single).Concat(nan).Concat(single).ToArray();
    Verify(recover.Append(stream).Single().SequenceEqual(new float[] { 1 }) && recover.InvalidFrames == 2);
    Verify(new StreamParser(WireProtocol.RawData).Append(official).Count == 0);
    return Task.CompletedTask;
}

static Task Samples()
{
    var store = new SampleStore(0.01, 10);
    for (int index = 0; index < 15; index++) store.Add([index == 8 ? 100 : index]);
    Verify(store.FirstTime == 0.05 && Math.Abs(store.LastTime - 0.14) < 1e-12);
    Verify(store.Nearest(0.02) is null && store.Nearest(0.079)?.Values[0] == 100);
    Verify(store.Envelope(0, 0.14, 1)[0].Select(sample => sample.Values[0]).SequenceEqual(new float[] { 5, 100 }));
    Verify(store.Statistics[0] is { Count: 15, Latest: 14, Min: 0, Max: 100, Sum: 197 });
    var longRun = new SampleStore(0.001);
    for (int index = 0; index < 121_000; index++) longRun.Add([1, 2, 3, 4, 5, 6, 7, 8]);
    Verify(longRun.Snapshot().Length == 120_000 && longRun.Snapshot()[0].Index == 1000);
    Verify(longRun.Statistics.All(x => x.Count == 121_000));
    return Task.CompletedTask;
}

static async Task Send()
{
    var schedule = new RepeatSchedule(0, 100);
    Verify(!schedule.TrySend(99, false) && schedule.TrySend(100, false));
    Verify(!schedule.TrySend(200, true) && !schedule.TrySend(450, false) && schedule.Due == 500);
    Verify(schedule.TrySend(500, false) && schedule.Due == 600);
    Verify(Sender.MinimumIntervalMs(200, new SerialOptions(9600, 8, Parity.Odd, 2), false) == 313);
    Verify(Sender.MinimumIntervalMs(17, new SerialOptions(), true) == 170);
    byte[] payload = Enumerable.Range(0, 9_200).Select(i => (byte)i).ToArray();
    var accepted = new List<byte>();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var widths = new List<int>();
    var link = new FakeLink(async (bytes, token) =>
    {
        widths.Add(bytes.Length);
        entered.TrySetResult();
        await release.Task.WaitAsync(token);
        return Math.Min(bytes.Length, 3072);
    });
    var sender = new Sender();
    var running = sender.SendAsync(link, payload, false, bytes => accepted.AddRange(bytes.ToArray()), default);
    await entered.Task;
    Verify((await sender.SendAsync(link, [1], false, _ => { }, default)).Status == SendStatus.Busy);
    release.SetResult();
    Verify(await running == new SendResult(9200, 9200, SendStatus.Completed));
    Verify(accepted.SequenceEqual(payload) && widths.All(size => size <= 4096));
}

static async Task StopSending()
{
    int calls = 0;
    var link = new FakeLink(async (bytes, token) =>
    {
        if (++calls == 1) return 3;
        await Task.Delay(Timeout.Infinite, token);
        return 0;
    });
    var sender = new Sender(TimeSpan.FromMilliseconds(25));
    int accepted = 0;
    var timeout = await sender.SendAsync(link, new byte[18], false, bytes => accepted += bytes.Length, default);
    Verify(timeout.Status == SendStatus.Timeout && timeout.Accepted == 3 && timeout.NotSubmitted == 15 && accepted == 3);
    using var cancel = new CancellationTokenSource();
    var pending = sender.SendAsync(link, [1, 2], false, _ => { }, cancel.Token);
    await cancel.CancelAsync();
    Verify((await pending).Status == SendStatus.Canceled);
    var lengths = new List<int>();
    var now = System.Diagnostics.Stopwatch.StartNew();
    var slow = await sender.SendAsync(new FakeLink((bytes, _) =>
    {
        lengths.Add(bytes.Length);
        return ValueTask.FromResult(bytes.Length);
    }), new byte[34], true, _ => { }, default);
    Verify(slow.Accepted == 34 && lengths.SequenceEqual(new[] { 16, 16, 2 }) && now.ElapsedMilliseconds >= 280);
}

async Task Record()
{
    var before = CultureInfo.CurrentCulture;
    CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
    try
    {
        string directory = Path.Combine(temporary, "captures");
        await using var capture = new Capture(directory);
        await capture.BeginSegmentAsync(WireProtocol.FireWater, 0.01, DemoSignal.Serial);
        capture.Ingest("d:10,"u8.ToArray(), Direction.RX);
        Verify(!Directory.Exists(directory));
        await capture.StartAsync("COM10");
        string folder = Directory.GetDirectories(directory).Single();
        capture.Ingest("2\n2.5,4\n"u8.ToArray(), Direction.RX);
        capture.Ingest("tx"u8.ToArray(), Direction.TX);
        string csv = Path.Combine(temporary, "values.csv");
        string raw = Path.Combine(temporary, "raw.bin");
        string log = Path.Combine(temporary, "log.txt");
        var columns = ChannelOptions.Defaults().Select(x => x.Name).ToArray();
        var pendingExport = capture.ExportAsync(ExportKind.Raw, raw, columns);
        await capture.ExportAsync(ExportKind.Csv, csv, columns);
        await capture.ExportAsync(ExportKind.Log, log, columns);
        capture.Ingest("5,6\n"u8.ToArray(), Direction.RX);
        await pendingExport;
        await capture.StopAsync();
        capture.Ingest("7,8\n"u8.ToArray(), Direction.RX);
        var state = await capture.SnapshotAsync(true);
        Verify(File.ReadAllBytes(raw).AsSpan().SequenceEqual("2\n2.5,4\n"u8));
        Verify(File.ReadAllBytes(Path.Combine(folder, "rx.bin")).AsSpan().SequenceEqual("2\n2.5,4\n5,6\n"u8));
        Verify(File.ReadAllBytes(csv).AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }));
        string[] csvLines = File.ReadAllLines(csv);
        Verify(csvLines.Length == 2 && csvLines[0].StartsWith("time_s,\"CH1\",") && csvLines[1].StartsWith("0.01,2.5,4.0,"));
        Verify(File.ReadAllText(log).Contains(" TX 74 78\n") &&
            File.ReadAllText(Path.Combine(folder, "metadata.json")).Contains("COM10"));
        Verify(state.Wave!.Count == 4 && state.Sent == 2 && !state.Recording);
    }
    finally { CultureInfo.CurrentCulture = before; }
}

async Task ContinuousCapture()
{
    string directory = Path.Combine(temporary, "continuous-capture");
    await using var capture = new Capture(directory);
    await capture.BeginSegmentAsync(WireProtocol.FireWater, 0.001, DemoSignal.Serial);
    await capture.StartAsync("COM10");
    byte[] chunk = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("d:1,2,3,4,5,6,7,8\n", 500)));
    for (int batch = 0; batch < 40; batch++) Verify(capture.Ingest(chunk, Direction.RX));
    await capture.FreezeAsync(true);
    var first = await capture.SnapshotAsync(true, 30, 30, 350, 1.1, 3.5);
    for (int batch = 0; batch < 6; batch++) Verify(capture.Ingest(chunk, Direction.RX));
    var second = await capture.SnapshotAsync(true, 30, 30, 350, 1.1, 3.5);
    Verify(second is { Error: null, Dropped: 0, Recording: true });
    Verify(second.Received == chunk.Length * 46 && second.Rows.Length == 1600);
    var frozen = first.Wave ?? throw new InvalidOperationException("missing initial wave snapshot");
    var current = second.Wave ?? throw new InvalidOperationException("missing current wave snapshot");
    Verify(frozen.Count == 20_000 && current.Count == 23_000);
    for (int channel = 0; channel < 8; channel++)
    {
        Verify(frozen.Series[channel].SequenceEqual(current.Series[channel]),
            $"frozen channel {channel} changed while live capture continued");
        Verify(current.Stats[channel].Count == 23_000 &&
            current.Stats[channel].Latest == channel + 1);
    }
    Verify(current.Cursors[0]!.Values.SequenceEqual(new float[] { 1, 2, 3, 4, 5, 6, 7, 8 }));

    var columns = ChannelOptions.Defaults().Select(x => x.Name).ToArray();
    string raw = Path.Combine(temporary, "continuous.bin");
    string csv = Path.Combine(temporary, "continuous.csv");
    await capture.ExportAsync(ExportKind.Raw, raw, columns);
    await capture.ExportAsync(ExportKind.Csv, csv, columns);
    byte[] bytes = File.ReadAllBytes(raw);
    Verify(bytes.Length == chunk.Length * 46);
    for (int batch = 0; batch < 46; batch++)
        Verify(bytes.AsSpan(batch * chunk.Length, chunk.Length).SequenceEqual(chunk));
    string[] lines = File.ReadAllLines(csv);
    Verify(lines.Length == 23_001 && lines[1] == "0.0,1.0,2.0,3.0,4.0,5.0,6.0,7.0,8.0");
    for (int index = 1; index < lines.Length; index++)
    {
        string[] values = lines[index].Split(',');
        Verify(values.Length == 9);
        Verify(Math.Abs(double.Parse(values[0], CultureInfo.InvariantCulture) - (index - 1) * 0.001) < 1e-10);
        for (int channel = 1; channel <= 8; channel++)
            Verify(float.Parse(values[channel], CultureInfo.InvariantCulture) == channel);
    }

    capture.Ingest("partial"u8.ToArray(), Direction.RX);
    await capture.BeginSegmentAsync(WireProtocol.JustFloat, 0.01, DemoSignal.Serial);
    capture.Ingest(new byte[] { 0, 0, 128, 63, 0, 0, 128, 127 }, Direction.RX);
    var switched = await capture.SnapshotAsync(true);
    Verify(switched.Wave!.Count == 1 && switched.Wave.Stats[0].Latest == 1 && switched.Invalid == 0);
    await capture.StopAsync();
}

async Task CaptureLimits()
{
    await using var backlog = new Capture(Path.Combine(temporary, "unused"), backlogLimit: 64);
    Verify(!backlog.Ingest(new byte[65], Direction.RX));
    Verify(!backlog.Ingest(new byte[4], Direction.RX));
    Verify((await backlog.SnapshotAsync()).Dropped == 69);
    await backlog.AcknowledgeBacklogAsync();
    Verify(backlog.Ingest(new byte[4], Direction.RX));
    Verify((await backlog.SnapshotAsync()).Received == 4);
    await using var quota = new Capture(Path.Combine(temporary, "quota"), 200);
    await quota.StartAsync("COM1");
    quota.Ingest(new byte[80], Direction.RX);
    var state = await quota.SnapshotAsync();
    Verify(state.Error is not null && !state.Recording && state.Received == 80);
    string badPath = Path.Combine(temporary, "blocked");
    File.WriteAllText(badPath, "file");
    await using var disk = new Capture(badPath);
    await disk.StartAsync("COM2");
    disk.Ingest("available"u8.ToArray(), Direction.RX);
    Verify((await disk.SnapshotAsync()) is { Error: not null, Received: 9, Recording: false });
}

Task Portable()
{
    string mac = Path.Combine(temporary, "mac.json");
    string portable = Path.Combine(temporary, "export.json");
    string local = Path.Combine(temporary, "settings.json");
    File.WriteAllText(mac, """
        {"name":"Probe","serial":{"baud":115200,"dataBits":8,"parity":"Even","stopBits":1,"hardwareFlow":true},
         "device":"/dev/cu.usb","usbIdentity":"local","mode":"FireWater","format":"HEX",
         "ending":"CRLF","espReset":{"enabled":true}}
        """);
    var imported = Configuration.Import(mac, []);
    Verify(imported.Settings.Serial is { Parity: Parity.Even, Flow: FlowControl.RtsCts } && imported.Settings.Mode == "FireWater");
    var second = Configuration.Import(mac, [imported]);
    Verify(second.Id != imported.Id && second.Name == "Probe（副本）");
    Configuration.Export(portable, second);
    var roundTrip = Configuration.Import(portable, []);
    Verify(roundTrip.Settings.Extra!.ContainsKey("espReset") && roundTrip.Settings.Extra!.ContainsKey("device") == false);
    Verify(!File.ReadAllText(portable).Contains("/dev/cu.usb"));
    Configuration.Save(local, new LocalSettings { Current = roundTrip.Settings, Port = "COM10", Profiles = [roundTrip] });
    Verify(Configuration.Load(local) is { Port: "COM10", Profiles.Count: 1 });
    File.WriteAllText(mac, """{"profile":{"name":"bad","settings":{"serial":{"baud":0}}}}""");
    Reject<InvalidDataException>(() => Configuration.Import(mac, []));
    Verify(Configuration.Load(local).Port == "COM10");
    return Task.CompletedTask;
}

sealed class FakeLink(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<int>> write) : ISerialLink
{
    public ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken token) => ValueTask.FromResult(0);
    public ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token) => write(bytes, token);
    public void SetLines(bool dtr, bool rts) { }
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
