using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace WinSight.App.Services;

internal static class CompositionMotionHelper
{
    private static readonly UISettings UiSettings = new();

    private static bool AnimationsEnabled
    {
        get
        {
            try { return UiSettings.AnimationsEnabled; }
            catch { return false; }
        }
    }

    public static void PlayPanelEntrance(UIElement? element, float targetWidth = 760f)
    {
        if (element is null || !AnimationsEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;

            float width = (float)element.ActualSize.X;
            visual.CenterPoint = new Vector3((width > 0 ? width : targetWidth) * 0.5f, 0f, 0f);

            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

            var scaleAnim = compositor.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.975f, 0.975f, 1f));
            scaleAnim.InsertKeyFrame(1f, new Vector3(1f, 1f, 1f), ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(150);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(120);

            visual.StartAnimation(nameof(Visual.Scale), scaleAnim);
            visual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        }
        catch
        {
            // Headless / test harness environments may not expose a compositor; fail silently.
        }
    }

    public static void PlaySubtleFadeSlide(UIElement? element, float offsetY = 5f)
    {
        if (element is null || !AnimationsEnabled) return;
        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            var visual = ElementCompositionPreview.GetElementVisual(element);
            var compositor = visual.Compositor;
            var ease = compositor.CreateCubicBezierEasingFunction(new Vector2(0.16f, 1f), new Vector2(0.3f, 1f));

            var transAnim = compositor.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0f, new Vector3(0f, offsetY, 0f));
            transAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(115);

            var opacityAnim = compositor.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0.7f);
            opacityAnim.InsertKeyFrame(1f, 1f, ease);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(115);

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation(nameof(Visual.Opacity), opacityAnim);
        }
        catch
        {
            // Ignore in non-composited environments.
        }
    }
}
