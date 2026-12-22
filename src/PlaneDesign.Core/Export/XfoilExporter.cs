using System.Globalization;
using System.Text;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Export;

/// <summary>
/// XFOIL / XFLR5 / flow5 向けの正規化済み Selig 形式翼型 (.dat) エクスポーター。
/// </summary>
public static class XfoilExporter
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static string FormatSeligDat(AirfoilData airfoil)
    {
        ArgumentNullException.ThrowIfNull(airfoil);
        airfoil.Validate();

        var headerName = AeroAsciiSanitizer.SanitizeIdentifier(airfoil.Name, "airfoil", out _);
        var sb = new StringBuilder(airfoil.Points.Count * 24 + headerName.Length + 4);
        sb.Append(headerName).Append('\n');

        var points = airfoil.Points;
        // AirfoilParser appends Points[0] to close open-TE polygons for CAD/PDF rendering.
        // For XFOIL/XFLR5/flow5 Selig .dat output, omit that single wrap-around duplicate point
        // so the trailing edge does not gain a vertical closing panel.
        const double TrailingEdgeXGapTolerance = 1e-4;
        var exportCount = points.Count;
        if (exportCount >= 4
            && points[^1].DistanceTo(points[0]) <= 1e-9
            && points[^2].DistanceTo(points[0]) > 1e-9
            && Math.Abs(points[^2].X - points[0].X) <= TrailingEdgeXGapTolerance
            && Math.Abs(points[^2].Y - points[0].Y) > 1e-9)
        {
            exportCount--;
        }

        for (var i = 0; i < exportCount; i++)
        {
            var point = points[i];
            sb.Append(string.Create(CultureInfo.InvariantCulture, $"{point.X:F6} {point.Y:F6}"))
              .Append('\n');
        }

        return sb.ToString();
    }

    public static string ExportAirfoilDat(AirfoilData airfoil, string outputDirectory)
    {
        ArgumentNullException.ThrowIfNull(airfoil);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var content = FormatSeligDat(airfoil);
        Directory.CreateDirectory(outputDirectory);

        var fileName = SanitizeFileName(airfoil.Name) + ".dat";
        var fullPath = Path.GetFullPath(Path.Combine(outputDirectory, fileName));
        AtomicFileWriter.WriteTextAtomically(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    internal static string ExportAirfoilDatUnique(
        AirfoilData airfoil,
        string outputDirectory,
        ISet<string> usedFileNames)
    {
        ArgumentNullException.ThrowIfNull(airfoil);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ArgumentNullException.ThrowIfNull(usedFileNames);

        var content = FormatSeligDat(airfoil);
        Directory.CreateDirectory(outputDirectory);

        var fileName = ReserveUniqueDatFileName(airfoil.Name, usedFileNames);
        var fullPath = Path.GetFullPath(Path.Combine(outputDirectory, fileName));
        AtomicFileWriter.WriteTextAtomically(fullPath, content, Utf8NoBom);
        return fullPath;
    }

    internal static string ReserveUniqueDatFileName(string foilName, ISet<string> usedFileNames)
    {
        var stem = SanitizeFileName(foilName);
        var candidate = stem + ".dat";
        var suffix = 2;
        while (!usedFileNames.Add(candidate.ToLowerInvariant()))
        {
            candidate = $"{stem}_{suffix}.dat";
            suffix++;
        }
        return candidate;
    }

    internal static string NormalizeHeaderName(string name) =>
        name.Replace('\r', ' ').Replace('\n', ' ').Trim();

    internal static string SanitizeFileName(string name) =>
        AeroAsciiSanitizer.SanitizeFileName(name, "airfoil");
}
