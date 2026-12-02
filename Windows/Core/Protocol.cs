using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace Astrspire.Core;

public enum WireProtocol { RawData, FireWater, JustFloat }
public enum SendFormat { Text, Hex }
public enum LineEnding { None, CR, LF, CRLF }

public static class ByteCodec
{
    public const int MaxPayload = 65_536;
    public static string Hex(ReadOnlySpan<byte> bytes) => BitConverter.ToString(bytes.ToArray()).Replace('-', ' ');

    public static byte[] Payload(string text, SendFormat format, LineEnding ending)
    {
        ReadOnlySpan<byte> suffix = ending switch
        {
            LineEnding.CR => "\r"u8,
            LineEnding.LF => "\n"u8,
            LineEnding.CRLF => "\r\n"u8,
            _ => []
        };
        int limit = MaxPayload - suffix.Length;
        byte[] data;
        if (format == SendFormat.Hex)
        {
            var bytes = new List<byte>();
            int high = -1;
            foreach (char digit in text)
            {
                if (char.IsWhiteSpace(digit))
                {
                    if (high >= 0) throw InvalidHex();
                    continue;
                }
                int nibble = digit switch
                {
                    >= '0' and <= '9' => digit - '0',
                    >= 'A' and <= 'F' => digit - 'A' + 10,
                    >= 'a' and <= 'f' => digit - 'a' + 10,
                    _ => -1
                };
                if (nibble < 0) throw InvalidHex();
                if (high < 0) high = nibble;
                else
                {
                    if (bytes.Count == limit) throw TooLong();
                    bytes.Add((byte)((high << 4) | nibble));
                    high = -1;
                }
            }
            if (high >= 0) throw InvalidHex();
            data = new byte[bytes.Count + suffix.Length];
            bytes.CopyTo(data);
        }
        else
        {
            int length = Encoding.UTF8.GetByteCount(text);
            if (length > limit) throw TooLong();
            data = new byte[length + suffix.Length];
            Encoding.UTF8.GetBytes(text, data);
        }
        if (data.Length == 0) throw new FormatException("请输入要发送的数据。");
        suffix.CopyTo(data.AsSpan(data.Length - suffix.Length));
        return data;
    }

    private static FormatException InvalidHex() => new("HEX 必须由完整的两位字节组成，例如 AA 55 01。");
    private static FormatException TooLong() => new("单次发送最多 64 KiB，包含换行。");
}

public sealed class StreamingUtf8
{
    private readonly Decoder decoder = new UTF8Encoding(false, false).GetDecoder();

    public string Append(ReadOnlySpan<byte> bytes, bool flush = false)
    {
        var characters = new char[bytes.Length + 2];
        int count = decoder.GetChars(bytes, characters, flush);
        return new string(characters, 0, count);
    }

    public void Reset() => decoder.Reset();
}

public sealed class StreamParser(WireProtocol mode, int lineLimit = 4096)
{
    private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
    private readonly byte[] frame = new byte[mode == WireProtocol.FireWater ? Math.Max(1, lineLimit) : 36];
    private int length;
    private bool overflow;
    private bool alreadyStarted;
    private uint tail;
    private int tailLength;
    public int InvalidFrames { get; private set; }

    public void MarkRecordBoundary() => alreadyStarted = length > 0 || overflow || tailLength > 0;

    public List<float[]> Append(ReadOnlySpan<byte> bytes, List<int>? recordIndices = null)
    {
        var result = new List<float[]>();
        if (mode == WireProtocol.RawData) return result;
        foreach (byte value in bytes)
        {
            if (mode == WireProtocol.FireWater)
            {
                if (value == 10)
                {
                    int before = result.Count;
                    if (!overflow) AddLine(result);
                    if (!alreadyStarted && result.Count > before) recordIndices?.Add(before);
                    ResetFrame();
                }
                else AppendByte(value);
            }
            else
            {
                tail = (tail << 8) | value;
                tailLength = Math.Min(4, tailLength + 1);
                AppendByte(value);
                if (tailLength != 4 || tail != 0x0000807F) continue;
                int before = result.Count;
                if (!overflow) AddBinary(result);
                if (!alreadyStarted && result.Count > before) recordIndices?.Add(before);
                ResetFrame();
            }
        }
        return result;
    }

    private void ResetFrame()
    {
        length = tailLength = 0;
        tail = 0;
        overflow = false;
        alreadyStarted = false;
    }

    private void AppendByte(byte value)
    {
        if (overflow) return;
        if (length < frame.Length) frame[length++] = value;
        else
        {
            overflow = true;
            InvalidFrames++;
        }
    }

    private void AddLine(List<float[]> output)
    {
        if (!frame.AsSpan(0, length).ContainsAnyExcept((byte)13, (byte)32, (byte)9)) return;
        string text;
        try { text = StrictUtf8.GetString(frame, 0, length); }
        catch (DecoderFallbackException) { InvalidFrames++; return; }
        var parts = text.Split(':');
        if (parts.Length > 1 && parts[^2].Trim() == "image")
        {
            InvalidFrames++;
            return;
        }
        var fields = parts[^1].Split(',');
        if (fields.Length > 8) { InvalidFrames++; return; }
        var values = new float[fields.Length];
        for (int index = 0; index < fields.Length; index++)
        {
            if (!fields[index].Contains('\0') &&
                float.TryParse(fields[index].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out values[index]) &&
                float.IsFinite(values[index])) continue;
            InvalidFrames++;
            return;
        }
        output.Add(values);
    }

    private void AddBinary(List<float[]> output)
    {
        int size = length - 4;
        if (size < 4 || size % 4 != 0) { InvalidFrames++; return; }
        var values = new float[size / 4];
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = BinaryPrimitives.ReadSingleLittleEndian(frame.AsSpan(index * 4));
            if (float.IsFinite(values[index])) continue;
            InvalidFrames++;
            return;
        }
        output.Add(values);
    }
}
