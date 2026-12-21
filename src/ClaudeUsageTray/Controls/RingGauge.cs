using System.Diagnostics;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ClaudeUsageTray.Controls;

/// <summary>
/// Circular gauge drawn with composition shapes: track, soft halo and a gradient arc whose
/// TrimEnd is animated on the compositor thread. A small marker shows how much of the
/// window has elapsed, so you can see at a glance whether you are ahead of pace.
/// </summary>
internal sealed partial class RingGauge : UserControl
{
    private readonly float _size;
    private readonly float _thickness;
    private readonly Compositor _c;
    private readonly CompositionEllipseGeometry _arcGeo;
    private readonly CompositionSpriteShape _arc, _head;
    private readonly CompositionEllipseGeometry _headGeo;
    private readonly CompositionColorGradientStop _s0, _s1;
    private readonly CompositionSpriteShape _marker;
    private readonly CompositionEllipseGeometry _markerGeo;
    private readonly TextBlock _value;
    private readonly TextBlock _unit;
    private double _shown;
    private double _countFrom, _countTo;
    private long _countStart;
    private bool _counting;

    public RingGauge(float size = 116, float thickness = 11)
    {
        _size = size;
        _thickness = thickness;
        Width = Height = size;

        var host = new Border { Width = size, Height = size };
        _value = new TextBlock
        {
            Text = "–",
            FontSize = size * 0.27,
            FontWeight = FontWeights.SemiBold,
            FontFamily = new FontFamily("Segoe UI Variable Display"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        _unit = new TextBlock
        {
            Text = "%",
            FontSize = size * 0.12,
            Opacity = 0.6,
            Margin = new Thickness(1, 0, 0, size * 0.035),
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        var label = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _value, _unit },
        };
        Content = new Grid { Children = { host, label } };

        _c = ElementCompositionPreview.GetElementVisual(host).Compositor;
        var visual = _c.CreateShapeVisual();
        visual.Size = new Vector2(size, size);
        var center = new Vector2(size / 2);
        float r = (size - thickness) / 2 - 3;

        var trackGeo = _c.CreateEllipseGeometry();
        trackGeo.Center = center;
        trackGeo.Radius = new Vector2(r);
        var track = _c.CreateSpriteShape(trackGeo);
        track.StrokeBrush = _c.CreateColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
        track.StrokeThickness = thickness;

        _arcGeo = _c.CreateEllipseGeometry();
        _arcGeo.Center = center;
        _arcGeo.Radius = new Vector2(r);
        _arcGeo.TrimEnd = 0f;

        var grad = _c.CreateLinearGradientBrush();
        grad.StartPoint = new Vector2(0, 0);
        grad.EndPoint = new Vector2(1, 1);
        _s0 = _c.CreateColorGradientStop(0f, Palette.Coral);
        _s1 = _c.CreateColorGradientStop(1f, Palette.Violet);
        grad.ColorStops.Add(_s0);
        grad.ColorStops.Add(_s1);

        // Composition ellipse paths start at 12 o'clock and run clockwise: exactly a gauge.
        _arc = _c.CreateSpriteShape(_arcGeo);
        _arc.StrokeBrush = grad;
        _arc.StrokeThickness = 0;
        _arc.StrokeStartCap = _arc.StrokeEndCap = CompositionStrokeCap.Round;

        // A small bright "head" that rides the leading edge of the arc (pure expression, no UI thread).
        _headGeo = _c.CreateEllipseGeometry();
        _headGeo.Radius = new Vector2(thickness * 0.24f);
        var follow = _c.CreateExpressionAnimation(
            $"Vector2({F(size / 2)} + {F(r)} * Sin(arc.TrimEnd * 6.283185), {F(size / 2)} - {F(r)} * Cos(arc.TrimEnd * 6.283185))");
        follow.SetReferenceParameter("arc", _arcGeo);
        _headGeo.StartAnimation("Center", follow);
        _head = _c.CreateSpriteShape(_headGeo);
        _head.FillBrush = _c.CreateColorBrush(Color.FromArgb(0, 0xFF, 0xFF, 0xFF));

        _markerGeo = _c.CreateEllipseGeometry();
        _markerGeo.Radius = new Vector2(2.4f);
        _marker = _c.CreateSpriteShape(_markerGeo);
        _marker.FillBrush = _c.CreateColorBrush(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF));

        visual.Shapes.Add(track);
        visual.Shapes.Add(_arc);
        visual.Shapes.Add(_head);
        visual.Shapes.Add(_marker);
        ElementCompositionPreview.SetElementChildVisual(host, visual);
    }

