using System.Globalization;
using System.Security;
using System.Text;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Export;

public sealed record Xflr5PolarSpec(
    string Name,
    string AnalysisType,
    double VelocityMs,
    double DensityKgM3,
    double ViscosityM2S,
    bool UsePlaneInertia = true,
    double MassKg = 0.2,
    double[]? CogM = null,
    double[]? InertiaKgM2 = null,
    string ReferenceDimensions = "PLANFORM");

public sealed record Xflr5ExportOptions(
    bool IncludeBody = false,
    double DensityKgM3 = 1.205,
    double ViscosityM2S = 1.512e-5,
    double CruiseSpeedMs = 4.5,
    double TotalMassKg = 0.2,
    double[]? CogM = null,
    double[]? InertiaKgM2 = null,
    IReadOnlyList<Guid>? SelectedPartIds = null,
    IReadOnlyList<Xflr5PolarSpec>? Polars = null);

public sealed record Xflr5ExportResult(
    string PlaneXmlPath,
    IReadOnlyList<string> PolarXmlPaths,
    IReadOnlyList<string> AirfoilDatPaths,
    IReadOnlyList<string> Warnings);

/// <summary>
/// XFLR5 v6.62 互換パッケージ（plane.xml, polar_T*.xml, 翼型 .dat）エクスポーター。
/// </summary>
public static class Xflr5Exporter
{
    private const double MmToMeter = 1.0 / 1000.0;
    private const double DuplicateSpanStepMm = 0.1;
    private const int BodyCrossSectionSamples = 16;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record ResolvedSection(
        double SpanM,
        double ProjSpanM,
        double ChordM,
        double OffsetM,
        double DihedralDeg,
        double TwistDeg,
        int ChordPanels,
        int SpanPanels,
        AirfoilData Foil);

    private sealed record ExportWing(
        string Name,
        string Xflr5Type,
        bool Symmetric,
        bool IsFin,
        bool IsDoubleFin,
        bool IsSymFin,
        Point3D OriginMm,
        double TiltAngleDeg,
        IReadOnlyList<ResolvedSection> Sections);

    private sealed record PendingFile(string FullPath, string Content);

    private sealed record CommittedFile(string TargetPath, string? BackupPath);

    public static Xflr5ExportResult ExportPackage(
        PlaneProject project,
        string outputDirectory,
        Xflr5ExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var opts = options ?? new Xflr5ExportOptions();
        ValidateOptions(opts);

        var warnings = new List<string>();
        var selectedParts = FilterSelectedParts(project.Parts, opts.SelectedPartIds, warnings);
        var airfoilsById = project.Airfoils.ToDictionary(static a => a.Id);
        var plateFoilCache = new Dictionary<int, AirfoilData>();

        SelectXflr5Parts(
            selectedParts,
            project.AeroEdgeMapping,
            opts.IncludeBody,
            airfoilsById,
            plateFoilCache,
            warnings,
            out var primaryFuselage,
            out var exportWings);

        if (exportWings.Count == 0 || !exportWings.Any(static w => w.Xflr5Type == "MAINWING"))
        {
            throw new InvalidOperationException(
                "PlaneProject must include at least one MainWing part to export an XFLR5 package.");
        }

        if (primaryFuselage is not null && primaryFuselage.Stations.Count == 0)
        {
            warnings.Add(
                $"Fuselage '{primaryFuselage.Name}' has no stations; body export skipped and Ignore_Body_Panels kept true.");
            primaryFuselage = null;
        }

        var effectiveIncludeBody = opts.IncludeBody && primaryFuselage is not null;

        // Disambiguate duplicate foil names across distinct Guids so .dat line 1 and XML match verbatim
        var uniqueFoilNames = BuildUniqueFoilNames(exportWings, warnings);

        // Pre-validate and build all output file contents in memory before writing anything to disk
        var pendingDatFiles = new List<PendingFile>();
        var exportedFoilIds = new HashSet<Guid>();
        var usedDatFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var wing in exportWings)
        {
            foreach (var sec in wing.Sections)
            {
                if (!exportedFoilIds.Add(sec.Foil.Id))
                {
                    continue;
                }

                var uniqueName = uniqueFoilNames[sec.Foil.Id];
                var normalizedFoil = sec.Foil with { Name = uniqueName };
                var datContent = XfoilExporter.FormatSeligDat(normalizedFoil);
                var fileName = XfoilExporter.ReserveUniqueDatFileName(uniqueName, usedDatFileNames);
                var fullPath = Path.GetFullPath(Path.Combine(outputDirectory, fileName));
                pendingDatFiles.Add(new PendingFile(fullPath, datContent));
            }
        }

        var planeName = AeroAsciiSanitizer.SanitizeIdentifier(project.Name, "Plane", out var planeNameSanitized);
        if (planeNameSanitized)
        {
            warnings.Add(
                $"Project name '{project.Name}' contained non-ASCII characters and was exported as '{planeName}'.");
        }

        var planeNotes = project.Notes ?? string.Empty;
        if (AeroAsciiSanitizer.ContainsNonAscii(planeNotes))
        {
            planeNotes = AeroAsciiSanitizer.SanitizeIdentifier(planeNotes, string.Empty, out _);
            warnings.Add(
                "Project notes contained non-ASCII characters and were sanitized to ASCII for XFLR5 XML.");
        }

        var bodyName = string.Empty;
        if (primaryFuselage is not null)
        {
            bodyName = AeroAsciiSanitizer.SanitizeIdentifier(primaryFuselage.Name, "Fuselage", out var bodyNameSanitized);
            if (bodyNameSanitized)
            {
                warnings.Add(
                    $"Fuselage name '{primaryFuselage.Name}' contained non-ASCII characters and was exported as '{bodyName}'.");
            }
        }

        var planeXml = BuildPlaneXml(
            planeName,
            planeNotes,
            opts,
            effectiveIncludeBody,
            primaryFuselage,
            bodyName,
            exportWings,
            uniqueFoilNames);
        var planeXmlPath = Path.GetFullPath(Path.Combine(outputDirectory, "plane.xml"));

        var mainWing = exportWings.First(static w => w.Xflr5Type == "MAINWING");
        var refDims = ComputeWingReferenceDimensions(mainWing);

