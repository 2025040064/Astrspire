using System.Text.Json;
using System.Text.Json.Serialization;

namespace Astrspire.Core;

public sealed record ChannelOptions(int Id, string Name, string Unit, bool Shown, uint Rgb)
{
    public static ChannelOptions[] Defaults() => new uint[]
        { 0x34b8f3, 0x32c79c, 0xf9ae42, 0xda74eb, 0xff6767, 0x758aff, 0xb4cf46, 0x38d5d4 }
        .Select((color, index) => new ChannelOptions(index, $"CH{index + 1}", "", true, color)).ToArray();
}

public sealed record SavedCommand(Guid Id, string Title, string Text, string Format, string Ending);

public sealed record WorkOptions
{
    public SerialOptions Serial { get; init; } = new();
    public bool Reconnect { get; init; }
    public string Mode { get; init; } = "RawData";
    public double SampleMs { get; init; } = 10;
    public double WindowSeconds { get; init; } = 10;
    public bool HexLog { get; init; }
    public bool Timestamps { get; init; } = true;
    public bool Scroll { get; init; } = true;
    public bool AutoY { get; init; } = true;
    public double YMin { get; init; } = -1;
    public double YMax { get; init; } = 1;
    public bool Slow { get; init; }
    public int RepeatMs { get; init; } = 1000;
    public string Format { get; init; } = "UTF-8";
    public string Ending { get; init; } = "无";
    public ChannelOptions[] Channels { get; init; } = ChannelOptions.Defaults();
    public List<SavedCommand> Commands { get; init; } = [];
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }

    public static bool IsFormat(string value) => value is "UTF-8" or "HEX" or "Text" or "Hex";
    public static SendFormat ParseFormat(string value) => value is "HEX" or "Hex" ? SendFormat.Hex : SendFormat.Text;
    public static bool IsEnding(string value) => value is "无" or "None" or "CR" or "LF" or "CRLF";
    public static LineEnding ParseEnding(string value) => Enum.TryParse<LineEnding>(value, out var ending) ? ending : LineEnding.None;
}

public sealed record Profile(Guid Id, string Name, WorkOptions Settings)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
    public override string ToString() => Name;
}

public sealed record LocalSettings
{
    public WorkOptions Current { get; init; } = new();
    public string? Port { get; init; }
    public string? DeviceIdentity { get; init; }
    public List<Profile> Profiles { get; init; } = [];
    public List<SavedCommand> History { get; init; } = [];
}

