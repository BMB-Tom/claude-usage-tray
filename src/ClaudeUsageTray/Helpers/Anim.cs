using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace ClaudeUsageTray;

/// <summary>Composition (off-UI-thread) animation helpers.</summary>
internal static class Anim
{
    public static CompositionEasingFunction EaseOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

    public static CompositionEasingFunction EaseInOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.65f, 0f), new Vector2(0.35f, 1f));

    public static double EaseOutQuart(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 4);

    /// <summary>Fade + slide an element into place, optionally after a delay (for staggering).</summary>
    public static void Enter(UIElement el, float dy = 14, int delayMs = 0, int durationMs = 560, float dx = 0, float fromScale = 1f)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        var c = v.Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(el, true);
        var ease = EaseOut(c);

        var t = c.CreateVector3KeyFrameAnimation();
        t.InsertKeyFrame(0f, new Vector3(dx, dy, 0));
        t.InsertKeyFrame(1f, Vector3.Zero, ease);
        Timing(t, durationMs, delayMs);
        v.StartAnimation("Translation", t);

        var o = c.CreateScalarKeyFrameAnimation();
        o.InsertKeyFrame(0f, 0f);
        o.InsertKeyFrame(1f, 1f, ease);
        Timing(o, (int)(durationMs * 0.8), delayMs);
        v.StartAnimation("Opacity", o);

        if (Math.Abs(fromScale - 1f) > 0.001f && el is FrameworkElement fe)
        {
            v.CenterPoint = new Vector3((float)fe.ActualWidth / 2, (float)fe.ActualHeight / 2, 0);
            var s = c.CreateVector3KeyFrameAnimation();
            s.InsertKeyFrame(0f, new Vector3(fromScale, fromScale, 1));
            s.InsertKeyFrame(1f, Vector3.One, ease);
            Timing(s, durationMs, delayMs);
            v.StartAnimation("Scale", s);
        }
    }

    public static void FadeTo(UIElement el, float to, int durationMs = 200)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        var o = v.Compositor.CreateScalarKeyFrameAnimation();
        o.InsertKeyFrame(1f, to, EaseOut(v.Compositor));
        o.Duration = TimeSpan.FromMilliseconds(durationMs);
        v.StartAnimation("Opacity", o);
    }

    /// <summary>Slowly drifting ambient glow; runs only while the flyout is visible.</summary>
    public static void Drift(UIElement el, Vector3 amplitude, double seconds)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        var c = v.Compositor;
        ElementCompositionPreview.SetIsTranslationEnabled(el, true);
        var ease = EaseInOut(c);
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0f, Vector3.Zero);
        a.InsertKeyFrame(0.5f, amplitude, ease);
        a.InsertKeyFrame(1f, Vector3.Zero, ease);
        a.Duration = TimeSpan.FromSeconds(seconds);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("Translation", a);
    }

    public static void Stop(UIElement el, string property)
    {
        ElementCompositionPreview.GetElementVisual(el).StopAnimation(property);
    }

    public static void Spin(UIElement el, bool on)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        if (!on)
        {
            var settle = v.Compositor.CreateScalarKeyFrameAnimation();
            settle.InsertKeyFrame(1f, 360f * MathF.Ceiling(v.RotationAngleInDegrees / 360f), EaseOut(v.Compositor));
            settle.Duration = TimeSpan.FromMilliseconds(450);
            v.StartAnimation("RotationAngleInDegrees", settle);
            return;
        }
        v.CenterPoint = Center(el);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertExpressionKeyFrame(0f, "this.StartingValue");
        a.InsertExpressionKeyFrame(1f, "this.StartingValue + 360", v.Compositor.CreateLinearEasingFunction());
        a.Duration = TimeSpan.FromMilliseconds(900);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("RotationAngleInDegrees", a);
    }

    public static void Rotate(UIElement el, float degrees, int durationMs = 320)
    {
        var v = ElementCompositionPreview.GetElementVisual(el);
        v.CenterPoint = Center(el);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, degrees, EaseOut(v.Compositor));
        a.Duration = TimeSpan.FromMilliseconds(durationMs);
        v.StartAnimation("RotationAngleInDegrees", a);
    }

    /// <summary>Rotation centre from the explicit size when set (valid before layout), else the laid-out size.</summary>
    private static Vector3 Center(UIElement el)
    {
        if (el is not FrameworkElement fe) return Vector3.Zero;
        double w = double.IsNaN(fe.Width) ? fe.ActualWidth : fe.Width;
        double h = double.IsNaN(fe.Height) ? fe.ActualHeight : fe.Height;
        return new Vector3((float)w / 2, (float)h / 2, 0);
    }

    private static void Timing(KeyFrameAnimation a, int durationMs, int delayMs)
    {
        a.Duration = TimeSpan.FromMilliseconds(durationMs);
        if (delayMs > 0)
        {
            a.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            a.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
    }
}
