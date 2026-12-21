using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ClaudeUsageTray.Controls;

/// <summary>
/// Pill-shaped progress bar. The fill width is an expression of (width × progress) evaluated by
/// the compositor, so value changes and resizes animate smoothly without touching layout.
/// </summary>
internal sealed partial class MeterBar : UserControl
{
    private readonly float _h;
    private readonly float _total;
    private readonly Compositor _c;
    private readonly ShapeVisual _sv;
    private readonly CompositionRoundedRectangleGeometry _trackGeo;
    private readonly CompositionRoundedRectangleGeometry _tickGeo;
    private readonly CompositionSpriteShape _tick;
    private readonly CompositionPropertySet _props;
    private readonly CompositionColorGradientStop _s0, _s1;
    private float _width;
    private double? _pace;
    private double _value;

    public MeterBar(float height = 6)
    {
        _h = height;
        _total = height + 6;
        Height = _total;
        var host = new Border { Height = _total };
        Content = host;

        _c = ElementCompositionPreview.GetElementVisual(host).Compositor;
        _sv = _c.CreateShapeVisual();
        _props = _c.CreatePropertySet();
        _props.InsertScalar("w", 0f);
        _props.InsertScalar("p", 0f);
        _props.InsertScalar("h", _h);

        float y = (_total - _h) / 2;
        _trackGeo = _c.CreateRoundedRectangleGeometry();
        _trackGeo.CornerRadius = new Vector2(_h / 2);
        var track = _c.CreateSpriteShape(_trackGeo);
        track.FillBrush = _c.CreateColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
        track.Offset = new Vector2(0, y);

        var fillGeo = _c.CreateRoundedRectangleGeometry();
        fillGeo.CornerRadius = new Vector2(_h / 2);
        var size = _c.CreateExpressionAnimation("props.p > 0.001 ? Vector2(Max(props.w * props.p, props.h), props.h) : Vector2(0, props.h)");
        size.SetReferenceParameter("props", _props);
        fillGeo.StartAnimation("Size", size);

        var grad = _c.CreateLinearGradientBrush();
        grad.StartPoint = new Vector2(0, 0.5f);
        grad.EndPoint = new Vector2(1, 0.5f);
        _s0 = _c.CreateColorGradientStop(0f, Palette.Coral);
        _s1 = _c.CreateColorGradientStop(1f, Palette.Violet);
        grad.ColorStops.Add(_s0);
        grad.ColorStops.Add(_s1);
        var fill = _c.CreateSpriteShape(fillGeo);
        fill.FillBrush = grad;
        fill.Offset = new Vector2(0, y);

        _tickGeo = _c.CreateRoundedRectangleGeometry();
        _tickGeo.CornerRadius = new Vector2(1);
        _tickGeo.Size = new Vector2(2, _total);
        _tick = _c.CreateSpriteShape(_tickGeo);
        _tick.FillBrush = _c.CreateColorBrush(Color.FromArgb(0, 0xFF, 0xFF, 0xFF));

        _sv.Shapes.Add(track);
        _sv.Shapes.Add(fill);
        _sv.Shapes.Add(_tick);
        ElementCompositionPreview.SetElementChildVisual(host, _sv);

        SizeChanged += (_, e) =>
        {
            _width = (float)e.NewSize.Width;
            _sv.Size = new Vector2(_width, _total);
            _trackGeo.Size = new Vector2(_width, _h);
            _props.InsertScalar("w", _width);
            PlaceTick();
        };
    }

    /// <param name="percent">0..100</param>
    /// <param name="pace">0..1 position of the "time elapsed" marker, or null.</param>
    public void SetValue(double percent, Color from, Color to, double? pace, bool animate, int delayMs = 0)
    {
        _value = percent;
        float target = (float)Math.Clamp(percent / 100, 0, 1);
        _pace = pace;
        PlaceTick();
        if (!animate)
        {
            _props.InsertScalar("p", target);
            _s0.Color = from;
            _s1.Color = to;
            return;
        }
        var ease = Anim.EaseOut(_c);
        var a = _c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, target, ease);
        a.Duration = TimeSpan.FromMilliseconds(950);
        if (delayMs > 0) a.DelayTime = TimeSpan.FromMilliseconds(delayMs);
        _props.StartAnimation("p", a);
        AnimateStop(_s0, from, ease);
        AnimateStop(_s1, to, ease);
    }

    public void Replay(Color from, Color to, int delayMs)
    {
        _props.InsertScalar("p", 0f);
        SetValue(_value, from, to, _pace, animate: true, delayMs);
    }

    private void AnimateStop(CompositionColorGradientStop stop, Color to, CompositionEasingFunction ease)
    {
        var a = _c.CreateColorKeyFrameAnimation();
        a.InsertKeyFrame(1f, to, ease);
        a.Duration = TimeSpan.FromMilliseconds(600);
        stop.StartAnimation("Color", a);
    }

    private void PlaceTick()
    {
        var brush = (CompositionColorBrush)_tick.FillBrush;
        if (_pace is not { } p || _width <= 0) { brush.Color = Microsoft.UI.Colors.Transparent; return; }
        _tick.Offset = new Vector2(Math.Clamp(_width * (float)p - 1, 0, _width - 2), 0);
        brush.Color = Windows.UI.Color.FromArgb(0xB0, 0xFF, 0xFF, 0xFF);
    }
}

/// <summary>Stacked horizontal share bar with rounded ends and a sweep-in reveal.</summary>
internal sealed partial class SegmentBar : UserControl
{
    private readonly float _h;
    private readonly Compositor _c;
    private readonly ShapeVisual _sv;
    private readonly CompositionRoundedRectangleGeometry _clipGeo;
    private readonly CompositionPropertySet _props;
    private IReadOnlyList<(double Fraction, Color Color)> _segments = [];
    private float _width;

