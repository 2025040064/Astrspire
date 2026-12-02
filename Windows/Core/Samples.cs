namespace Astrspire.Core;

public sealed record Sample(long Index, double Time, float[] Values);
public record ChannelStat(long Count, float Latest, float Min, float Max, double Sum)
{
    public double? Mean => Count == 0 ? null : Sum / Count;

    public ChannelStat Add(float value) => new(Count + 1, value,
        Count == 0 ? value : Math.Min(Min, value), Count == 0 ? value : Math.Max(Max, value), Sum + value);
}

public sealed class SampleStore(double interval, int capacity = 120_000)
{
    private readonly Sample?[] ring = new Sample?[Math.Max(1, capacity)];
    private readonly ChannelStat[] stats = Enumerable.Repeat(new ChannelStat(0, 0, 0, 0, 0), 8).ToArray();
    public double Interval { get; } = double.IsFinite(interval) && interval > 0 ? interval : 0.01;
    public long Count { get; private set; }
    public double FirstTime => Math.Max(0, Count - ring.Length) * Interval;
    public double LastTime => Math.Max(0, Count - 1) * Interval;
    public ChannelStat[] Statistics => (ChannelStat[])stats.Clone();

    public Sample Add(float[] values)
    {
        var sample = new Sample(Count, Count * Interval, values.Length <= 8 ? values : values[..8]);
        ring[Count % ring.Length] = sample;
        Count++;
        for (int index = 0; index < sample.Values.Length; index++)
            if (float.IsFinite(sample.Values[index])) stats[index] = stats[index].Add(sample.Values[index]);
        return sample;
    }

    public Sample? Nearest(double time)
    {
        if (Count == 0 || !double.IsFinite(time) || time < FirstTime || time > LastTime) return null;
        return ring[(long)Math.Round(time / Interval, MidpointRounding.AwayFromZero) % ring.Length];
    }

    public Sample[] Snapshot()
    {
        long first = Math.Max(0, Count - ring.Length);
        var values = new Sample[Count - first];
        for (long index = first; index < Count; index++) values[index - first] = ring[index % ring.Length]!;
        return values;
    }

    public Sample[][] Envelope(double start, double end, int width, Sample[]? frozen = null)
    {
        var lanes = Enumerable.Range(0, 8).Select(_ => new List<Sample>()).ToArray();
        long count = frozen is null ? Count : frozen.Length;
        if (count == 0 || end <= start) return lanes.Select(x => x.ToArray()).ToArray();
        long first = frozen is null ? Math.Max(0, Count - ring.Length) : frozen[0].Index;
        long last = frozen is null ? Count - 1 : frozen[^1].Index;
        long from = Math.Max(first, (long)Math.Floor(Math.Max(0, start) / Interval));
        long through = Math.Min(last, (long)Math.Ceiling(Math.Max(0, end) / Interval));
        if (from > through) return lanes.Select(x => x.ToArray()).ToArray();
        int buckets = Math.Clamp(width, 1, 3000);
        long step = Math.Max(1, (through - from + buckets) / buckets);
        var lows = new Sample?[8];
        var highs = new Sample?[8];
        for (long lower = from; lower <= through; lower += step)
        {
            Array.Clear(lows);
            Array.Clear(highs);
            for (long row = lower; row <= Math.Min(through, lower + step - 1); row++)
            {
                var sample = frozen is null ? ring[row % ring.Length]! : frozen[row - first];
                for (int channel = 0; channel < sample.Values.Length; channel++)
                {
                    float value = sample.Values[channel];
                    if (lows[channel] is not { } low || value < low.Values[channel]) lows[channel] = sample;
                    if (highs[channel] is not { } high || value >= high.Values[channel]) highs[channel] = sample;
                }
            }
            for (int channel = 0; channel < 8; channel++)
            {
                if (lows[channel] is not { } low || highs[channel] is not { } high) continue;
                if (low.Index > high.Index) (low, high) = (high, low);
                lanes[channel].Add(low);
                if (low != high) lanes[channel].Add(high);
            }
        }
        return lanes.Select(x => x.ToArray()).ToArray();
    }
}
