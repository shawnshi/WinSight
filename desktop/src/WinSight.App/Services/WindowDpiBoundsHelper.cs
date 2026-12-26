namespace WinSight.App.Services;

public static class WindowDpiBoundsHelper
{
    public readonly record struct ClampedWindowBounds(
        int X,
        int Y,
        int Width,
        int Height,
        int ListColMinWidthDip);

    public static ClampedWindowBounds ComputeClampedWindowBounds(
        int workX,
        int workY,
        int workW,
        int workH,
        int targetWDip,
        int targetHDip,
        double dpiScale,
        int? anchorCenterX = null,
        int? anchorTopY = null)
    {
        double safeScale = dpiScale > 0.25 && double.IsFinite(dpiScale) ? dpiScale : 1.0;
        int rawW = (int)Math.Round(targetWDip * safeScale);
        int rawH = (int)Math.Round(targetHDip * safeScale);

        int maxW = Math.Max(360, workW - 32);
        int maxH = Math.Max(180, workH - 32);
        int w = Math.Min(rawW, maxW);
        int h = Math.Min(rawH, maxH);

        int refX = anchorCenterX is { } ax && ax != 0 ? ax : workX + workW / 2;
        int refY = anchorTopY is { } ay && ay != 0 ? ay : workY + workH / 4;

        int minX = workX + 8;
        int maxX = Math.Max(minX, workX + workW - w - 8);
        int minY = workY + 8;
        int maxY = Math.Max(minY, workY + workH - h - 8);

        int x = Math.Clamp(refX - w / 2, minX, maxX);
        int y = Math.Clamp(refY, minY, maxY);

        double logicalWidth = w / safeScale;
        int listColMinWidthDip = logicalWidth < 760.0 ? 220 : 300;
        return new ClampedWindowBounds(x, y, w, h, listColMinWidthDip);
    }
}