        var polarSpecs = BuildPolarSpecs(opts);
        var pendingPolarFiles = new List<PendingFile>(polarSpecs.Count);
        var usedPolarFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var spec in polarSpecs)
        {
            ValidatePolarSpec(spec);
            var safePolarName = AeroAsciiSanitizer.SanitizeIdentifier(spec.Name, "Polar", out var polarNameSanitized);
            if (polarNameSanitized)
            {
                warnings.Add(
                    $"Polar name '{spec.Name}' contained non-ASCII characters and was exported as '{safePolarName}'.");
            }

            var safeSpec = polarNameSanitized ? spec with { Name = safePolarName } : spec;
            var polarXml = BuildPolarXml(
                planeName,
                safeSpec,
                opts,
                effectiveIncludeBody,
                refDims);
            var fileName = ReservePolarFileName(safeSpec, usedPolarFileNames);
            var polarPath = Path.GetFullPath(Path.Combine(outputDirectory, fileName));
            pendingPolarFiles.Add(new PendingFile(polarPath, polarXml));
        }

        // All validation & serialization succeeded; write every file into a staging
        // directory first, then commit the whole package with rollback on failure.
        var allPendingFiles = new List<PendingFile>(
            pendingDatFiles.Count + 1 + pendingPolarFiles.Count);
        allPendingFiles.AddRange(pendingDatFiles);
        allPendingFiles.Add(new PendingFile(planeXmlPath, planeXml));
        allPendingFiles.AddRange(pendingPolarFiles);

        WritePendingFilesAtomically(outputDirectory, allPendingFiles);

        return new Xflr5ExportResult(
            planeXmlPath,
            pendingPolarFiles.Select(static p => p.FullPath).ToList(),
            pendingDatFiles.Select(static d => d.FullPath).ToList(),
            warnings);
    }

    private static Dictionary<Guid, string> BuildUniqueFoilNames(
        IReadOnlyList<ExportWing> wings,
        List<string> warnings)
    {
        var result = new Dictionary<Guid, string>();
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var wing in wings)
        {
            foreach (var sec in wing.Sections)
            {
                if (result.ContainsKey(sec.Foil.Id))
                {
                    continue;
                }

                var baseName = AeroAsciiSanitizer.SanitizeIdentifier(sec.Foil.Name, "Airfoil", out var foilSanitized);
                var candidate = AeroAsciiSanitizer.MakeUnique(baseName, usedNames);

                if (foilSanitized)
                {
                    warnings.Add(
                        $"Airfoil name '{sec.Foil.Name}' ({sec.Foil.Id}) contained non-ASCII characters and was exported as '{candidate}' in .dat and plane.xml.");
                }
                else if (!string.Equals(candidate, baseName, StringComparison.Ordinal))
                {
                    warnings.Add(
                        $"Multiple distinct airfoils share the name '{baseName}'; renamed '{sec.Foil.Name}' ({sec.Foil.Id}) to '{candidate}' in .dat and plane.xml.");
                }

                result[sec.Foil.Id] = candidate;
            }
        }

        return result;
    }

    private static void ValidateOptions(Xflr5ExportOptions opts)
    {
        NumericGuards.EnsurePositive(opts.DensityKgM3, nameof(opts.DensityKgM3));
        NumericGuards.EnsurePositive(opts.ViscosityM2S, nameof(opts.ViscosityM2S));
        NumericGuards.EnsurePositive(opts.CruiseSpeedMs, nameof(opts.CruiseSpeedMs));
        NumericGuards.EnsureNonNegative(opts.TotalMassKg, nameof(opts.TotalMassKg));
        ValidateVector3(opts.CogM, nameof(opts.CogM));
        ValidateInertia(opts.InertiaKgM2, nameof(opts.InertiaKgM2));
    }

    private static void ValidatePolarSpec(Xflr5PolarSpec spec)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.AnalysisType);
        NumericGuards.EnsurePositive(spec.VelocityMs, nameof(spec.VelocityMs));
        NumericGuards.EnsurePositive(spec.DensityKgM3, nameof(spec.DensityKgM3));
        NumericGuards.EnsurePositive(spec.ViscosityM2S, nameof(spec.ViscosityM2S));
        NumericGuards.EnsureNonNegative(spec.MassKg, nameof(spec.MassKg));
        ValidateVector3(spec.CogM, nameof(spec.CogM));
        ValidateInertia(spec.InertiaKgM2, nameof(spec.InertiaKgM2));
    }

    private static void ValidateVector3(double[]? vec, string paramName)
    {
        if (vec is null)
        {
            return;
        }

        if (vec.Length != 3)
        {
            throw new ArgumentException($"{paramName} must have exactly 3 elements [x, y, z].", paramName);
        }

        for (var i = 0; i < 3; i++)
        {
            NumericGuards.EnsureFinite(vec[i], paramName);
        }
    }

    private static void ValidateInertia(double[]? inertia, string paramName)
    {
        if (inertia is null)
        {
            return;
        }

        if (inertia.Length is not (3 or 4))
        {
            throw new ArgumentException(
                $"{paramName} must have 3 [Ixx, Iyy, Izz] or 4 [Ixx, Iyy, Izz, Ixz] elements.",
                paramName);
        }

        for (var i = 0; i < inertia.Length; i++)
        {
            NumericGuards.EnsureFinite(inertia[i], paramName);
        }
    }

    private static IReadOnlyList<PlanePart> FilterSelectedParts(
        IReadOnlyList<PlanePart> allParts,
        IReadOnlyList<Guid>? selectedPartIds,
        List<string> warnings)
    {
        if (selectedPartIds is null)
        {
            return allParts;
        }

        var selectedSet = selectedPartIds.ToHashSet();
        var availableIds = allParts.Select(static p => p.Id).ToHashSet();
        foreach (var missingId in selectedSet.Where(id => !availableIds.Contains(id)))
        {
            warnings.Add($"Selected part Id '{missingId}' was not found in the project.");
        }

        return allParts.Where(p => selectedSet.Contains(p.Id)).ToList();
    }

    private static void SelectXflr5Parts(
        IReadOnlyList<PlanePart> parts,
        AeroEdgeMappingConfig? aeroEdgeMapping,
        bool includeBody,
        IReadOnlyDictionary<Guid, AirfoilData> airfoilsById,
        IDictionary<int, AirfoilData> plateFoilCache,
        List<string> warnings,
        out FuselagePart? primaryFuselage,
        out List<ExportWing> exportWings)
    {
        primaryFuselage = null;
        exportWings = [];

        var fuselages = parts.OfType<FuselagePart>().ToList();
        if (includeBody && fuselages.Count > 0)
        {
            primaryFuselage = ResolvePreferredPart(
                fuselages,
                aeroEdgeMapping?.FuselageId,
                static f => f.Role == PartRole.Fuselage);

            foreach (var fuselage in fuselages)
            {
                if (primaryFuselage is not null && fuselage.Id != primaryFuselage.Id)
                {
                    warnings.Add($"XFLR5 supports at most 1 body; excluded extra fuselage '{fuselage.Name}'.");
                }
            }
        }

        var allWings = parts.OfType<WingPart>().ToList();
        var assignedIds = new HashSet<Guid>();
        var usedWingNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 1. MainWing (最大 2 枚: AeroEdgeMapping -> PartRole.MainWing -> PartKind.MainWing)
        var mainCandidates = OrderPreferredParts(
            allWings,
            aeroEdgeMapping?.MainWingId,
            static w => w.Role == PartRole.MainWing,
            static w => w.Kind == PartKind.MainWing);

        var mainWingCount = 0;
        foreach (var wing in mainCandidates)
        {
            mainWingCount++;
            if (mainWingCount > 2)
            {
                warnings.Add($"XFLR5 supports at most 2 main wings (biplane); excluded '{wing.Name}'.");
                assignedIds.Add(wing.Id);
                continue;
            }

            var mainType = mainWingCount == 1 ? "MAINWING" : "SECONDWING";
            exportWings.Add(BuildExportWing(
                wing,
                mainType,
                symmetric: wing.Symmetry,
                isFin: false,
                isDoubleFin: false,
                isSymFin: false,
                isMainWingSurface: true,
                airfoilsById,
                plateFoilCache,
                usedWingNames,
                warnings));
            assignedIds.Add(wing.Id);
        }

        // 2. Elevator (HTail / VTailAngled / Canard) と Fin (VTail) を AeroEdgeMapping / PartRole 優先で解決
        var remainingWings = allWings.Where(w => !assignedIds.Contains(w.Id)).ToList();
        var mappedHTail = aeroEdgeMapping?.HTailId is { } hTailId
            ? remainingWings.FirstOrDefault(w => w.Id == hTailId)
            : null;
        var mappedVTail = aeroEdgeMapping?.VTailId is { } vTailId
            ? remainingWings.FirstOrDefault(w => w.Id == vTailId)
            : null;

        WingPart? chosenElevator = null;
        if (mappedHTail is not null)
        {
            chosenElevator = mappedHTail;
        }
        else
        {
            var elevatorCandidates = remainingWings
                .Where(w => mappedVTail is null || w.Id != mappedVTail.Id)
                .ToList();

            chosenElevator =
                elevatorCandidates.FirstOrDefault(static w => w.Role == PartRole.HorizontalTail)
                ?? elevatorCandidates.FirstOrDefault(static w => w.Kind == PartKind.HTail)
                ?? elevatorCandidates.FirstOrDefault(static w => w.Role == PartRole.VTail)
                ?? elevatorCandidates.FirstOrDefault(static w => w.Kind == PartKind.VTailAngled)
                ?? elevatorCandidates.FirstOrDefault(static w => w.Role == PartRole.Canard)
                ?? elevatorCandidates.FirstOrDefault(static w => w.Kind == PartKind.Canard);
        }

        if (chosenElevator is not null)
        {
            assignedIds.Add(chosenElevator.Id);
            if (chosenElevator.Kind == PartKind.Canard || chosenElevator.Role == PartRole.Canard)
            {
                warnings.Add($"Canard '{chosenElevator.Name}' exported as XFLR5 ELEVATOR surface.");
            }

            exportWings.Add(BuildExportWing(
                chosenElevator,
                "ELEVATOR",
                symmetric: chosenElevator.Symmetry,
                isFin: false,
                isDoubleFin: false,
                isSymFin: false,
                isMainWingSurface: false,
                airfoilsById,
                plateFoilCache,
                usedWingNames,
                warnings));
        }

        WingPart? chosenFin = null;
        if (mappedVTail is not null && !assignedIds.Contains(mappedVTail.Id))
        {
            chosenFin = mappedVTail;
        }
        else if (mappedVTail is null)
        {
            var finCandidates = remainingWings.Where(w => !assignedIds.Contains(w.Id)).ToList();
            chosenFin =
                finCandidates.FirstOrDefault(static w => w.Role == PartRole.VerticalTail)
                ?? finCandidates.FirstOrDefault(static w => w.Kind == PartKind.VTail);
        }

        if (chosenFin is not null)
        {
            assignedIds.Add(chosenFin.Id);
            var isVerticalFin = chosenFin.Kind == PartKind.VTail || chosenFin.Role == PartRole.VerticalTail;
            var isDoubleFin = isVerticalFin && chosenFin.Symmetry && Math.Abs(chosenFin.Origin.Y) > 1e-6;
            exportWings.Add(BuildExportWing(
                chosenFin,
                "FIN",
                symmetric: !isVerticalFin && chosenFin.Symmetry,
                isFin: isVerticalFin,
                isDoubleFin: isDoubleFin,
                isSymFin: false,
                isMainWingSurface: false,
                airfoilsById,
                plateFoilCache,
                usedWingNames,
                warnings));
        }

        // 3. 選択されなかった残りパーツに対する警告
        foreach (var part in parts)
        {
            if (part is FuselagePart)
            {
                continue;
            }

            if (part is WingPart wing)
            {
                if (assignedIds.Contains(wing.Id))
                {
                    continue;
                }

                if (wing.Kind == PartKind.VTail || wing.Role == PartRole.VerticalTail)
                {
                    warnings.Add(
                        $"XFLR5 v6.62 supports only 1 FIN wing element; excluded additional VTail '{wing.Name}'. Consolidate twin fins into a single VTail with Symmetry=true and Origin.Y!=0.");
                }
                else if (wing.Kind == PartKind.VTailAngled || wing.Role == PartRole.VTail)
                {
                    warnings.Add($"XFLR5 supports at most 1 elevator/V-tail slot; excluded '{wing.Name}'.");
                }
                else if (wing.Kind == PartKind.Canard || wing.Role == PartRole.Canard)
                {
                    warnings.Add($"XFLR5 supports at most 1 elevator/canard slot; excluded '{wing.Name}'.");
                }
                else
                {
                    warnings.Add($"XFLR5 supports at most 1 elevator; excluded '{wing.Name}'.");
                }
            }
            else
            {
                warnings.Add($"Part '{part.Name}' (Kind: {part.Kind}) is not supported in XFLR5 export and was excluded.");
            }
        }

        if (includeBody && primaryFuselage is null)
        {
            warnings.Add("IncludeBody is enabled, but no FuselagePart was included in selected parts; <has_body> set to false and <Ignore_Body_Panels> set to true.");
        }
    }

    private static TPart? ResolvePreferredPart<TPart>(
        IReadOnlyList<TPart> parts,
        Guid? mappedId,
        Func<TPart, bool> rolePredicate)
        where TPart : PlanePart
    {
        if (mappedId.HasValue)
        {
            var mapped = parts.FirstOrDefault(p => p.Id == mappedId.Value);
            if (mapped is not null)
            {
                return mapped;
            }
        }

        return parts.FirstOrDefault(rolePredicate) ?? parts.FirstOrDefault();
    }

    private static List<TPart> OrderPreferredParts<TPart>(
        IReadOnlyList<TPart> parts,
        Guid? mappedId,
        Func<TPart, bool> rolePredicate,
        Func<TPart, bool> kindPredicate)
        where TPart : PlanePart
    {
        var result = new List<TPart>();
        var seen = new HashSet<Guid>();

        if (mappedId.HasValue)
        {
            var mapped = parts.FirstOrDefault(p => p.Id == mappedId.Value);
            if (mapped is not null && seen.Add(mapped.Id))
            {
                result.Add(mapped);
            }
        }

        foreach (var part in parts)
        {
            if (rolePredicate(part) && seen.Add(part.Id))
            {
                result.Add(part);
            }
        }

        foreach (var part in parts)
        {
            if (kindPredicate(part) && seen.Add(part.Id))
            {
                result.Add(part);
            }
        }

        return result;
    }

    private static ExportWing BuildExportWing(
        WingPart wing,
        string xflr5Type,
        bool symmetric,
        bool isFin,
        bool isDoubleFin,
        bool isSymFin,
        bool isMainWingSurface,
        IReadOnlyDictionary<Guid, AirfoilData> airfoilsById,
        IDictionary<int, AirfoilData> plateFoilCache,
        ISet<string> usedWingNames,
        List<string> warnings)
    {
        if (wing.Sections.Count == 0)
        {
            throw new InvalidOperationException($"Wing '{wing.Name}' has no sections.");
        }

        var warnedPlatePercents = new HashSet<int>();

        AirfoilData ResolveSectionFoil(WingSection sec)
        {
            if (sec.AirfoilId.HasValue)
            {
                if (airfoilsById.TryGetValue(sec.AirfoilId.Value, out var explicitFoil))
                {
                    return explicitFoil;
                }

                throw new InvalidOperationException(
                    $"Wing '{wing.Name}' references missing embedded airfoil Id '{sec.AirfoilId.Value}'.");
            }

            var percent = ComputePlateThicknessPercent(wing, sec);
            if (warnedPlatePercents.Add(percent))
            {
                var ratioText = (percent / 100.0).ToString("0.00", CultureInfo.InvariantCulture);
                var chordMm = Math.Max(sec.ChordMm, 1.0);
                warnings.Add(
                    $"Wing '{wing.Name}' section at y={sec.SpanPositionMm:F1} mm has no AirfoilId; synthesized symmetric thin airfoil '{FormatPlateFoilName(percent)}' (t/c={ratioText}) from plate thickness {wing.EffectivePlateThicknessMm:F2} mm and chord {chordMm:F1} mm.");
            }

            if (!plateFoilCache.TryGetValue(percent, out var plateFoil))
            {
                plateFoil = CreateSymmetricPlateAirfoil(percent);
                plateFoilCache[percent] = plateFoil;
            }

            return plateFoil;
        }

        var first = wing.Sections[0];
        var rootIncidenceDeg = first.IncidenceDeg;
        var originMm = wing.Origin;

        // Build effective projected span sequence before converting projected dSpan -> developed span
        var intermediate = new List<(double ProjSpanMm, double ChordMm, double XOffsetMm, double DihedralDeg, double TwistDeg, int ChordPanels, int SpanPanels, AirfoilData Foil)>(wing.Sections.Count + 1);

        var isMainWing = isMainWingSurface || wing.Kind == PartKind.MainWing;
        var isVertical = wing.Kind == PartKind.VTail;
        var lateralOffsetMm = isVertical ? 0.0 : Math.Abs(wing.Origin.Y);
        var rootSpanMm = lateralOffsetMm + first.SpanPositionMm;
        var spanShiftMm = 0.0;

        if (isVertical)
        {
            if (first.SpanPositionMm > 1e-9)
            {
                // 垂直尾翼は SpanPositionMm を高さ (Z) へ読み替え、翼根を原点へ正規化
                spanShiftMm = first.SpanPositionMm;
                originMm = originMm with { Z = originMm.Z + spanShiftMm };
            }
        }
        else if (isMainWing)
        {
            if (rootSpanMm > 1e-9)
            {
                // SPEC Ch. 7 / AerodynamicsCalculator の extendRootToCenterline と同じく、
                // 主翼は中心線 y=0 まで翼根弦を複製して延長する。
                // Origin.Y > 0 の場合も Position.Y = 0 とし、セクション側へオフセットを繰り込む。
                var firstFoil = ResolveSectionFoil(first);
                var rootTwist = (first.IncidenceDeg - rootIncidenceDeg) - first.WashoutDeg;
                intermediate.Add((
                    ProjSpanMm: 0.0,
                    ChordMm: first.ChordMm,
                    XOffsetMm: first.XOffsetMm,
                    DihedralDeg: 0.0,
                    TwistDeg: rootTwist,
                    ChordPanels: first.ChordPanels,
                    SpanPanels: Math.Max(1, first.SpanPanels / 4),
                    Foil: firstFoil));
                originMm = originMm with { Y = 0.0 };
                spanShiftMm = -lateralOffsetMm;
            }
        }
        else if (symmetric)
        {
            // 対称な非主翼 (HTail / Canard 等) はオフセットを維持し、
            // AerodynamicsCalculator と同じ全幅 (2 * tip) と露出面積 (中心ギャップなし) を保つ。
            if (rootSpanMm > 1e-9)
            {
                warnings.Add(
                    $"Symmetric non-main wing '{wing.Name}' keeps span offset (root y={rootSpanMm:F1} mm) without auto-extending into the fuselage.");
            }
        }
        else if (first.SpanPositionMm > 1e-9)
        {
            // 非対称の片翼はスパン・面積を変えずに翼根を y=0 へ正規化
            spanShiftMm = first.SpanPositionMm;
            warnings.Add(
                $"Non-main wing '{wing.Name}' starts at span={first.SpanPositionMm:F1} mm; shifted root to y=0.0 without auto-extending into fuselage.");
        }

        foreach (var sec in wing.Sections)
        {
            if (sec.ChordMm <= 0.0)
            {
                warnings.Add(
                    $"Wing '{wing.Name}' section at y={sec.SpanPositionMm:F1} mm has zero chord; XFLR5 VLM may require a positive chord.");
            }

            var projSpanMm = sec.SpanPositionMm - spanShiftMm;
            if (intermediate.Count > 0 && projSpanMm <= intermediate[^1].ProjSpanMm + 1e-9)
            {
                projSpanMm = intermediate[^1].ProjSpanMm + DuplicateSpanStepMm;
                warnings.Add(
                    $"Wing '{wing.Name}' had duplicate/non-increasing SpanPositionMm ({sec.SpanPositionMm:F2} mm); adjusted by +{DuplicateSpanStepMm:F1} mm.");
            }

            var foil = ResolveSectionFoil(sec);
            var twistDeg = (sec.IncidenceDeg - rootIncidenceDeg) - sec.WashoutDeg;
            intermediate.Add((
                ProjSpanMm: projSpanMm,
                ChordMm: sec.ChordMm,
                XOffsetMm: sec.XOffsetMm,
                DihedralDeg: sec.DihedralDeg,
                TwistDeg: twistDeg,
                ChordPanels: sec.ChordPanels,
                SpanPanels: sec.SpanPanels,
                Foil: foil));
        }

        if (intermediate.Count < 2)
        {
            throw new InvalidOperationException(
                $"Wing '{wing.Name}' must have at least 2 sections (or MainWing root span > 0 for auto root extension).");
        }

        // 翼根の XOffsetMm を Position.X へ繰り上げ、各セクションの xOffset を相対後退量（翼根=0）へ正規化する
        var rootXOffsetMm = intermediate[0].XOffsetMm;
        if (Math.Abs(rootXOffsetMm) > 1e-9)
        {
            originMm = originMm with { X = originMm.X + rootXOffsetMm };
        }

        // H2: VTail 以外はパネルごとの投影スパン増分 dSpan を dSpan / cos(dihedral) で展開スパンへ累積変換
        var resolved = new List<ResolvedSection>(intermediate.Count);
        // オフセット維持した対称翼では先頭セクションの絶対スパン位置から展開スパンを開始する
        var cumulativeDevelopedMm = intermediate[0].ProjSpanMm;

        for (var i = 0; i < intermediate.Count; i++)
        {
            var cur = intermediate[i];
            if (i > 0)
            {
                var dSpanMm = cur.ProjSpanMm - intermediate[i - 1].ProjSpanMm;
                if (wing.Kind == PartKind.VTail)
                {
                    cumulativeDevelopedMm += dSpanMm;
                }
                else
                {
                    var panelDihedralDeg = intermediate[i - 1].DihedralDeg;
                    var cosDihedral = Math.Cos(panelDihedralDeg * Math.PI / 180.0);
                    if (Math.Abs(cosDihedral) < 1e-3)
                    {
                        warnings.Add(
                            $"Wing '{wing.Name}' panel {i - 1} dihedral ({panelDihedralDeg:F1} deg) is too steep for cosine projection; used raw span increment.");
                        cumulativeDevelopedMm += dSpanMm;
                    }
                    else
                    {
                        cumulativeDevelopedMm += dSpanMm / cosDihedral;
                    }
                }
            }

            resolved.Add(new ResolvedSection(
                SpanM: cumulativeDevelopedMm * MmToMeter,
                ProjSpanM: cur.ProjSpanMm * MmToMeter,
                ChordM: cur.ChordMm * MmToMeter,
                OffsetM: (cur.XOffsetMm - rootXOffsetMm) * MmToMeter,
                DihedralDeg: cur.DihedralDeg,
                TwistDeg: cur.TwistDeg,
                ChordPanels: cur.ChordPanels,
                SpanPanels: cur.SpanPanels,
                Foil: cur.Foil));
        }

        var baseWingName = AeroAsciiSanitizer.SanitizeIdentifier(
            wing.Name,
            AeroAsciiSanitizer.GetPartFallbackName(wing.Kind, wing.Role),
            out var wingNameSanitized);
        var exportWingName = AeroAsciiSanitizer.MakeUnique(baseWingName, usedWingNames);
        if (wingNameSanitized)
        {
            warnings.Add(
                $"Wing name '{wing.Name}' contained non-ASCII characters and was exported as '{exportWingName}'.");
        }
        else if (!string.Equals(exportWingName, baseWingName, StringComparison.Ordinal))
        {
            warnings.Add(
                $"Duplicate wing name '{baseWingName}' renamed to '{exportWingName}' for XFLR5 export.");
        }

        return new ExportWing(
            Name: exportWingName,
            Xflr5Type: xflr5Type,
            Symmetric: symmetric,
            IsFin: isFin,
            IsDoubleFin: isDoubleFin,
            IsSymFin: isSymFin,
            OriginMm: originMm,
            TiltAngleDeg: rootIncidenceDeg,
            Sections: resolved);
    }

    private static int ComputePlateThicknessPercent(WingPart wing, WingSection section)
    {
        var chordMm = Math.Max(section.ChordMm, 1.0);
        var ratio = Math.Clamp(wing.EffectivePlateThicknessMm / chordMm, 0.005, 0.12);
        return Math.Clamp((int)Math.Round(ratio * 100.0, MidpointRounding.AwayFromZero), 1, 12);
    }

    private static string FormatPlateFoilName(int percent) =>
        $"PLATE{percent.ToString("00", CultureInfo.InvariantCulture)}";

    private static AirfoilData CreateSymmetricPlateAirfoil(int percent)
    {
        var code = $"00{percent.ToString("00", CultureInfo.InvariantCulture)}";
        var foil = Naca4Generator.Generate(code);
        return foil with { Name = FormatPlateFoilName(percent) };
    }

    private static void WritePendingFilesAtomically(
        string outputDirectory,
        IReadOnlyList<PendingFile> pendingFiles)
    {
        if (pendingFiles.Count == 0)
        {
            return;
        }

        var outputRoot = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(outputRoot);
        var stagingRoot = Path.Combine(outputRoot, $".export_stage_{Guid.NewGuid():N}");
        var backupRoot = Path.Combine(stagingRoot, "backup");
        Directory.CreateDirectory(stagingRoot);

        var journal = new List<CommittedFile>(pendingFiles.Count);
        try
        {
            // 1. 全ファイルをステージング領域へ生成・書き込みする
            foreach (var pending in pendingFiles)
            {
                var relativePath = GetRelativeExportPath(outputRoot, pending.FullPath);
                var stagedPath = Path.Combine(stagingRoot, relativePath);
                var stagedDirectory = Path.GetDirectoryName(stagedPath);
                if (!string.IsNullOrEmpty(stagedDirectory))
                {
                    Directory.CreateDirectory(stagedDirectory);
                }

                AtomicFileWriter.WriteTextAtomically(stagedPath, pending.Content, Utf8NoBom);
            }

            // 2. 既存ファイルを退避してからステージング済みファイルを一括反映する
            foreach (var pending in pendingFiles)
            {
                var relativePath = GetRelativeExportPath(outputRoot, pending.FullPath);
                var stagedPath = Path.Combine(stagingRoot, relativePath);
                var targetPath = Path.GetFullPath(pending.FullPath);
                var targetDirectory = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(targetDirectory))
                {
                    Directory.CreateDirectory(targetDirectory);
                }

                string? backupPath = null;
                if (File.Exists(targetPath))
                {
                    backupPath = Path.Combine(backupRoot, relativePath);
                    var backupDirectory = Path.GetDirectoryName(backupPath);
                    if (!string.IsNullOrEmpty(backupDirectory))
                    {
                        Directory.CreateDirectory(backupDirectory);
                    }

                    File.Move(targetPath, backupPath, overwrite: true);
                }

                journal.Add(new CommittedFile(targetPath, backupPath));
                File.Move(stagedPath, targetPath, overwrite: false);
            }
        }
        catch
        {
            RollbackCommittedFiles(journal);
            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    private static string GetRelativeExportPath(string outputRoot, string fullPath)
    {
        var relativePath = Path.GetRelativePath(outputRoot, Path.GetFullPath(fullPath));
        if (Path.IsPathRooted(relativePath)
            || relativePath == ".."
            || relativePath.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            || relativePath.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Export file path '{fullPath}' must be inside the output directory '{outputRoot}'.");
        }

        return relativePath;
    }

    private static void RollbackCommittedFiles(IReadOnlyList<CommittedFile> journal)
    {
        for (var i = journal.Count - 1; i >= 0; i--)
        {
            var entry = journal[i];
            try
            {
                if (File.Exists(entry.TargetPath))
                {
                    File.Delete(entry.TargetPath);
                }

                if (entry.BackupPath is not null && File.Exists(entry.BackupPath))
                {
                    var targetDirectory = Path.GetDirectoryName(entry.TargetPath);
                    if (!string.IsNullOrEmpty(targetDirectory))
                    {
                        Directory.CreateDirectory(targetDirectory);
                    }

                    File.Move(entry.BackupPath, entry.TargetPath, overwrite: true);
                }
            }
            catch
            {
                // ロールバック中の二次失敗は元の例外を優先する
            }
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // ステージング領域の掃除失敗は本処理を妨げない
        }
    }

    private static string BuildPlaneXml(
        string planeName,
        string description,
        Xflr5ExportOptions options,
        bool effectiveIncludeBody,
        FuselagePart? fuselage,
        string bodyName,
        IReadOnlyList<ExportWing> wings,
        IReadOnlyDictionary<Guid, string> uniqueFoilNames)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE explane>\n");
        sb.Append("<explane version=\"1.0\">\n");
        sb.Append("    <Units>\n");
        sb.Append("        <length_unit_to_meter>1</length_unit_to_meter>\n");
        sb.Append("        <mass_unit_to_kg>1</mass_unit_to_kg>\n");
        sb.Append("    </Units>\n");
        sb.Append("    <Plane>\n");
        AppendTag(sb, 8, "Name", planeName);
        AppendTag(sb, 8, "Description", description ?? string.Empty);

        var cog = options.CogM ?? [0.0, 0.0, 0.0];
        if (options.TotalMassKg > 0.0)
        {
            sb.Append("        <Inertia>\n");
            if (EquivalentInertiaPointMasses.HasNonZeroDiagonalInertia(options.InertiaKgM2))
            {
                var inertia = options.InertiaKgM2!;
                var ixz = inertia.Length >= 4 ? inertia[3] : 0.0;
                var pointMasses = EquivalentInertiaPointMasses.Build(
                    options.TotalMassKg,
                    cog,
                    inertia[0],
                    inertia[1],
                    inertia[2],
                    ixz);
                foreach (var pm in pointMasses)
                {
                    sb.Append("            <Point_Mass>\n");
                    AppendTag(sb, 16, "Tag", pm.Tag);
                    AppendTag(sb, 16, "Mass", FormatFixed(pm.MassKg, 8));
                    AppendTag(sb, 16, "coordinates", $"{FormatFixed(pm.Xm, 6)}, {FormatFixed(pm.Ym, 6)}, {FormatFixed(pm.Zm, 6)}");
                    sb.Append("            </Point_Mass>\n");
                }
            }
            else
            {
                sb.Append("            <Point_Mass>\n");
                AppendTag(sb, 16, "Tag", "TotalMass");
                AppendTag(sb, 16, "Mass", FormatFixed(options.TotalMassKg, 6));
                AppendTag(sb, 16, "coordinates", $"{FormatFixed(cog[0], 6)}, {FormatFixed(cog[1], 6)}, {FormatFixed(cog[2], 6)}");
                sb.Append("            </Point_Mass>\n");
            }
            sb.Append("        </Inertia>\n");
        }
        else
        {
            sb.Append("        <Inertia/>\n");
        }

        AppendTag(sb, 8, "has_body", FormatBool(effectiveIncludeBody));

        if (effectiveIncludeBody && fuselage is not null)
        {
            AppendBodyXml(sb, fuselage, bodyName);
        }

        foreach (var wing in wings)
        {
            AppendWingXml(sb, wing, uniqueFoilNames);
        }

        sb.Append("    </Plane>\n");
        sb.Append("</explane>\n");
        return sb.ToString();
    }

    private static void AppendBodyXml(StringBuilder sb, FuselagePart fuselage, string bodyName)
    {
        var rightHalfFrames = new List<(double XMm, List<Point2D> RightHalf)>(fuselage.Stations.Count);
        foreach (var station in fuselage.Stations)
        {
            var profile = CrossSectionGenerator.GenerateAtX(fuselage, station.XMm, BodyCrossSectionSamples);
            // CrossSectionGenerator は 12 時 (上端 Y=0) 始点・時計回りで出力するため、前半 (0..N/2) が右半断面 (Y >= 0, 上端->下端)
            var halfCount = (BodyCrossSectionSamples / 2) + 1;
            var rightHalf = profile.OuterContour
                .Take(halfCount)
                .Select(static pt => new Point2D(Math.Max(0.0, pt.X), pt.Y))
                .ToList();
            rightHalfFrames.Add((station.XMm, rightHalf));
        }

        var xPanels = Math.Max(4, fuselage.Stations.Count * 2);
        var hoopPanels = Math.Max(8, rightHalfFrames.Max(static f => Math.Max(1, f.RightHalf.Count - 1)));

        sb.Append("        <body>\n");
        AppendTag(sb, 12, "Name", bodyName);
        sb.Append("            <Color>\n");
        AppendTag(sb, 16, "red", "170");
        AppendTag(sb, 16, "green", "170");
        AppendTag(sb, 16, "blue", "175");
        AppendTag(sb, 16, "alpha", "255");
        sb.Append("            </Color>\n");
        AppendTag(sb, 12, "Description", string.Empty);
        AppendTag(
            sb,
            12,
            "Position",
            $"{FormatFixed(fuselage.Origin.X * MmToMeter, 6)}, {FormatFixed(fuselage.Origin.Y * MmToMeter, 6)}, {FormatFixed(fuselage.Origin.Z * MmToMeter, 6)}");
        AppendTag(sb, 12, "Type", "FLATPANELS");
        sb.Append("            <Inertia>\n");
        AppendTag(sb, 16, "Volume_Mass", FormatFixed(0.0, 6));
        sb.Append("            </Inertia>\n");
        AppendTag(sb, 12, "x_panels", xPanels.ToString(CultureInfo.InvariantCulture));
        AppendTag(sb, 12, "hoop_panels", hoopPanels.ToString(CultureInfo.InvariantCulture));

        foreach (var (xMm, rightHalf) in rightHalfFrames)
        {
            var xM = xMm * MmToMeter;
            sb.Append("            <frame>\n");
            AppendTag(sb, 16, "Position", $"{FormatFixed(xM, 6)}, {FormatFixed(0.0, 6)}, {FormatFixed(0.0, 6)}");
            AppendTag(sb, 16, "h_panels", "2");
            foreach (var pt in rightHalf)
            {
                var yM = pt.X * MmToMeter;
                var zM = pt.Y * MmToMeter;
                AppendTag(sb, 16, "point", $"{FormatFixed(xM, 6)}, {FormatFixed(yM, 6)}, {FormatFixed(zM, 6)}");
            }
            sb.Append("            </frame>\n");
        }

        sb.Append("        </body>\n");
    }

    private static void AppendWingXml(
        StringBuilder sb,
        ExportWing wing,
        IReadOnlyDictionary<Guid, string> uniqueFoilNames)
    {
        var (r, g, b) = wing.Xflr5Type switch
        {
            "MAINWING" => (186, 206, 250),
            "SECONDWING" => (186, 230, 200),
            "ELEVATOR" => (230, 210, 160),
            "FIN" => (220, 180, 180),
            _ => (200, 200, 200)
        };

        sb.Append("        <wing>\n");
        AppendTag(sb, 12, "Name", wing.Name);
        AppendTag(sb, 12, "Type", wing.Xflr5Type);
        sb.Append("            <Color>\n");
        AppendTag(sb, 16, "red", r.ToString(CultureInfo.InvariantCulture));
        AppendTag(sb, 16, "green", g.ToString(CultureInfo.InvariantCulture));
        AppendTag(sb, 16, "blue", b.ToString(CultureInfo.InvariantCulture));
        AppendTag(sb, 16, "alpha", "255");
        sb.Append("            </Color>\n");
        AppendTag(sb, 12, "Description", string.Empty);
        AppendTag(
            sb,
            12,
            "Position",
            $"{FormatFixed(wing.OriginMm.X * MmToMeter, 6)}, {FormatFixed(wing.OriginMm.Y * MmToMeter, 6)}, {FormatFixed(wing.OriginMm.Z * MmToMeter, 6)}");
        AppendTag(sb, 12, "Tilt_angle", FormatFixed(wing.TiltAngleDeg, 3));
        AppendTag(sb, 12, "Symetric", FormatBool(wing.Symmetric));
        AppendTag(sb, 12, "isFin", FormatBool(wing.IsFin));
        AppendTag(sb, 12, "isDoubleFin", FormatBool(wing.IsDoubleFin));
        AppendTag(sb, 12, "isSymFin", FormatBool(wing.IsSymFin));
        sb.Append("            <Inertia>\n");
        AppendTag(sb, 16, "Volume_Mass", FormatFixed(0.0, 6));
        sb.Append("            </Inertia>\n");
        sb.Append("            <Sections>\n");

        foreach (var sec in wing.Sections)
        {
            var foilName = uniqueFoilNames[sec.Foil.Id];
            sb.Append("                <Section>\n");
            AppendTag(sb, 20, "y_position", FormatFixed(sec.SpanM, 6));
            AppendTag(sb, 20, "Chord", FormatFixed(sec.ChordM, 6));
            AppendTag(sb, 20, "xOffset", FormatFixed(sec.OffsetM, 6));
            AppendTag(sb, 20, "Dihedral", FormatFixed(sec.DihedralDeg, 3));
            AppendTag(sb, 20, "Twist", FormatFixed(sec.TwistDeg, 3));
            AppendTag(sb, 20, "x_number_of_panels", sec.ChordPanels.ToString(CultureInfo.InvariantCulture));
            AppendTag(sb, 20, "x_panel_distribution", "COSINE");
            AppendTag(sb, 20, "y_number_of_panels", sec.SpanPanels.ToString(CultureInfo.InvariantCulture));
            AppendTag(sb, 20, "y_panel_distribution", "COSINE");
            AppendTag(sb, 20, "Left_Side_FoilName", foilName);
            AppendTag(sb, 20, "Right_Side_FoilName", foilName);
            sb.Append("                </Section>\n");
        }

        sb.Append("            </Sections>\n");
        sb.Append("        </wing>\n");
    }

    private static IReadOnlyList<Xflr5PolarSpec> BuildPolarSpecs(Xflr5ExportOptions opts)
    {
        if (opts.Polars is not null)
        {
            return opts.Polars;
        }

        // H1: 慣性テンソルが明示指定された場合は Use_Plane_Inertia=false とし、Polar 側の値をソルバへ渡す
        var usePlaneInertia = opts.InertiaKgM2 is null;

        return
        [
            new Xflr5PolarSpec(
                Name: "T1-VLM2",
                AnalysisType: "FIXEDSPEEDPOLAR",
                VelocityMs: opts.CruiseSpeedMs,
                DensityKgM3: opts.DensityKgM3,
                ViscosityM2S: opts.ViscosityM2S,
                UsePlaneInertia: usePlaneInertia,
                MassKg: opts.TotalMassKg,
                CogM: opts.CogM,
                InertiaKgM2: opts.InertiaKgM2,
                ReferenceDimensions: "PLANFORM"),
            new Xflr5PolarSpec(
                Name: "T2-VLM2",
                AnalysisType: "FIXEDLIFTPOLAR",
                VelocityMs: opts.CruiseSpeedMs,
                DensityKgM3: opts.DensityKgM3,
                ViscosityM2S: opts.ViscosityM2S,
                UsePlaneInertia: usePlaneInertia,
                MassKg: opts.TotalMassKg,
                CogM: opts.CogM,
                InertiaKgM2: opts.InertiaKgM2,
                ReferenceDimensions: "PLANFORM"),
            new Xflr5PolarSpec(
                Name: "T7-VLM2",
                AnalysisType: "STABILITYPOLAR",
                VelocityMs: opts.CruiseSpeedMs,
                DensityKgM3: opts.DensityKgM3,
                ViscosityM2S: opts.ViscosityM2S,
                UsePlaneInertia: usePlaneInertia,
                MassKg: opts.TotalMassKg,
                CogM: opts.CogM,
                InertiaKgM2: opts.InertiaKgM2,
                ReferenceDimensions: "PLANFORM")
        ];
    }

    private sealed record WingReferenceDimensions(
        double PlanformAreaM2,
        double PlanformSpanM,
        double ProjectedAreaM2,
        double ProjectedSpanM,
        double MacM);

    private static string BuildPolarXml(
        string planeName,
        Xflr5PolarSpec spec,
        Xflr5ExportOptions options,
        bool effectiveIncludeBody,
        WingReferenceDimensions referenceDimensions)
    {
        var analysisType = NormalizeAnalysisType(spec.AnalysisType);
        var refDims = NormalizeReferenceDimensions(spec.ReferenceDimensions);
        var (refAreaM2, refSpanM, refChordM) = refDims == "PROJECTEDREFDIM"
            ? (referenceDimensions.ProjectedAreaM2, referenceDimensions.ProjectedSpanM, referenceDimensions.MacM)
            : (referenceDimensions.PlanformAreaM2, referenceDimensions.PlanformSpanM, referenceDimensions.MacM);
        var cog = spec.CogM ?? options.CogM ?? [0.0, 0.0, 0.0];
        var rawInertia = spec.InertiaKgM2 ?? options.InertiaKgM2;
        var inertia = NormalizeInertia4(rawInertia);
        var usePlaneInertia = spec.UsePlaneInertia && rawInertia is null;

        // H1: flow5 v7.13+ (+sum(m*dx*dz)) と異なり XFLR5 v6.62 は負号規約 (-sum(m*dx*dz)) を用いるため符号反転する
        var xflr5Ixz = -inertia[3];

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE Plane_Polar>\n");
        sb.Append("<Plane_Polar version=\"1.0\">\n");
        sb.Append("    <Units>\n");
        sb.Append("        <length_unit_to_meter>1</length_unit_to_meter>\n");
        sb.Append("        <area_unit_to_m2>1</area_unit_to_m2>\n");
        sb.Append("        <mass_unit_to_kg>1</mass_unit_to_kg>\n");
        sb.Append("        <speed_unit_to_ms>1</speed_unit_to_ms>\n");
        sb.Append("        <inertia_unit_to_kgm2>1</inertia_unit_to_kgm2>\n");
        sb.Append("    </Units>\n");
        sb.Append("    <Polar>\n");
        AppendTag(sb, 8, "Polar_Name", spec.Name);
        AppendTag(sb, 8, "Plane_Name", planeName);
        AppendTag(sb, 8, "Type", analysisType);
        AppendTag(sb, 8, "Method", "PANELMETHOD");
        AppendTag(sb, 8, "Ignore_Body_Panels", FormatBool(!effectiveIncludeBody));
        AppendTag(sb, 8, "Use_VLM1", "false");
        AppendTag(sb, 8, "Viscous_Analysis", "true");
        AppendTag(sb, 8, "Thin_Surfaces", "true");
        AppendTag(sb, 8, "Tilted_Analysis", "false");
        AppendTag(sb, 8, "Ground_Effect", "false");
        AppendTag(sb, 8, "Ground_Height", FormatFixed(0.0, 6));
        AppendTag(sb, 8, "Viscosity", spec.ViscosityM2S.ToString("0.000000e+0", CultureInfo.InvariantCulture));
        AppendTag(sb, 8, "Density", FormatFixed(spec.DensityKgM3, 5));
        AppendTag(sb, 8, "Fixed_Velocity", FormatFixed(spec.VelocityMs, 4));
        AppendTag(sb, 8, "Fixed_AOA", FormatFixed(0.0, 4));
        AppendTag(sb, 8, "Fixed_Bank_Angle", FormatFixed(0.0, 4));
        AppendTag(sb, 8, "Fixed_SideSlip", FormatFixed(0.0, 4));
        AppendTag(sb, 8, "Reference_Dimensions", refDims);
        AppendTag(sb, 8, "Reference_Area", FormatFixed(refAreaM2, 6));
        AppendTag(sb, 8, "Reference_Span_Length", FormatFixed(refSpanM, 6));
        AppendTag(sb, 8, "Reference_Chord_Length", FormatFixed(refChordM, 6));
        sb.Append("        <ExtraDrag>\n");
        for (var i = 1; i <= 4; i++)
        {
            AppendTag(sb, 12, $"ExtraDragCoef_{i}", FormatFixed(0.0, 6));
            AppendTag(sb, 12, $"ExtraDragArea_{i}", FormatFixed(0.0, 6));
        }
        sb.Append("        </ExtraDrag>\n");
        AppendTag(sb, 8, "Use_Plane_Inertia", FormatBool(usePlaneInertia));
        sb.Append("        <Inertia_Value>\n");
        AppendTag(sb, 12, "Mass", FormatFixed(spec.MassKg, 6));
        AppendTag(sb, 12, "CoG", $"{FormatFixed(cog[0], 6)} {FormatFixed(cog[1], 6)} {FormatFixed(cog[2], 6)}");
        AppendTag(sb, 12, "CoG_Ixx", FormatFixed(inertia[0], 8));
        AppendTag(sb, 12, "CoG_Iyy", FormatFixed(inertia[1], 8));
        AppendTag(sb, 12, "CoG_Izz", FormatFixed(inertia[2], 8));
        sb.Append("            <!-- XFLR5 v6.62 uses -sum(m*dx*dz), opposite sign to flow5 v7.13+ (+sum(m*dx*dz)) -->\n");
        AppendTag(sb, 12, "CoG_Ixz", FormatFixed(xflr5Ixz, 8));
        sb.Append("        </Inertia_Value>\n");
        sb.Append("        <Inertia_gains>\n");
        AppendTag(sb, 12, "Mass_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "CoG_x_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "CoG_z_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "Ixx_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "Iyy_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "Izz_gain", FormatFixed(0.0, 5));
        AppendTag(sb, 12, "Ixz_gain", FormatFixed(0.0, 5));
        sb.Append("        </Inertia_gains>\n");
        sb.Append("        <Angle_gains/>\n");
        sb.Append("    </Polar>\n");
        sb.Append("</Plane_Polar>\n");
        return sb.ToString();
    }

    private static string NormalizeAnalysisType(string analysisType)
    {
        var upper = analysisType.Trim().ToUpperInvariant();
        return upper switch
        {
            "FIXEDSPEEDPOLAR" or "T1" => "FIXEDSPEEDPOLAR",
            "FIXEDLIFTPOLAR" or "T2" => "FIXEDLIFTPOLAR",
            "FIXEDAOAPOLAR" or "T4" => "FIXEDAOAPOLAR",
            "STABILITYPOLAR" or "T7" => "STABILITYPOLAR",
            _ => throw new ArgumentException(
                $"Unsupported XFLR5 AnalysisType '{analysisType}'. Expected FIXEDSPEEDPOLAR, FIXEDLIFTPOLAR, or STABILITYPOLAR.",
                nameof(analysisType))
        };
    }

    private static string NormalizeReferenceDimensions(string referenceDimensions)
    {
        var upper = referenceDimensions.Trim().ToUpperInvariant();
        return upper switch
        {
            "PLANFORM" or "PLANFORMREFDIM" => "PLANFORMREFDIM",
            "PROJECTED" or "PROJECTEDREFDIM" => "PROJECTEDREFDIM",
            "MANUAL" or "MANUALREFDIM" => "MANUALREFDIM",
            _ => throw new ArgumentException(
                $"Unsupported ReferenceDimensions '{referenceDimensions}'. Expected PLANFORM, PROJECTED, or MANUAL.",
                nameof(referenceDimensions))
        };
    }

    private static double[] NormalizeInertia4(double[]? inertia)
    {
        if (inertia is null)
        {
            return [0.0, 0.0, 0.0, 0.0];
        }

        return inertia.Length == 4
            ? [inertia[0], inertia[1], inertia[2], inertia[3]]
            : [inertia[0], inertia[1], inertia[2], 0.0];
    }

    private static string ReservePolarFileName(Xflr5PolarSpec spec, ISet<string> usedFileNames)
    {
        var normalizedType = NormalizeAnalysisType(spec.AnalysisType);
        var defaultStem = normalizedType switch
        {
            "FIXEDSPEEDPOLAR" => "polar_T1",
            "FIXEDLIFTPOLAR" => "polar_T2",
            "FIXEDAOAPOLAR" => "polar_T4",
            "STABILITYPOLAR" => "polar_T7",
            _ => "polar"
        };

        if (usedFileNames.Add((defaultStem + ".xml").ToLowerInvariant()))
        {
            return defaultStem + ".xml";
        }

        var safeName = XfoilExporter.SanitizeFileName(spec.Name);
        var candidate = $"polar_{safeName}.xml";
        var suffix = 2;
        while (!usedFileNames.Add(candidate.ToLowerInvariant()))
        {
            candidate = $"polar_{safeName}_{suffix}.xml";
            suffix++;
        }

        return candidate;
    }

    private static WingReferenceDimensions ComputeWingReferenceDimensions(ExportWing wing)
    {
        var halfPlanformArea = 0.0;
        var halfProjectedArea = 0.0;
        var halfMacNum = 0.0;

        for (var i = 1; i < wing.Sections.Count; i++)
        {
            var a = wing.Sections[i - 1];
            var b = wing.Sections[i];
            var dy = b.SpanM - a.SpanM;
            if (dy > 0.0)
            {
                halfPlanformArea += 0.5 * (a.ChordM + b.ChordM) * dy;
                halfMacNum += dy * (a.ChordM * a.ChordM + a.ChordM * b.ChordM + b.ChordM * b.ChordM) / 3.0;
            }

            var dyProj = b.ProjSpanM - a.ProjSpanM;
            if (dyProj > 0.0)
            {
                halfProjectedArea += 0.5 * (a.ChordM + b.ChordM) * dyProj;
            }
        }

        var factor = wing.Symmetric ? 2.0 : 1.0;
        var planformArea = factor * halfPlanformArea;
        var projectedArea = factor * halfProjectedArea;
        var planformSpan = factor * wing.Sections[^1].SpanM;
        // 翼根オフセット (Origin.Y / 先頭セクションの SpanPositionMm) を維持した対称翼でも
        // 実翼幅と一致するよう、投影スパンは最終セクションの絶対投影スパンから算出する。
        var projectedSpan = factor * wing.Sections[^1].ProjSpanM;
        var mac = planformArea > 0.0 ? factor * halfMacNum / planformArea : 0.0;
        return new WingReferenceDimensions(planformArea, planformSpan, projectedArea, projectedSpan, mac);
    }

    private static void AppendTag(StringBuilder sb, int indent, string tag, string value)
    {
        sb.Append(' ', indent)
          .Append('<').Append(tag).Append('>')
          .Append(SecurityElement.Escape(value) ?? string.Empty)
          .Append("</").Append(tag).Append(">\n");
    }

    private static string FormatFixed(double value, int decimals)
    {
        var clean = value == 0.0 ? 0.0 : value;
        return clean.ToString("F" + decimals, CultureInfo.InvariantCulture);
    }

    private static string FormatBool(bool value) => value ? "true" : "false";
}
