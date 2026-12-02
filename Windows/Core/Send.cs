using System.Text.Json;
using System.Text.Json.Serialization;

namespace Astrspire.Core;

public enum Parity { None, Odd, Even }
public enum FlowControl { None, RtsCts }
public record SerialOptions(int Baud = 115200, int DataBits = 8, Parity Parity = Parity.None,
    int StopBits = 1, FlowControl Flow = FlowControl.None, bool Dtr = false, bool Rts = false)
{
    [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; init; }
}
public record SerialDevice(string Port, string Name, string? Identity)
{
    public string Display => string.IsNullOrEmpty(Name) ? Port : $"{Port} · {Name}";
}

public interface ISerialLink : IAsyncDisposable
{
    ValueTask<int> ReadAsync(Memory<byte> bytes, CancellationToken cancellation);
    ValueTask<int> WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation);
    void SetLines(bool dtr, bool rts);
}

public enum SendStatus { Completed, Busy, Canceled, Timeout, Failed }
public readonly record struct SendResult(int Requested, int Accepted, SendStatus Status, string? Error = null)
{
    public int NotSubmitted => Requested - Accepted;
}

public sealed class RepeatSchedule(long start, int interval)
{
    public long Due { get; private set; } = start + interval;

    public bool TrySend(long now, bool busy)
    {
        if (now < Due) return false;
        long missed = (now - Due) / interval;
        Due += (missed + 1) * interval;
        return missed == 0 && !busy;
    }
}

public sealed class Sender(TimeSpan? noProgressTimeout = null)
{
    private readonly TimeSpan timeout = noProgressTimeout ?? TimeSpan.FromSeconds(2);
    private int sending;
    public bool IsSending => Volatile.Read(ref sending) != 0;
    public const int MaxIntervalMs = 3_600_000;

    public static int MinimumIntervalMs(int bytes, SerialOptions options, bool slow)
    {
        int bits = 1 + options.DataBits + (options.Parity == Parity.None ? 0 : 1) + options.StopBits;
        int transmission = Math.Max(20, (int)Math.Ceiling(bytes * bits * 1250.0 / options.Baud));
        return transmission + (slow ? 150 * Math.Max(0, (bytes + 15) / 16 - 1) : 0);
    }

    public async Task<SendResult> SendAsync(ISerialLink link, byte[] payload, bool slow,
        Action<ReadOnlyMemory<byte>> accepted, CancellationToken cancellation)
    {
        if (payload.Length is 0 or > ByteCodec.MaxPayload) throw new ArgumentOutOfRangeException(nameof(payload));
        if (Interlocked.Exchange(ref sending, 1) != 0) return new(payload.Length, 0, SendStatus.Busy);
        int submitted = 0;
        try
        {
            while (submitted < payload.Length)
            {
                var chunk = payload.AsMemory(submitted, Math.Min(slow ? 16 : 4096, payload.Length - submitted));
                using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                stall.CancelAfter(timeout);
                while (!chunk.IsEmpty)
                {
                    stall.Token.ThrowIfCancellationRequested();
                    int count = await link.WriteAsync(chunk, stall.Token).ConfigureAwait(false);
                    if (count < 0 || count > chunk.Length)
                        throw new IOException("驱动返回了无效的写入字节数。");
                    if (count == 0)
                    {
                        await Task.Delay(5, stall.Token).ConfigureAwait(false);
                        continue;
                    }
                    submitted += count;
                    accepted(chunk[..count]);
                    chunk = chunk[count..];
                    stall.CancelAfter(timeout);
                }
                if (slow && submitted < payload.Length)
                    await Task.Delay(150, cancellation).ConfigureAwait(false);
            }
            return new(payload.Length, submitted, SendStatus.Completed);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            return new(payload.Length, submitted, SendStatus.Canceled);
        }
        catch (OperationCanceledException)
        {
            return new(payload.Length, submitted, SendStatus.Timeout, "驱动写入无进展，已停止发送。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return new(payload.Length, submitted, SendStatus.Failed, error.Message);
        }
        finally { Volatile.Write(ref sending, 0); }
    }
}
