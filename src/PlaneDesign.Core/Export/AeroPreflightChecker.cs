using System.Globalization;
using PlaneDesign.Core.Models;

namespace PlaneDesign.Core.Export;

public enum PreflightSeverity
{
    Warning,
    Error
}

public sealed record PreflightIssue(PreflightSeverity Severity, string Code, string Message);

public sealed record PreflightResult(bool CanExport, IReadOnlyList<PreflightIssue> Issues);

/// <summary>
/// 低 Re 機体向けの外部解析（XFOIL / XFLR5 / flow5）出力前プリフライト検証。
/// </summary>
public static class AeroPreflightChecker
{
    private const double TailZOverlapEpsilonMm = 1e-6;

    public static PreflightResult Check(
        PlaneProject project,
        string outputDirectoryPath,
        IReadOnlyList<double>? polarReynoldsNumbers = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectoryPath);

        var issues = new List<PreflightIssue>();

        CheckMainWingPresence(project, issues);
        CheckNonAscii(project, outputDirectoryPath, issues);
        CheckAirfoilWindingAndValidity(project, issues);
        CheckDuplicateAirfoilNames(project, issues);
        CheckZeroChordSections(project, issues);
        CheckFlatPlateSections(project, issues);
        CheckPolarReynoldsCollisions(polarReynoldsNumbers, issues);
        CheckMainWingSpanPanelCount(project, issues);
        CheckTailZOverlap(project, issues);

