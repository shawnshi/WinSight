using WinSight.Core;

namespace WinSight.App.Services;
public readonly record struct PreviewRectangle(double X,double Y,double Width,double Height);
public static class PreviewGeometry
{
    public static PreviewRectangle Project(OcrTextRegion region,int width,int height)
    {
        if(width<1||height<1||!double.IsFinite(region.Left)||!double.IsFinite(region.Top)||!double.IsFinite(region.Width)||!double.IsFinite(region.Height)
            ||region.Left<0||region.Top<0||region.Width<=0||region.Height<=0||region.Left+region.Width>1.000001||region.Top+region.Height>1.000001)
            throw new ArgumentException("Invalid normalized OCR rectangle.");
        double x = Math.Clamp(region.Left * width, 0, width);
        double y = Math.Clamp(region.Top * height, 0, height);
        double w = Math.Clamp(region.Width * width, 0, width - x);
        double h = Math.Clamp(region.Height * height, 0, height - y);
        return new(x, y, w, h);
    }

    public static (double Width, double Height) ComputeFitPageSize(int pixelWidth, int pixelHeight, double availableWidth, double availableHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || !double.IsFinite(availableWidth) || !double.IsFinite(availableHeight) || availableWidth <= 0 || availableHeight <= 0)
            return (double.IsFinite(availableWidth) && availableWidth > 1 ? availableWidth : 1,
                double.IsFinite(availableHeight) && availableHeight > 1 ? availableHeight : 1);
        double scale = Math.Min(availableWidth / pixelWidth, availableHeight / pixelHeight);
        if (!double.IsFinite(scale) || scale <= 0) return (1, 1);
        return (Math.Max(1, Math.Floor(pixelWidth * scale)), Math.Max(1, Math.Floor(pixelHeight * scale)));
    }

    public static float ComputeFitZoom(int pixelWidth, int pixelHeight, double viewportWidth, double viewportHeight, bool fitToPage, float minZoom, float maxZoom)
    {
        if (!float.IsFinite(minZoom) || minZoom <= 0) minZoom = 0.1f;
        if (!float.IsFinite(maxZoom) || maxZoom < minZoom) maxZoom = Math.Max(minZoom, 10.0f);
        if (pixelWidth <= 0 || pixelHeight <= 0 || !double.IsFinite(viewportWidth) || !double.IsFinite(viewportHeight) || viewportWidth <= 0 || viewportHeight <= 0)
            return Math.Clamp(1.0f, minZoom, maxZoom);
        double scale = fitToPage
            ? Math.Min(viewportWidth / pixelWidth, viewportHeight / pixelHeight)
            : viewportWidth / pixelWidth;
        if (!double.IsFinite(scale) || scale <= 0) return Math.Clamp(1.0f, minZoom, maxZoom);
        return Math.Clamp((float)scale, minZoom, maxZoom);
    }
}
