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
    private static readonly HashSet<char> InvalidChars = [.. Path.GetInvalidFileNameChars(), '<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static string FormatSeligDat(AirfoilData airfoil)
    {
        ArgumentNullException.ThrowIfNull(airfoil);
        airfoil.Validate();

        var headerName = NormalizeHeaderName(airfoil.Name);
        var sb = new StringBuilder(airfoil.Points.Count * 24 + headerName.Length + 4);
        sb.Append(headerName).Append('\n');

        foreach (var point in airfoil.Points)
        {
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

    internal static string SanitizeFileName(string name)
    {
        var trimmed = NormalizeHeaderName(name);
        var sb = new StringBuilder(trimmed.Length);
        var lastWasUnderscore = false;

        foreach (var ch in trimmed)
        {
            if (InvalidChars.Contains(ch) || char.IsWhiteSpace(ch) || char.IsControl(ch))
            {
                if (!lastWasUnderscore && sb.Length > 0)
                {
                    sb.Append('_');
                    lastWasUnderscore = true;
                }
            }
            else
            {
                sb.Append(ch);
                lastWasUnderscore = false;
            }
        }

        var result = sb.ToString().Trim('_', '.');
        return string.IsNullOrEmpty(result) ? "airfoil" : result;
    }
}
