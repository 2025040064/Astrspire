using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using Astrspire.Core;

namespace Astrspire.Serial;

public sealed class WavePlot : FrameworkElement
{
    private static readonly Brush Background = BrushOf(0x18161f);
    private static readonly Brush Labels = BrushOf(0xb8afc8);
    private static readonly Pen Grid = PenOf(0x6a6575, 0.6);
    private static readonly Pen[] CursorPens = [PenOf(0xffbf69, 1.2), PenOf(0x69bdf6, 1.2)];
    private static readonly Typeface Font = new("Segoe UI");
    private WaveFrame? state;
    private ChannelOptions[] channels = ChannelOptions.Defaults();
    private bool automatic = true;
    private double min = -1, max = 1;
    private double? cursorA, cursorB;
    private Point? drag;

    public event Action<double>? CursorPlaced;
    public event Action<double, double>? ViewChanged;

    public void Update(WaveFrame snapshot, ChannelOptions[] settings, bool auto, double yMin, double yMax, double? a, double? b)
    {
        (state, channels, automatic, min, max, cursorA, cursorB) = (snapshot, settings, auto, yMin, yMax, a, b);
        InvalidateVisual();
    }

    private Rect Chart => new(63, 18, Math.Max(1, ActualWidth - 77), Math.Max(1, ActualHeight - 50));

    protected override void OnRender(DrawingContext context)
    {
        if (ActualWidth < 80 || ActualHeight < 58) return;
        context.DrawRoundedRectangle(Background, null, new Rect(0, 0, ActualWidth, ActualHeight), 5, 5);
        var rect = Chart;
        var snapshot = state;
        double low = min, high = max;
        if (automatic)
        {
            low = double.PositiveInfinity;
            high = double.NegativeInfinity;
            if (snapshot is not null)
            {
                foreach (var channel in channels.Where(x => x.Shown))
                {
                    foreach (var sample in snapshot.Series[channel.Id])
                    {
                        double value = sample.Values[channel.Id];
                        low = Math.Min(low, value);
                        high = Math.Max(high, value);
                    }
                }
            }
            if (!double.IsFinite(low)) (low, high) = (-1, 1);
            double padding = low == high ? Math.Max(0.5, Math.Abs(low) * 0.05) : (high - low) * 0.08;
            low -= padding;
            high += padding;
        }

        double start = snapshot?.Start ?? 0;
        double end = snapshot?.End ?? 10;
        for (int index = 0; index <= 5; index++)
        {
            double y = rect.Top + rect.Height * index / 5;
            double value = high - (high - low) * index / 5;
            context.DrawLine(Grid, new(rect.Left, y), new(rect.Right, y));
            Text(context, value.ToString("G5", CultureInfo.InvariantCulture), 7, y - 8, Labels);
        }
        int steps = Math.Max(2, (int)(rect.Width / 100));
        for (int index = 0; index <= steps; index++)
        {
            double x = rect.Left + rect.Width * index / steps;
            context.DrawLine(Grid, new(x, rect.Top), new(x, rect.Bottom));
            string text = (start + (end - start) * index / steps).ToString("0.######", CultureInfo.InvariantCulture);
            Text(context, text, x - (index == steps ? 32 : 0), rect.Bottom + 4, Labels);
        }
        Text(context, "s", rect.Right + 3, rect.Bottom + 4, Labels);
        if (snapshot is null) return;
        if (snapshot.Count == 0)
        {
            Text(context, "连接串口并选择协议，或选择内置信号", rect.Left + 10, rect.Top + 10, Labels);
            return;
        }

        context.PushClip(new RectangleGeometry(rect));
        double Position(double time) => rect.Left + (time - start) / (end - start) * rect.Width;
        int legend = 0;
        foreach (var channel in channels.Where(x => x.Shown))
        {
            var points = snapshot.Series[channel.Id];
            if (points.Length == 0) continue;
            var pen = PenOf(channel.Rgb, 1.4);
            var geometry = new StreamGeometry();
            Point PointOf(Sample sample) => new(Position(sample.Time),
                rect.Bottom - (sample.Values[channel.Id] - low) / (high - low) * rect.Height);
            using (var writer = geometry.Open())
            {
                writer.BeginFigure(PointOf(points[0]), false, false);
                foreach (var sample in points.Skip(1)) writer.LineTo(PointOf(sample), true, false);
            }
            context.DrawGeometry(null, pen, geometry);
            if (points.Length == 1) context.DrawEllipse(pen.Brush, null, PointOf(points[0]), 2, 2);
            string label = channel.Unit.Length == 0 ? channel.Name : $"{channel.Name} · {channel.Unit}";
            double legendWidth = Math.Max(1, rect.Width / channels.Count(x => x.Shown));
            double legendLeft = rect.Left + 4 + legend++ * legendWidth;
            context.PushClip(new RectangleGeometry(new Rect(legendLeft, rect.Top, legendWidth - 1, 19)));
            Text(context, label, legendLeft, rect.Top + 1, pen.Brush);
            context.Pop();
        }
        var cursors = new[] { cursorA, cursorB };
        for (int index = 0; index < cursors.Length; index++)
        {
            if (cursors[index] is not { } time || time < start || time > end) continue;
            double x = Position(time);
            context.DrawLine(CursorPens[index], new(x, rect.Top), new(x, rect.Bottom));
            Text(context, index == 0 ? "A" : "B", x + 3, rect.Top + 18, CursorPens[index].Brush);
        }
        context.Pop();
    }

    private void Text(DrawingContext context, string value, double x, double y, Brush brush) =>
        context.DrawText(new FormattedText(value, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            Font, 11, brush, VisualTreeHelper.GetDpi(this).PixelsPerDip), new Point(x, y));

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        if (Chart.Contains(e.GetPosition(this)))
        {
            drag = e.GetPosition(this);
            CaptureMouse();
            e.Handled = true;
        }
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        if (drag is not { } origin) return;
        drag = null;
        ReleaseMouseCapture();
        if (state is not { } view) return;
        double duration = view.End - view.Start;
        double difference = (e.GetPosition(this).X - origin.X) / Chart.Width;
        if (Math.Abs(difference * Chart.Width) < 5)
            CursorPlaced?.Invoke(view.Start + (origin.X - Chart.Left) / Chart.Width * duration);
        else
            ViewChanged?.Invoke(Math.Clamp(view.End - difference * duration,
                view.AvailableStart + duration, Math.Max(view.AvailableEnd, view.AvailableStart + duration)), duration);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        var rect = Chart;
        if (state is not { } view || !rect.Contains(e.GetPosition(this))) return;
        double duration = view.End - view.Start;
        double changed = Math.Clamp(duration * Math.Pow(0.8, e.Delta / 120.0), 0.05, 3600);
        double fraction = (e.GetPosition(this).X - rect.Left) / rect.Width;
        double end = view.Start + fraction * duration + (1 - fraction) * changed;
        ViewChanged?.Invoke(Math.Clamp(end, view.AvailableStart + changed,
            Math.Max(view.AvailableEnd, view.AvailableStart + changed)), changed);
        e.Handled = true;
    }

    private static SolidColorBrush BrushOf(uint rgb)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return brush;
    }

    private static Pen PenOf(uint rgb, double width)
    {
        var pen = new Pen(BrushOf(rgb), width);
        pen.Freeze();
        return pen;
    }
}
