using System.Windows;
using System.Windows.Media;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;

namespace CS2A.Helper.Desktop.UI;

public sealed class StarfieldBackground : FrameworkElement
{
    private readonly (double X, double Y, double R, byte A)[] _stars;
    public StarfieldBackground()
    {
        IsHitTestVisible = false;
        var random = new Random(0xC52A);
        _stars = Enumerable.Range(0, 240).Select(_ => (
            random.NextDouble(), random.NextDouble(), .45 + random.NextDouble() * 1.15,
            (byte)(35 + random.Next(145)))).ToArray();
    }
    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var rect = new Rect(RenderSize);
        if (rect.Width <= 0 || rect.Height <= 0) return;
        dc.DrawRectangle(new LinearGradientBrush(Color.FromRgb(6, 11, 25), Color.FromRgb(12, 25, 49), 78), null, rect);
        var glow = new RadialGradientBrush();
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(48, 48, 108, 175), 0));
        glow.GradientStops.Add(new GradientStop(Color.FromArgb(0, 40, 85, 145), 1));
        dc.DrawEllipse(glow, null, new Point(rect.Width * .78, rect.Height * .12), rect.Width * .48, rect.Height * .43);
        foreach (var star in _stars)
        {
            var brush = new SolidColorBrush(Color.FromArgb(star.A, 205, 225, 255));
            brush.Freeze();
            dc.DrawEllipse(brush, null, new Point(star.X * rect.Width, star.Y * rect.Height), star.R, star.R);
        }
    }
}
