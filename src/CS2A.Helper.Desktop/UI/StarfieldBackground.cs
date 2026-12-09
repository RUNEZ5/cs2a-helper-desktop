using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using MediaColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;

namespace CS2A.Helper.Desktop.UI;

public sealed class StarfieldBackground : FrameworkElement
{
    private readonly (double X, double Y, double R, double Phase, byte A)[] _stars;
    private readonly SolidColorBrush[] _brushes = new SolidColorBrush[256];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly LinearGradientBrush _background;
    private readonly RadialGradientBrush _glow;
    private TimeSpan _lastFrame;
    private double _phase;
    private bool _rendering;

    public StarfieldBackground()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        var random = new Random(0xC52A);
        _stars = Enumerable.Range(0, 180)
            .Select(_ => (random.NextDouble(), random.NextDouble(),
                .45 + random.NextDouble() * 1.05,
                random.NextDouble() * Math.PI * 2,
                (byte)(48 + random.Next(150))))
            .ToArray();

        _background = new LinearGradientBrush(MediaColor.FromRgb(8, 8, 11), MediaColor.FromRgb(18, 19, 25), 72);
        _background.Freeze();
        _glow = new RadialGradientBrush();
        _glow.GradientStops.Add(new GradientStop(MediaColor.FromArgb(34, 91, 137, 190), 0));
        _glow.GradientStops.Add(new GradientStop(MediaColor.FromArgb(0, 45, 70, 105), 1));
        _glow.Freeze();

        for (var alpha = 0; alpha < _brushes.Length; alpha++)
        {
            var brush = new SolidColorBrush(MediaColor.FromArgb((byte)alpha, 202, 222, 245));
            brush.Freeze();
            _brushes[alpha] = brush;
        }

        Loaded += (_, _) => StartRendering();
        Unloaded += (_, _) => StopRendering();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) StartRendering();
            else StopRendering();
        };
    }

    private void StartRendering()
    {
        if (_rendering || !IsVisible) return;
        _rendering = true;
        _lastFrame = TimeSpan.Zero;
        CompositionTarget.Rendering += OnRendering;
    }

    private void StopRendering()
    {
        if (!_rendering) return;
        _rendering = false;
        CompositionTarget.Rendering -= OnRendering;
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        if (!_rendering || !IsVisible) return;
        var now = _clock.Elapsed;
        var delta = _lastFrame == TimeSpan.Zero
            ? 1.0 / 60.0
            : Math.Clamp((now - _lastFrame).TotalSeconds, 0, .05);
        _lastFrame = now;
        _phase = (_phase + delta * 1.05) % (Math.PI * 2);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var rect = new Rect(RenderSize);
        if (rect.Width <= 0 || rect.Height <= 0) return;

        dc.DrawRectangle(_background, null, rect);
        dc.DrawEllipse(_glow, null,
            new WpfPoint(rect.Width * .78, rect.Height * .12),
            rect.Width * .48, rect.Height * .43);

        foreach (var star in _stars)
        {
            var twinkle = .62 + .38 * Math.Sin(_phase + star.Phase);
            var alpha = Math.Clamp((int)(star.A * twinkle), 12, 210);
            dc.DrawEllipse(_brushes[alpha], null,
                new WpfPoint(star.X * rect.Width, star.Y * rect.Height),
                star.R, star.R);
        }
    }
}