    private static string F(float v) => v.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

    /// <param name="percent">0..100</param>
    /// <param name="elapsed">0..1 fraction of the window that has elapsed, or null to hide the marker.</param>
    public void SetValue(double percent, Color from, Color to, double? elapsed, bool animate)
    {
        float target = (float)Math.Clamp(percent / 100.0, 0, 1);
        bool visible = target > 0.002f;
        _arc.StrokeThickness = visible ? _thickness : 0;
        ((CompositionColorBrush)_head.FillBrush).Color = Color.FromArgb(visible ? (byte)0xF2 : (byte)0, 0xFF, 0xFF, 0xFF);

        var ease = Anim.EaseOut(_c);
        if (animate)
        {
            var a = _c.CreateScalarKeyFrameAnimation();
            a.InsertKeyFrame(1f, target, ease);
            a.Duration = TimeSpan.FromMilliseconds(1150);
            _arcGeo.StartAnimation("TrimEnd", a);
            AnimateColor(_s0, from, ease);
            AnimateColor(_s1, to, ease);
            StartCount(_shown, percent);
        }
        else
        {
            _arcGeo.TrimEnd = target;
            _s0.Color = from; _s1.Color = to;
            _value.Text = Math.Round(percent).ToString("0");
        }
        _shown = percent;

        if (elapsed is { } e)
        {
            float r = (_size - _thickness) / 2 - 3;
            double ang = Math.Clamp(e, 0, 1) * Math.PI * 2;
            _markerGeo.Center = new Vector2(_size / 2 + r * (float)Math.Sin(ang), _size / 2 - r * (float)Math.Cos(ang));
            ((CompositionColorBrush)_marker.FillBrush).Color = Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            ((CompositionColorBrush)_marker.FillBrush).Color = Color.FromArgb(0, 0xFF, 0xFF, 0xFF);
        }
    }

    public void Clear()
    {
        _arcGeo.TrimEnd = 0;
        _arc.StrokeThickness = 0;
        ((CompositionColorBrush)_head.FillBrush).Color = Color.FromArgb(0, 0xFF, 0xFF, 0xFF);
        _value.Text = "–";
        _shown = 0;
        ((CompositionColorBrush)_marker.FillBrush).Color = Color.FromArgb(0, 0xFF, 0xFF, 0xFF);
    }

    /// <summary>Replays the fill animation from zero (used when the flyout opens).</summary>
    public void Replay(Color from, Color to, double? elapsed)
    {
        var p = _shown;
        _arcGeo.TrimEnd = 0;
        _shown = 0;
        SetValue(p, from, to, elapsed, animate: true);
    }

    private void AnimateColor(CompositionColorGradientStop stop, Color to, CompositionEasingFunction ease)
    {
        var a = _c.CreateColorKeyFrameAnimation();
        a.InsertKeyFrame(1f, to, ease);
        a.Duration = TimeSpan.FromMilliseconds(700);
        stop.StartAnimation("Color", a);
    }

    private void StartCount(double from, double to)
    {
        _countFrom = from;
        _countTo = to;
        _countStart = Stopwatch.GetTimestamp();
        if (!_counting)
        {
            _counting = true;
            CompositionTarget.Rendering += OnFrame;
        }
    }

    private void OnFrame(object? sender, object e)
    {
        double t = Stopwatch.GetElapsedTime(_countStart).TotalMilliseconds / 1100.0;
        double v = _countFrom + (_countTo - _countFrom) * Anim.EaseOutQuart(t);
        _value.Text = Math.Round(v).ToString("0");
        if (t >= 1)
        {
            CompositionTarget.Rendering -= OnFrame;
            _counting = false;
        }
    }
}