        var canExport = issues.All(static issue => issue.Severity != PreflightSeverity.Error);
        return new PreflightResult(canExport, issues);
    }

    private static void CheckMainWingPresence(PlaneProject project, List<PreflightIssue> issues)
    {
        var wings = project.Parts.OfType<WingPart>().ToArray();
        var mappedMainWingId = project.AeroEdgeMapping?.MainWingId;
        var hasMainWing = (mappedMainWingId.HasValue && wings.Any(w => w.Id == mappedMainWingId.Value))
            || wings.Any(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing);

        if (!hasMainWing)
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Error,
                "MISSING_MAIN_WING",
                "Project must include at least one MainWing part for aerodynamic export."));
        }
    }

    private static void CheckAirfoilWindingAndValidity(PlaneProject project, List<PreflightIssue> issues)
    {
        var seenAirfoilIds = new HashSet<Guid>();
        foreach (var airfoil in project.Airfoils)
        {
            if (airfoil is null)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_AIRFOIL",
                    "Project contains a null airfoil entry."));
                continue;
            }

            if (airfoil.Id == Guid.Empty)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_AIRFOIL",
                    $"Airfoil '{airfoil.Name}' has an empty Id."));
            }
            else if (!seenAirfoilIds.Add(airfoil.Id))
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "DUPLICATE_AIRFOIL_ID",
                    $"Duplicate embedded airfoil Id detected: '{airfoil.Id}' ('{airfoil.Name}')."));
            }

            if (string.IsNullOrWhiteSpace(airfoil.Name))
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_AIRFOIL",
                    $"Airfoil '{airfoil.Id}' has an empty name."));
            }

            if (!double.IsFinite(airfoil.TrailingEdgeGap) || airfoil.TrailingEdgeGap < 0.0)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_AIRFOIL",
                    $"Airfoil '{airfoil.Name}' has an invalid TrailingEdgeGap ({airfoil.TrailingEdgeGap})."));
            }

            if (airfoil.Points is null || airfoil.Points.Count < 4)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "AIRFOIL_NOT_CCW",
                    $"Airfoil '{airfoil.Name}' must contain at least 4 points in Selig CCW order."));
                continue;
            }

            if (airfoil.Points.Any(static p => !p.IsFinite))
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_AIRFOIL",
                    $"Airfoil '{airfoil.Name}' contains NaN or infinite coordinates."));
                continue;
            }

            var signedArea = AirfoilParser.ComputeSignedArea(airfoil.Points);
            if (!double.IsFinite(signedArea) || signedArea <= 0.0)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "AIRFOIL_NOT_CCW",
                    $"Airfoil '{airfoil.Name}' points are not ordered counter-clockwise (Selig CCW with positive signed area)."));
            }
        }
    }

    private static void CheckDuplicateAirfoilNames(PlaneProject project, List<PreflightIssue> issues)
    {
        var groups = project.Airfoils
            .Where(static a => a is not null && !string.IsNullOrWhiteSpace(a.Name))
            .GroupBy(static a => a.Name.Trim(), StringComparer.OrdinalIgnoreCase);

        foreach (var group in groups)
        {
            if (group.Count() > 1)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Warning,
                    "DUPLICATE_AIRFOIL_NAME",
                    $"Multiple embedded airfoils share the name '{group.Key}'; exporters will disambiguate them automatically."));
            }
        }
    }

    private static void CheckZeroChordSections(PlaneProject project, List<PreflightIssue> issues)
    {
        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            foreach (var section in wing.Sections)
            {
                if (!double.IsFinite(section.ChordMm) || section.ChordMm <= 0.0)
                {
                    issues.Add(new PreflightIssue(
                        PreflightSeverity.Warning,
                        "ZERO_CHORD_SECTION",
                        $"Wing '{wing.Name}' section at span={section.SpanPositionMm:F1} mm has non-positive chord ({section.ChordMm:F3} mm), which can cause VLM/flow5 failures."));
                }
            }
        }
    }

    private static void CheckFlatPlateSections(PlaneProject project, List<PreflightIssue> issues)
    {
        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            var plateSections = wing.Sections
                .Where(static section => !section.AirfoilId.HasValue)
                .ToArray();
            if (plateSections.Length == 0)
            {
                continue;
            }

            var thicknessMm = wing.EffectivePlateThicknessMm;
            var referenceChordMm = Math.Max(plateSections[0].ChordMm, 1.0);
            var thicknessRatio = Math.Clamp(thicknessMm / referenceChordMm, 0.005, 0.12);
            var ratioText = thicknessRatio.ToString("P1", CultureInfo.InvariantCulture);

            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                "FLAT_PLATE_AUTO_AIRFOIL",
                $"Wing '{wing.Name}' has {plateSections.Length} section(s) without AirfoilId (flat plate); exporters will auto-synthesize a symmetric thin airfoil (t/c approx {ratioText}, NACA 4-digit, Selig CCW) from plate thickness {thicknessMm:F2} mm / chord {referenceChordMm:F1} mm."));
        }
    }

    private static void CheckNonAscii(
        PlaneProject project,
        string outputDirectoryPath,
        List<PreflightIssue> issues)
    {
        if (AeroAsciiSanitizer.ContainsNonAscii(outputDirectoryPath))
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Error,
                "NON_ASCII_PATH_OR_NAME",
                $"Output directory path contains non-ASCII characters, which can fail in XFLR5/XFOIL: '{outputDirectoryPath}'."));
        }

        if (AeroAsciiSanitizer.ContainsNonAscii(project.Name))
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                "NON_ASCII_NAME_AUTO_SANITIZED",
                $"Project name '{project.Name}' contains non-ASCII characters and will be automatically sanitized to ASCII on export."));
        }

        foreach (var part in project.Parts)
        {
            if (part is not null && AeroAsciiSanitizer.ContainsNonAscii(part.Name))
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Warning,
                    "NON_ASCII_NAME_AUTO_SANITIZED",
                    $"Part '{part.Name}' ({part.Kind}) contains non-ASCII characters and will be automatically sanitized to ASCII on export."));
            }
        }

        var checkedAirfoilIds = new HashSet<Guid>();
        var airfoilsById = new Dictionary<Guid, AirfoilData>();
        foreach (var airfoil in project.Airfoils)
        {
            if (airfoil is not null)
            {
                airfoilsById.TryAdd(airfoil.Id, airfoil);
            }
        }

        foreach (var airfoil in project.Airfoils)
        {
            if (airfoil is null)
            {
                continue;
            }

            checkedAirfoilIds.Add(airfoil.Id);
            if (AeroAsciiSanitizer.ContainsNonAscii(airfoil.Name))
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Warning,
                    "NON_ASCII_NAME_AUTO_SANITIZED",
                    $"Embedded airfoil name '{airfoil.Name}' contains non-ASCII characters and will be automatically sanitized to ASCII on export."));
            }
        }

        foreach (var wing in project.Parts.OfType<WingPart>())
        {
            foreach (var section in wing.Sections)
            {
                if (!section.AirfoilId.HasValue)
                {
                    continue;
                }

                if (airfoilsById.TryGetValue(section.AirfoilId.Value, out var foil)
                    && checkedAirfoilIds.Add(foil.Id)
                    && AeroAsciiSanitizer.ContainsNonAscii(foil.Name))
                {
                    issues.Add(new PreflightIssue(
                        PreflightSeverity.Warning,
                        "NON_ASCII_NAME_AUTO_SANITIZED",
                        $"Wing '{wing.Name}' references airfoil '{foil.Name}' containing non-ASCII characters; it will be automatically sanitized to ASCII on export."));
                }
            }
        }
    }

    private static void CheckPolarReynoldsCollisions(
        IReadOnlyList<double>? polarReynoldsNumbers,
        List<PreflightIssue> issues)
    {
        if (polarReynoldsNumbers is null || polarReynoldsNumbers.Count == 0)
        {
            return;
        }

        var groups = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var re in polarReynoldsNumbers)
        {
            if (!double.IsFinite(re) || re <= 0.0)
            {
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Error,
                    "INVALID_POLAR_REYNOLDS",
                    $"Polar Reynolds number must be a finite positive number, but got {re}."));
                continue;
            }

            var label = string.Create(CultureInfo.InvariantCulture, $"Re{re / 1_000_000.0:F2}");
            if (!groups.TryGetValue(label, out var list))
            {
                list = [];
                groups[label] = list;
            }

            if (!list.Any(existing => Math.Abs(existing - re) <= 1e-6))
            {
                list.Add(re);
            }
        }

        foreach (var (label, values) in groups)
        {
            if (values.Count > 1)
            {
                var formattedValues = string.Join(
                    ", ",
                    values.Select(static v => v.ToString("0.##", CultureInfo.InvariantCulture)));
                issues.Add(new PreflightIssue(
                    PreflightSeverity.Warning,
                    "DUPLICATE_ROUNDED_RE",
                    $"Distinct Reynolds numbers ({formattedValues}) round to the same XFLR5 label '{label}'."));
            }
        }
    }

    private static void CheckMainWingSpanPanelCount(PlaneProject project, List<PreflightIssue> issues)
    {
        const int recommendedMinSpanPanels = 24;
        var wings = project.Parts.OfType<WingPart>().ToArray();
        var mappedMainWingId = project.AeroEdgeMapping?.MainWingId;
        var mainWing = (mappedMainWingId.HasValue ? wings.FirstOrDefault(w => w.Id == mappedMainWingId.Value) : null)
            ?? wings.FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing);

        if (mainWing is null || mainWing.Sections.Count < 2)
        {
            return;
        }

        var totalSpanPanels = mainWing.Sections.Take(mainWing.Sections.Count - 1).Sum(static s => Math.Max(1, s.SpanPanels));
        if (totalSpanPanels < recommendedMinSpanPanels)
        {
            issues.Add(new PreflightIssue(
                PreflightSeverity.Warning,
                "COARSE_SPAN_PANELS",
                $"Main wing '{mainWing.Name}' has only {totalSpanPanels} spanwise panels (< {recommendedMinSpanPanels}); L/D may appear optimistic. Consider 36–40 spanwise panels for convergence."));
        }
    }

    private static void CheckTailZOverlap(PlaneProject project, List<PreflightIssue> issues)
    {
        var hTails = project.Parts
            .OfType<WingPart>()
            .Where(static w => w.Kind == PartKind.HTail || w.Role == PartRole.HorizontalTail)
            .ToArray();

        var vTails = project.Parts
            .OfType<WingPart>()
            .Where(static w => w.Kind == PartKind.VTail || w.Role == PartRole.VerticalTail)
            .ToArray();

        foreach (var hTail in hTails)
        {
            foreach (var vTail in vTails)
            {
                var vTailRootZ = vTail.Origin.Z + (vTail.Sections.Count > 0 ? vTail.Sections[0].SpanPositionMm : 0.0);
                if (Math.Abs(hTail.Origin.Z - vTailRootZ) < TailZOverlapEpsilonMm)
                {
                    issues.Add(new PreflightIssue(
                        PreflightSeverity.Warning,
                        "TAIL_Z_OVERLAP",
                        $"Horizontal tail '{hTail.Name}' Z ({hTail.Origin.Z:F3} mm) overlaps vertical tail '{vTail.Name}' root Z ({vTailRootZ:F3} mm), which can cause panel interference errors in XFLR5/flow5."));
                }
            }
        }
    }
}
