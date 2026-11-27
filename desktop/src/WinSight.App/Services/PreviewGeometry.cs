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
        return new(region.Left*width,region.Top*height,region.Width*width,region.Height*height);
    }

    public static (double Width, double Height) ComputeFitPageSize(int pixelWidth, int pixelHeight, double availableWidth, double availableHeight)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || availableWidth <= 0 || availableHeight <= 0)
            return (Math.Max(1, availableWidth), Math.Max(1, availableHeight));
        double scale = Math.Min(availableWidth / pixelWidth, availableHeight / pixelHeight);
        return (Math.Max(1, Math.Floor(pixelWidth * scale)), Math.Max(1, Math.Floor(pixelHeight * scale)));
    }

    public static float ComputeFitZoom(int pixelWidth, int pixelHeight, double viewportWidth, double viewportHeight, bool fitToPage, float minZoom, float maxZoom)
    {
        if (pixelWidth <= 0 || pixelHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
            return Math.Clamp(1.0f, minZoom, maxZoom);
        double scale = fitToPage
            ? Math.Min(viewportWidth / pixelWidth, viewportHeight / pixelHeight)
            : viewportWidth / pixelWidth;
        return Math.Clamp((float)scale, minZoom, maxZoom);
    }
}
