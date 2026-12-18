using PlaneDesign.Core.Models;

namespace PlaneDesign.App.ViewModels;

public static class ViewportConstants
{
    public const string ViewportTopXY = "TopXY";
    public const string ViewportSideXZ = "SideXZ";
    public const string ViewportFrontYZ = "FrontYZ";
    public const string ViewportSection = "Section";
}

public sealed record EditableControlPoint(string Id, string Label, Point3D Position);

public sealed record FuselageLongitudinalSample(
    double XMm,
    double MinYMm,
    double MaxYMm,
    double MinZMm,
    double MaxZMm);

public sealed record FuselageRenderCache(
    IReadOnlyList<FuselageLongitudinalSample> LongitudinalSamples,
    IReadOnlyList<IReadOnlyList<Point2D>> StationContours);