public static class Configuration
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };
    private const int FileLimit = 4 * 1024 * 1024;
    private static readonly string[] LocalKeys = ["port", "device", "usbIdentity", "deviceIdentity", "portName",
        "comPort", "devicePath", "usbSerial", "selectedPort", "lastPort", "id"];

    public static LocalSettings Load(string path)
    {
        if (!File.Exists(path)) return new();
        try
        {
            var value = JsonSerializer.Deserialize<LocalSettings>(Read(path), Json) ?? throw Invalid();
            Validate(value.Current);
            if (value.Profiles is null || value.History is null) throw Invalid();
            foreach (var item in value.Profiles)
            {
                if (item is null || string.IsNullOrWhiteSpace(item.Name)) throw Invalid();
                Validate(item.Settings);
            }
            return value with { History = value.History.Where(IsCommand).Take(20).ToList() };
        }
        catch (JsonException e) { throw new InvalidDataException("本机设置 JSON 无效。", e); }
    }

    public static void Save(string path, LocalSettings value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        if (bytes.Length > FileLimit) throw new IOException("本机设置超过 4 MiB，请减少预设或快捷指令。");
        AtomicWrite(path, bytes);
    }

    public static void Export(string path, Profile profile)
    {
        var work = StripLocal(profile.Settings);
        var serialExtra = work.Serial.Extra ?? [];
        serialExtra["hardwareFlow"] = JsonSerializer.SerializeToElement(work.Serial.Flow == FlowControl.RtsCts);
        var clean = profile with
        {
            Settings = work with { Serial = work.Serial with { Extra = serialExtra } },
            Extra = StripLocal(profile.Extra)
        };
        var json = JsonSerializer.SerializeToUtf8Bytes(new { schemaVersion = 1, profile = clean }, Json);
        if (json.Length > FileLimit) throw new IOException("预设文件最多 4 MiB。");
        AtomicWrite(path, json);
    }

    public static Profile Import(string path, IEnumerable<Profile> existing)
    {
        try
        {
            using var document = JsonDocument.Parse(Read(path));
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            if (root.TryGetProperty("schemaVersion", out var version) &&
                (!version.TryGetInt32(out int number) || number != 1)) throw Invalid();
            if (root.TryGetProperty("profile", out var profile)) root = profile;
            if (root.ValueKind != JsonValueKind.Object) throw Invalid();
            bool wrapped = root.TryGetProperty("settings", out var settings);
            if (!wrapped && !root.TryGetProperty("serial", out _) && !root.TryGetProperty("mode", out _)) throw Invalid();
            var options = (wrapped ? settings : root).Deserialize<WorkOptions>(Json) ?? throw Invalid();
            Validate(options);
            string original = root.TryGetProperty("name", out var label) && label.ValueKind == JsonValueKind.String
                ? label.GetString()!.Trim() : Path.GetFileNameWithoutExtension(path);
            if (original.Length is < 1 or > 100) throw Invalid();
            string name = original;
            var names = existing.Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            for (int index = 1; names.Contains(name); index++)
                name = index == 1 ? $"{original}（副本）" : $"{original}（副本 {index}）";
            var extras = wrapped ? root.EnumerateObject()
                .Where(x => x.Name is not ("settings" or "id" or "name"))
                .ToDictionary(x => x.Name, x => x.Value.Clone()) : null;
            return new Profile(Guid.NewGuid(), name, StripLocal(options)) { Extra = StripLocal(extras) };
        }
        catch (JsonException e) { throw new InvalidDataException("预设 JSON 无效。", e); }
        catch (InvalidOperationException e) { throw new InvalidDataException("预设字段格式无效。", e); }
    }

    private static WorkOptions StripLocal(WorkOptions value)
    {
        var serial = value.Serial;
        var extra = StripLocal(serial.Extra);
        if (extra is not null && extra.Remove("hardwareFlow", out var legacy) &&
            legacy.ValueKind is JsonValueKind.True or JsonValueKind.False)
            serial = serial with { Flow = legacy.GetBoolean() ? FlowControl.RtsCts : FlowControl.None };
        return value with { Extra = StripLocal(value.Extra), Serial = serial with { Extra = extra } };
    }

    private static Dictionary<string, JsonElement>? StripLocal(Dictionary<string, JsonElement>? extras)
        => extras?.Where(x => !LocalKeys.Contains(x.Key, StringComparer.OrdinalIgnoreCase))
                  .ToDictionary(pair => pair.Key, pair => pair.Value);

    private static byte[] Read(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > FileLimit) throw new InvalidDataException("设置或预设文件最多 4 MiB。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static void AtomicWrite(string path, byte[] bytes)
    {
        string folder = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(folder);
        string temporary = Path.Combine(folder, $".{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    private static bool IsCommand(SavedCommand? value) => value is not null && value.Title is not null &&
        value.Text is not null && WorkOptions.IsFormat(value.Format) && WorkOptions.IsEnding(value.Ending);

    private static void Validate(WorkOptions value)
    {
        if (value is null || value.Serial is null || value.Serial.Baud is < 50 or > 12_000_000 ||
            value.Serial.DataBits is < 5 or > 8 || value.Serial.StopBits is < 1 or > 2 ||
            !Enum.IsDefined(value.Serial.Parity) || !Enum.IsDefined(value.Serial.Flow) ||
            value.Mode is not ("RawData" or "FireWater" or "JustFloat") ||
            !WorkOptions.IsFormat(value.Format) || !WorkOptions.IsEnding(value.Ending) ||
            !double.IsFinite(value.SampleMs) || value.SampleMs is < 0.001 or > 60_000 ||
            !double.IsFinite(value.WindowSeconds) || value.WindowSeconds is < 0.05 or > 3600 ||
            value.RepeatMs is < 20 or > Sender.MaxIntervalMs ||
            !double.IsFinite(value.YMin) || !double.IsFinite(value.YMax) || value.YMin >= value.YMax ||
            value.Channels is not { Length: 8 } ||
            value.Channels.Where((channel, index) => channel is null || channel.Id != index ||
                string.IsNullOrWhiteSpace(channel.Name) || channel.Unit is null || channel.Rgb > 0xffffff).Any() ||
            value.Commands is null || value.Commands.Any(command => !IsCommand(command))) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("预设的结构或参数无效。");
}