    public SegmentBar(float height = 10)
    {
        _h = height;
        Height = height;
        var host = new Border { Height = height };
        Content = host;
        _c = ElementCompositionPreview.GetElementVisual(host).Compositor;
        _sv = _c.CreateShapeVisual();
        _props = _c.CreatePropertySet();
        _props.InsertScalar("w", 0f);
        _props.InsertScalar("p", 1f);

        _clipGeo = _c.CreateRoundedRectangleGeometry();
        _clipGeo.CornerRadius = new Vector2(height / 2);
        var size = _c.CreateExpressionAnimation($"Vector2(props.w * props.p, {height.ToString(System.Globalization.CultureInfo.InvariantCulture)})");
        size.SetReferenceParameter("props", _props);
        _clipGeo.StartAnimation("Size", size);
        _sv.Clip = _c.CreateGeometricClip(_clipGeo);
        ElementCompositionPreview.SetElementChildVisual(host, _sv);

        SizeChanged += (_, e) =>
        {
            _width = (float)e.NewSize.Width;
            _sv.Size = new Vector2(_width, _h);
            _props.InsertScalar("w", _width);
            Rebuild();
        };
    }

    public void SetSegments(IReadOnlyList<(double Fraction, Color Color)> segments, bool animate, int delayMs = 0)
    {
        _segments = segments;
        Rebuild();
        if (!animate) return;
        var a = _c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0f, 0f);
        a.InsertKeyFrame(1f, 1f, Anim.EaseOut(_c));
        a.Duration = TimeSpan.FromMilliseconds(900);
        if (delayMs > 0)
        {
            a.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        _props.StartAnimation("p", a);
    }

    private void Rebuild()
    {
        _sv.Shapes.Clear();
        if (_width <= 0) return;
        var track = _c.CreateRoundedRectangleGeometry();
        track.Size = new Vector2(_width, _h);
        var trackShape = _c.CreateSpriteShape(track);
        trackShape.FillBrush = _c.CreateColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));
        _sv.Shapes.Add(trackShape);

        float x = 0;
        const float gap = 2;
        double sum = _segments.Sum(s => s.Fraction);
        if (sum <= 0) return;
        for (int i = 0; i < _segments.Count; i++)
        {
            var (f, color) = _segments[i];
            float w = (float)(f / Math.Max(sum, 1) * _width);
            if (w < 0.5f) continue;
            bool last = i == _segments.Count - 1;
            var geo = _c.CreateRectangleGeometry();
            geo.Size = new Vector2(Math.Max(0.5f, last ? w : w - gap), _h);
            var shape = _c.CreateSpriteShape(geo);
            var g = _c.CreateLinearGradientBrush();
            g.StartPoint = new Vector2(0, 0);
            g.EndPoint = new Vector2(0, 1);
            g.ColorStops.Add(_c.CreateColorGradientStop(0f, Lighten(color)));
            g.ColorStops.Add(_c.CreateColorGradientStop(1f, color));
            shape.FillBrush = g;
            shape.Offset = new Vector2(x, 0);
            _sv.Shapes.Add(shape);
            x += w;
        }
    }

    private static Color Lighten(Color c) => Color.FromArgb(c.A, (byte)(c.R + (255 - c.R) / 4), (byte)(c.G + (255 - c.G) / 4), (byte)(c.B + (255 - c.B) / 4));
}

/// <summary>Tiny 14-day activity histogram; bars grow from the baseline with a stagger.</summary>
internal sealed partial class ActivityChart : UserControl
{
    private readonly Grid _grid = new() { ColumnSpacing = 4, Height = 44 };

    public ActivityChart()
    {
        Content = _grid;
    }

    public void SetData(IReadOnlyList<int> values, bool animate)
    {
        _grid.Children.Clear();
        _grid.ColumnDefinitions.Clear();
        int max = Math.Max(1, values.DefaultIfEmpty(0).Max());
        for (int i = 0; i < values.Count; i++)
        {
            _grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bool today = i == values.Count - 1;
            double h = values[i] == 0 ? 3 : Math.Max(5, values[i] / (double)max * 44);
            var bar = new Border
            {
                Height = h,
                VerticalAlignment = VerticalAlignment.Bottom,
                CornerRadius = new CornerRadius(3, 3, 1.5, 1.5),
                Background = today
                    ? new LinearGradientBrush
                    {
                        StartPoint = new Windows.Foundation.Point(0, 0),
                        EndPoint = new Windows.Foundation.Point(0, 1),
                        GradientStops =
                        {
                            new GradientStop { Color = Palette.Coral, Offset = 0 },
                            new GradientStop { Color = Palette.Violet, Offset = 1 },
                        },
                    }
                    : new SolidColorBrush(Color.FromArgb(values[i] == 0 ? (byte)0x1A : (byte)0x55, 0xFF, 0xFF, 0xFF)),
            };
            ToolTipService.SetToolTip(bar, $"{DateTime.Today.AddDays(i - values.Count + 1):ddd d MMM}: {values[i]} requests");
            Grid.SetColumn(bar, i);
            _grid.Children.Add(bar);

            if (animate)
            {
                var v = ElementCompositionPreview.GetElementVisual(bar);
                v.CenterPoint = new Vector3(0, (float)h, 0);
                var a = v.Compositor.CreateVector3KeyFrameAnimation();
                a.InsertKeyFrame(0f, new Vector3(1, 0, 1));
                a.InsertKeyFrame(1f, Vector3.One, Anim.EaseOut(v.Compositor));
                a.Duration = TimeSpan.FromMilliseconds(700);
                a.DelayTime = TimeSpan.FromMilliseconds(120 + i * 28);
                a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                v.StartAnimation("Scale", a);
            }
        }
    }
}
