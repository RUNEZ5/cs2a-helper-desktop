using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace CS2A.Helper.Desktop.UI;

public sealed class StarfieldBackground : FrameworkElement
{
    private readonly (double X, double Y, double R, double Phase, byte A)[] _stars;
    private readonly DispatcherTimer _twinkle;
    private double _phase;
    public StarfieldBackground()
    {
        IsHitTestVisible = false;
        var random = new Random(0xC52A);
        _stars = Enumerable.Range(0, 260).Select(_ => (random.NextDouble(), random.NextDouble(), .45 + random.NextDouble() * 1.15, random.NextDouble() * Math.PI * 2, (byte)(48 + random.Next(150)))).ToArray();
        _twinkle = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
        _twinkle.Tick += (_, _) => { _phase += .09; InvalidateVisual(); };
        Loaded += (_, _) => _twinkle.Start();
        Unloaded += (_, _) => _twinkle.Stop();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var rect = new Rect(RenderSize);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(8, 8, 11), Color.FromRgb(18, 19, 25), 72), null, rect);
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(34, 91, 137, 190), 0));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 45, 70, 105), 1));
        dc.DrawEllipse(glow, null, new Point(rect.Width * .78, rect.Height * .12), rect.Width * .48, rect.Height * .43);
        foreach (var star in _stars)
        {
            var twinkle = .62 + .38 * Math.Sin(_phase + star.Phase);
            var alpha = (byte)Math.Clamp(star.A * twinkle, 12, 210);
            var brush = new SolidColorBrush(Color.FromArgb(alpha, 202, 222, 245));
            brush.Freeze();
            dc.DrawEllipse(brush, null, new Point(star.X * rect.Width, star.Y * rect.Height), star.R, star.R);
        }
    }
}
