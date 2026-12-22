using System.Globalization;
using System.Text;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Export;

public sealed record Flow5MassComponent(string Name, double MassKg, double[] PositionM);

public sealed record Flow5ExportOptions(
    double DensityKgM3 = 1.205,
    double ViscosityM2S = 1.512e-5,
    double CruiseSpeedMs = 4.5,
    double TotalMassKg = 0.2,
    double[]? CogM = null,
    IReadOnlyList<double>? PolarReynolds = null,
    double NCrit = 9.0,
    IReadOnlyList<Flow5MassComponent>? MassComponents = null,
    double[]? InertiaKgM2 = null);

public sealed record Flow5ExportResult(
    string DesignYamlPath,
    IReadOnlyList<string> AirfoilDatPaths,
    IReadOnlyList<string> Warnings);

/// <summary>
/// flow5ctl 互換の design.yaml (schema: flow5ctl/design/1) および airfoils/*.dat エクスポーター。
/// </summary>
public static class Flow5Exporter
{
    private const double MmToMeter = 1.0 / 1000.0;
    private const double MinChordM = 0.001;
    private const double DuplicateSpanStepMm = 0.1;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> YamlBoolAndNullLiterals = new(StringComparer.OrdinalIgnoreCase)
    {
        "true", "false", "yes", "no", "on", "off", "y", "n", "null", "~"
    };

    private sealed record YamlSection(
        double YM,
        double ChordM,
        double OffsetM,
        double DihedralDeg,
        double TwistDeg,
        Guid AirfoilId,
        int Chordwise,
        int Spanwise);

    private sealed record YamlSurface(
        string Name,
        string Role,
        Point3D OriginMm,
        double IncidenceDeg,
        bool Symmetric,
        int Count,
        int Chordwise,
        int Spanwise,
        IReadOnlyList<YamlSection> Sections);

    private sealed record AirfoilEntry(AirfoilData Airfoil, string NormalizedName, string FileName);

    private sealed record BuiltDesign(
        string Yaml,
        IReadOnlyList<AirfoilEntry> Airfoils,
        IReadOnlyList<string> Warnings);

    public static string BuildDesignYaml(PlaneProject project, Flow5ExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        var opts = options ?? new Flow5ExportOptions();
        ValidateOptions(opts);
        return BuildDesignCore(project, opts).Yaml;
    }

    public static Flow5ExportResult ExportDesign(
        PlaneProject project,
        string outputDirectory,
        Flow5ExportOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var opts = options ?? new Flow5ExportOptions();
        ValidateOptions(opts);

        var built = BuildDesignCore(project, opts);

        // Pre-format all payloads before touching the filesystem
        var airfoilsDir = Path.Combine(outputDirectory, "airfoils");
        var pendingDatFiles = new List<(string Path, string Content)>(built.Airfoils.Count);
        foreach (var entry in built.Airfoils)
        {
            var normalizedFoil = entry.Airfoil with { Name = entry.NormalizedName };
            var datContent = XfoilExporter.FormatSeligDat(normalizedFoil);
            var datPath = Path.GetFullPath(Path.Combine(airfoilsDir, entry.FileName));
            pendingDatFiles.Add((datPath, datContent));
        }

        var designYamlPath = Path.GetFullPath(Path.Combine(outputDirectory, "design.yaml"));
        var pendingFiles = new List<(string FullPath, string Content)>(pendingDatFiles.Count + 1);
        pendingFiles.AddRange(pendingDatFiles);
        pendingFiles.Add((designYamlPath, built.Yaml));

        // Write every file into a staging directory first, then commit the whole
        // package with rollback on failure so old/new files are never mixed.
        WritePendingFilesAtomically(outputDirectory, pendingFiles);

        return new Flow5ExportResult(
            designYamlPath,
            pendingDatFiles.Select(static d => d.Path).ToList(),
            built.Warnings);
    }

    private static BuiltDesign BuildDesignCore(PlaneProject project, Flow5ExportOptions opts)
    {
        var warnings = new List<string>();
        var airfoilsById = project.Airfoils.ToDictionary(static a => a.Id);
        var plateFoilCache = new Dictionary<int, AirfoilData>();

        var referencedFoils = new List<AirfoilData>();
        var referencedFoilIds = new HashSet<Guid>();

        void RegisterFoil(AirfoilData foil)
        {
            if (referencedFoilIds.Add(foil.Id))
            {
                referencedFoils.Add(foil);
            }
        }

        var allWings = project.Parts.OfType<WingPart>().ToList();
        var mapping = project.AeroEdgeMapping;
        var assignedIds = new HashSet<Guid>();

        var mainWings = OrderPreferredParts(
            allWings,
            mapping?.MainWingId,
            static w => w.Role == PartRole.MainWing,
            static w => w.Kind == PartKind.MainWing);

        if (mainWings.Count == 0)
        {
            throw new InvalidOperationException(
                "PlaneProject must include at least one MainWing part to export a flow5ctl design.");
        }

        var primaryMainWing = mainWings[0];
        assignedIds.Add(primaryMainWing.Id);
        var primaryMain = ConvertSurface(
            primaryMainWing,
            "main",
            count: 1,
            airfoilsById,
            plateFoilCache,
            RegisterFoil,
            warnings,
            isMainWingSurface: true);

        var remainingWings = allWings.Where(w => !assignedIds.Contains(w.Id)).ToList();
        var mappedHTail = mapping?.HTailId is { } hTailId
            ? remainingWings.FirstOrDefault(w => w.Id == hTailId)
            : null;
        var mappedVTail = mapping?.VTailId is { } vTailId
            ? remainingWings.FirstOrDefault(w => w.Id == vTailId)
            : null;

        var hTails = OrderPreferredParts(
            remainingWings.Where(w => mappedVTail is null || w.Id != mappedVTail.Id).ToList(),
            mappedHTail?.Id,
            static w => w.Role == PartRole.HorizontalTail,
            static w => w.Kind == PartKind.HTail);

        var vTails = OrderPreferredParts(
            remainingWings.Where(w => mappedHTail is null || w.Id != mappedHTail.Id).ToList(),
            mappedVTail?.Id,
            static w => w.Role == PartRole.VerticalTail,
            static w => w.Kind == PartKind.VTail);

        var vTailsAngled = OrderPreferredParts(
            remainingWings,
            null,
            static w => w.Role == PartRole.VTail,
            static w => w.Kind == PartKind.VTailAngled);

        var canards = OrderPreferredParts(
            remainingWings,
            null,
            static w => w.Role == PartRole.Canard,
            static w => w.Kind == PartKind.Canard);

        string tailType;
        YamlSurface? elevatorSurface = null;
        YamlSurface? finSurface = null;
        var extraSurfaces = new List<YamlSurface>();

        if (mappedHTail is not null
            && mappedVTail is not null
            && mappedHTail.Id == mappedVTail.Id)
        {
            tailType = "v-tail";
            assignedIds.Add(mappedHTail.Id);
            elevatorSurface = ConvertSurface(mappedHTail, "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
        }
        else if (mappedHTail is not null || mappedVTail is not null)
        {
            var chosenHTail = mappedHTail ?? (hTails.Count > 0 ? hTails[0] : null);
            var chosenVTail = mappedVTail ?? (vTails.Count > 0 ? vTails[0] : null);

            if (chosenHTail is not null
                && chosenVTail is null
                && (chosenHTail.Kind == PartKind.VTailAngled || chosenHTail.Role == PartRole.VTail))
            {
                tailType = "v-tail";
                assignedIds.Add(chosenHTail.Id);
                elevatorSurface = ConvertSurface(chosenHTail, "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
            }
            else if (chosenHTail is not null
                && chosenVTail is null
                && (chosenHTail.Kind == PartKind.Canard || chosenHTail.Role == PartRole.Canard))
            {
                tailType = "canard";
                assignedIds.Add(chosenHTail.Id);
                elevatorSurface = ConvertSurface(chosenHTail, "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
            }
            else
            {
                tailType = "conventional";
                if (chosenHTail is not null)
                {
                    assignedIds.Add(chosenHTail.Id);
                    elevatorSurface = ConvertSurface(chosenHTail, "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
                }

                if (chosenVTail is not null)
                {
                    assignedIds.Add(chosenVTail.Id);
                    var isTwinSinglePart = chosenVTail.Symmetry && Math.Abs(chosenVTail.Origin.Y) > 1e-6;
                    finSurface = ConvertSurface(
                        chosenVTail,
                        "fin",
                        count: isTwinSinglePart ? 2 : 1,
                        airfoilsById,
                        plateFoilCache,
                        RegisterFoil,
                        warnings,
                        forceSymmetric: false);
                }
            }
        }
        else if (vTailsAngled.Count > 0 && hTails.Count == 0 && vTails.Count == 0)
        {
            tailType = "v-tail";
            assignedIds.Add(vTailsAngled[0].Id);
            elevatorSurface = ConvertSurface(vTailsAngled[0], "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
        }
        else if (hTails.Count > 0 || vTails.Count > 0)
        {
            tailType = "conventional";
            if (hTails.Count > 0)
            {
                assignedIds.Add(hTails[0].Id);
                elevatorSurface = ConvertSurface(hTails[0], "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
            }

            if (vTails.Count > 0)
            {
                var firstFin = vTails[0];
                assignedIds.Add(firstFin.Id);
                var isTwinSinglePart = firstFin.Symmetry && Math.Abs(firstFin.Origin.Y) > 1e-6;
                finSurface = ConvertSurface(
                    firstFin,
                    "fin",
                    count: isTwinSinglePart ? 2 : 1,
                    airfoilsById,
                    plateFoilCache,
                    RegisterFoil,
                    warnings,
                    forceSymmetric: false);
            }
        }
        else if (canards.Count > 0)
        {
            tailType = "canard";
            assignedIds.Add(canards[0].Id);
            elevatorSurface = ConvertSurface(canards[0], "elevator", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings);
        }
        else
        {
            tailType = "none";
        }

        foreach (var wing in allWings)
        {
            if (assignedIds.Contains(wing.Id))
            {
                continue;
            }

            if (wing.Kind == PartKind.VTail || wing.Role == PartRole.VerticalTail)
            {
                warnings.Add(
                    $"flow5ctl では extra_surfaces (role: other) が水平翼扱いになるため、2 枚目の独立 VTail '{wing.Name}' は垂直尾翼として向きが立ちません。双垂直尾翼は単一 VTail パーツで Symmetry=true, Origin.Y!=0 として定義してください。");
                extraSurfaces.Add(ConvertSurface(wing, "other", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings, forceSymmetric: false));
            }
            else
            {
                extraSurfaces.Add(ConvertSurface(wing, "other", count: 1, airfoilsById, plateFoilCache, RegisterFoil, warnings));
            }
        }

        // H5: wing, tail.elevator, tail.fin, extra_surfaces の全 surface 名を一括で一意化する
        var usedSurfaceNames = new HashSet<string>(StringComparer.Ordinal);
        primaryMain = EnsureUniqueSurfaceName(primaryMain, usedSurfaceNames, warnings);
        if (elevatorSurface is not null)
        {
            elevatorSurface = EnsureUniqueSurfaceName(elevatorSurface, usedSurfaceNames, warnings);
        }
        if (finSurface is not null)
        {
            finSurface = EnsureUniqueSurfaceName(finSurface, usedSurfaceNames, warnings);
        }
        for (var i = 0; i < extraSurfaces.Count; i++)
        {
            extraSurfaces[i] = EnsureUniqueSurfaceName(extraSurfaces[i], usedSurfaceNames, warnings);
        }

        foreach (var part in project.Parts)
        {
            if (part is FuselagePart fuselage)
            {
                warnings.Add(
                    $"Fuselage '{fuselage.Name}' exported as 'fuselage: {{ type: none }}' in flow5ctl design.yaml.");
            }
            else if (part is CustomPart custom)
            {
                warnings.Add(
                    $"CustomPart '{custom.Name}' is not a lifting surface and was excluded from flow5ctl design.yaml.");
            }
        }

        if (referencedFoils.Count == 0 && project.Airfoils.Count > 0)
        {
            foreach (var foil in project.Airfoils)
            {
                RegisterFoil(foil);
            }
        }

        // 翼型名もパス安全かつ重複しない一意名へ正規化し、.dat 1行目と design.yaml を一致させる
        var usedFoilNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedFileNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var airfoilEntries = new List<AirfoilEntry>(referencedFoils.Count);
        var foilNameById = new Dictionary<Guid, string>(referencedFoils.Count);

        foreach (var foil in referencedFoils)
        {
            var safeBase = XfoilExporter.SanitizeFileName(foil.Name);
            var uniqueName = safeBase;
            var suffix = 2;
            while (!usedFoilNames.Add(uniqueName))
            {
                uniqueName = $"{safeBase}_{suffix}";
                suffix++;
            }

            if (!string.Equals(uniqueName, XfoilExporter.NormalizeHeaderName(foil.Name), StringComparison.Ordinal))
            {
                warnings.Add(
                    $"Airfoil '{foil.Name}' normalized to path-safe unique name '{uniqueName}' for flow5ctl.");
            }

            var fileName = XfoilExporter.ReserveUniqueDatFileName(uniqueName, usedFileNames);
            airfoilEntries.Add(new AirfoilEntry(foil, uniqueName, fileName));
            foilNameById[foil.Id] = uniqueName;
        }

        var designName = AeroAsciiSanitizer.SanitizeIdentifier(project.Name, "Plane", out var designNameSanitized);
        if (designNameSanitized)
        {
            warnings.Add(
                $"Project name '{project.Name}' contained non-ASCII characters and was exported as '{designName}' for flow5ctl.");
        }

        var designNotes = AeroAsciiSanitizer.ContainsNonAscii(project.Notes)
            ? AeroAsciiSanitizer.SanitizeIdentifier(project.Notes, string.Empty, out _)
            : project.Notes.Trim();
        if (AeroAsciiSanitizer.ContainsNonAscii(project.Notes))
        {
            warnings.Add(
                "Project notes contained non-ASCII characters and were sanitized to ASCII for flow5ctl design.yaml.");
        }

        var sanitizedMassComponents = opts.MassComponents;
        if ((sanitizedMassComponents is null || sanitizedMassComponents.Count == 0)
            && EquivalentInertiaPointMasses.HasNonZeroDiagonalInertia(opts.InertiaKgM2))
        {
            var cog = opts.CogM ?? [0.0, 0.0, 0.0];
            var inertia = opts.InertiaKgM2!;
            var ixz = inertia.Length >= 4 ? inertia[3] : 0.0;
            var pointMasses = EquivalentInertiaPointMasses.Build(
                opts.TotalMassKg,
                cog,
                inertia[0],
                inertia[1],
                inertia[2],
                ixz);
            sanitizedMassComponents = pointMasses
                .Select(static pm => new Flow5MassComponent(pm.Tag, pm.MassKg, [pm.Xm, pm.Ym, pm.Zm]))
                .ToList();
        }
        else if (opts.MassComponents is { Count: > 0 } && opts.MassComponents.Any(static c => AeroAsciiSanitizer.ContainsNonAscii(c.Name)))
        {
            var usedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<Flow5MassComponent>(opts.MassComponents.Count);
            foreach (var comp in opts.MassComponents)
            {
                var safeTagBase = AeroAsciiSanitizer.SanitizeIdentifier(comp.Name, "Mass", out var tagSanitized);
                var safeTag = AeroAsciiSanitizer.MakeUnique(safeTagBase, usedTags);
                if (tagSanitized)
                {
                    warnings.Add(
                        $"Mass component '{comp.Name}' contained non-ASCII characters and was exported as '{safeTag}' for flow5ctl.");
                }

                list.Add(comp with { Name = safeTag });
            }

            sanitizedMassComponents = list;
        }

        IReadOnlyList<double> resolvedPolarReynolds;
        if (opts.PolarReynolds is { Count: > 0 })
        {
            resolvedPolarReynolds = opts.PolarReynolds;
            WarnDuplicateRoundedReynolds(resolvedPolarReynolds, warnings);
        }
        else
        {
            var allSurfaces = new List<YamlSurface> { primaryMain };
            if (elevatorSurface is not null) allSurfaces.Add(elevatorSurface);
            if (finSurface is not null) allSurfaces.Add(finSurface);
            allSurfaces.AddRange(extraSurfaces);
            resolvedPolarReynolds = BuildDefaultPolarReynolds(allSurfaces, opts);
        }

        var renderOpts = opts with
        {
            MassComponents = sanitizedMassComponents,
            PolarReynolds = resolvedPolarReynolds
        };

        var yaml = RenderDesignYaml(
            designName,
            designNotes,
            renderOpts,
            airfoilEntries,
            foilNameById,
            primaryMain,
            tailType,
            elevatorSurface,
            finSurface,
            extraSurfaces);

        return new BuiltDesign(yaml, airfoilEntries, warnings);
    }

    private static YamlSurface EnsureUniqueSurfaceName(
        YamlSurface surface,
        HashSet<string> usedNames,
        List<string> warnings)
    {
        if (usedNames.Add(surface.Name))
        {
            return surface;
        }

        var suffix = 2;
        var candidate = $"{surface.Name}_{suffix}";
        while (!usedNames.Add(candidate))
        {
            suffix++;
            candidate = $"{surface.Name}_{suffix}";
        }

        warnings.Add($"Renamed duplicate surface '{surface.Name}' to '{candidate}' for flow5ctl uniqueness.");
        return surface with { Name = candidate };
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

    private static YamlSurface ConvertSurface(
        WingPart wing,
        string role,
        int count,
        IReadOnlyDictionary<Guid, AirfoilData> airfoilsById,
        IDictionary<int, AirfoilData> plateFoilCache,
        Action<AirfoilData> registerFoil,
        List<string> warnings,
        bool? forceSymmetric = null,
        bool isMainWingSurface = false)
    {
        if (wing.Sections.Count == 0)
        {
            throw new InvalidOperationException($"Wing '{wing.Name}' has no sections.");
        }

        var isSymmetric = forceSymmetric ?? wing.Symmetry;
        var warnedPlatePercents = new HashSet<int>();

        AirfoilData ResolveFoil(WingSection sec)
        {
            if (sec.AirfoilId.HasValue)
            {
                if (airfoilsById.TryGetValue(sec.AirfoilId.Value, out var explicitFoil))
                {
                    registerFoil(explicitFoil);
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
                    $"Wing '{wing.Name}' section at y={sec.SpanPositionMm:F1} mm has no AirfoilId; synthesized symmetric thin airfoil '{FormatPlateFoilName(percent)}' (t/c={ratioText}) from plate thickness {wing.EffectivePlateThicknessMm:F2} mm and chord {chordMm:F1} mm for flow5ctl.");
            }

            if (!plateFoilCache.TryGetValue(percent, out var plateFoil))
            {
                plateFoil = CreateSymmetricPlateAirfoil(percent);
                plateFoilCache[percent] = plateFoil;
            }

            registerFoil(plateFoil);
            return plateFoil;
        }

        var first = wing.Sections[0];
        var rootIncidenceDeg = first.IncidenceDeg;
        var originMm = wing.Origin;
        var intermediate = new List<(double ProjSpanMm, double ChordMm, double XOffsetMm, double DihedralDeg, double TwistDeg, Guid FoilId, int Chordwise, int Spanwise)>(wing.Sections.Count + 1);

        var isMainWing = isMainWingSurface || wing.Kind == PartKind.MainWing;
        var isVertical = wing.Kind == PartKind.VTail;
        var lateralOffsetMm = isVertical ? 0.0 : Math.Abs(wing.Origin.Y);
        var rootSpanMm = lateralOffsetMm + first.SpanPositionMm;
        var spanShiftMm = 0.0;

        if (isVertical)
        {
            if (first.SpanPositionMm > 1e-9)
            {
                spanShiftMm = first.SpanPositionMm;
                originMm = originMm with { Z = originMm.Z + spanShiftMm };
            }
        }
        else if (isMainWing)
        {
            if (rootSpanMm > 1e-9)
            {
                // AerodynamicsCalculator の extendRootToCenterline と同じく、
                // 主翼は中心線 y=0 まで翼根弦を複製して延長する。
                // Origin.Y > 0 の場合も position.y = 0 とし、セクション側へオフセットを繰り込む。
                var firstFoil = ResolveFoil(first);
                var rootChordM = EnsurePositiveChordM(first.ChordMm * MmToMeter, wing.Name, first.SpanPositionMm, warnings);
                var rootTwist = (first.IncidenceDeg - rootIncidenceDeg) - first.WashoutDeg;
                intermediate.Add((
                    ProjSpanMm: 0.0,
                    ChordMm: rootChordM / MmToMeter,
                    XOffsetMm: first.XOffsetMm,
                    DihedralDeg: 0.0,
                    TwistDeg: rootTwist,
                    FoilId: firstFoil.Id,
                    Chordwise: ClampChordwise(first.ChordPanels, wing.Name, 0.0, warnings),
                    Spanwise: Math.Max(1, first.SpanPanels / 4)));
                originMm = originMm with { Y = 0.0 };
                spanShiftMm = -lateralOffsetMm;
            }
        }
        else if (isSymmetric)
        {
            // 対称な非主翼 (HTail / Canard 等) はオフセットを維持し、
            // AerodynamicsCalculator と同じ全幅 (2 * tip) と露出面積 (中心ギャップなし) を保つ。
            if (rootSpanMm > 1e-9)
            {
                warnings.Add(
                    $"Symmetric non-main wing '{wing.Name}' keeps span offset (root y={rootSpanMm:F1} mm) without auto-extending into the fuselage for flow5ctl.");
            }
        }
        else if (first.SpanPositionMm > 1e-9)
        {
            spanShiftMm = first.SpanPositionMm;
            warnings.Add(
                $"Non-main wing '{wing.Name}' starts at span={first.SpanPositionMm:F1} mm; shifted root to y=0.0 for flow5ctl.");
        }

        foreach (var sec in wing.Sections)
        {
            var foil = ResolveFoil(sec);
            var projSpanMm = sec.SpanPositionMm - spanShiftMm;
            if (intermediate.Count > 0 && projSpanMm <= intermediate[^1].ProjSpanMm + 1e-9)
            {
                projSpanMm = intermediate[^1].ProjSpanMm + DuplicateSpanStepMm;
                warnings.Add(
                    $"Wing '{wing.Name}' had duplicate/non-increasing SpanPositionMm ({sec.SpanPositionMm:F2} mm); adjusted by +{DuplicateSpanStepMm:F1} mm for flow5ctl.");
            }

            var chordM = EnsurePositiveChordM(sec.ChordMm * MmToMeter, wing.Name, sec.SpanPositionMm, warnings);
            var twistDeg = (sec.IncidenceDeg - rootIncidenceDeg) - sec.WashoutDeg;
            intermediate.Add((
                ProjSpanMm: projSpanMm,
                ChordMm: chordM / MmToMeter,
                XOffsetMm: sec.XOffsetMm,
                DihedralDeg: sec.DihedralDeg,
                TwistDeg: twistDeg,
                FoilId: foil.Id,
                Chordwise: ClampChordwise(sec.ChordPanels, wing.Name, sec.SpanPositionMm, warnings),
                Spanwise: Math.Max(1, sec.SpanPanels)));
        }

        if (intermediate.Count < 2)
        {
            throw new InvalidOperationException(
                $"Wing '{wing.Name}' must have at least 2 sections (or MainWing root span > 0 for auto root extension).");
        }

        // 翼根の XOffsetMm を Position.X へ繰り上げ、各セクションの offset を相対後退量（翼根=0）へ正規化する
        var rootXOffsetMm = intermediate[0].XOffsetMm;
        if (Math.Abs(rootXOffsetMm) > 1e-9)
        {
            originMm = originMm with { X = originMm.X + rootXOffsetMm };
        }

        // H2: VTail 以外は投影スパン増分 dSpan を dSpan / cos(dihedral) で累積変換し展開スパン y を出力
        var sections = new List<YamlSection>(intermediate.Count);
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

            sections.Add(new YamlSection(
                YM: cumulativeDevelopedMm * MmToMeter,
                ChordM: cur.ChordMm * MmToMeter,
                OffsetM: (cur.XOffsetMm - rootXOffsetMm) * MmToMeter,
                DihedralDeg: cur.DihedralDeg,
                TwistDeg: cur.TwistDeg,
                AirfoilId: cur.FoilId,
                Chordwise: cur.Chordwise,
                Spanwise: cur.Spanwise));
        }

        // Tip section spanwise panel count is 1 in flow5ctl
        sections[^1] = sections[^1] with { Spanwise = 1 };

        var chordwise = sections[0].Chordwise;
        var rawSpanwise = sections.Take(sections.Count - 1).Sum(static s => s.Spanwise);
        var totalSpanwise = Math.Clamp(rawSpanwise, 1, 120);
        if (totalSpanwise != rawSpanwise)
        {
            warnings.Add(
                $"Wing '{wing.Name}' total spanwise panels ({rawSpanwise}) clamped to {totalSpanwise} for flow5ctl [1..120].");
        }

        var rawName = string.IsNullOrWhiteSpace(wing.Name) ? role : wing.Name;
        var surfaceName = AeroAsciiSanitizer.SanitizeIdentifier(
            rawName,
            AeroAsciiSanitizer.GetPartFallbackName(wing.Kind, wing.Role),
            out var surfaceNameSanitized);
        if (surfaceNameSanitized)
        {
            warnings.Add(
                $"Wing name '{wing.Name}' contained non-ASCII characters and was exported as '{surfaceName}' for flow5ctl.");
        }

        return new YamlSurface(
            Name: surfaceName,
            Role: role,
            OriginMm: originMm,
            IncidenceDeg: rootIncidenceDeg,
            Symmetric: forceSymmetric ?? wing.Symmetry,
            Count: count,
            Chordwise: chordwise,
            Spanwise: totalSpanwise,
            Sections: sections);
    }

    private static double EnsurePositiveChordM(
        double chordM,
        string wingName,
        double spanMm,
        List<string> warnings)
    {
        if (chordM > 0.0)
        {
            return chordM;
        }

        warnings.Add(
            $"Wing '{wingName}' section at y={spanMm:F1} mm has zero chord; clamped to {MinChordM:F3} m for flow5ctl.");
        return MinChordM;
    }

    private static int ClampChordwise(int panels, string wingName, double spanMm, List<string> warnings)
    {
        var clamped = Math.Clamp(panels, 2, 40);
        if (clamped != panels)
        {
            warnings.Add(
                $"Wing '{wingName}' section at y={spanMm:F1} mm chordwise panels ({panels}) clamped to {clamped} for flow5ctl [2..40].");
        }
        return clamped;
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

    private sealed record CommittedFile(string TargetPath, string? BackupPath);

    private static void WritePendingFilesAtomically(
        string outputDirectory,
        IReadOnlyList<(string FullPath, string Content)> pendingFiles)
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

    private static string RenderDesignYaml(
        string designName,
        string designNotes,
        Flow5ExportOptions opts,
        IReadOnlyList<AirfoilEntry> airfoils,
        IReadOnlyDictionary<Guid, string> foilNameById,
        YamlSurface mainWing,
        string tailType,
        YamlSurface? elevatorSurface,
        YamlSurface? finSurface,
        IReadOnlyList<YamlSurface> extraSurfaces)
    {
        var cog = opts.CogM ?? [0.0, 0.0, 0.0];
        var sb = new StringBuilder();

        sb.Append("schema: flow5ctl/design/1\n");
        sb.Append("name: ").Append(FormatYamlScalar(designName)).Append('\n');
        sb.Append("description: ").Append(FormatYamlScalar(designNotes)).Append('\n');
        sb.Append("preset: custom\n");

        sb.Append("units:\n");
        sb.Append("  length: m\n");
        sb.Append("  mass: kg\n");
        sb.Append("  speed: m/s\n");
        sb.Append("  angle: deg\n");

        sb.Append("atmosphere:\n");
        sb.Append("  density: ").Append(FormatNumber(opts.DensityKgM3)).Append('\n');
        sb.Append("  kinematic_viscosity: ").Append(FormatNumber(opts.ViscosityM2S)).Append('\n');

        sb.Append("requirements:\n");
        sb.Append("  cruise_speed: ").Append(FormatNumber(opts.CruiseSpeedMs)).Append('\n');
        sb.Append("  total_mass: ").Append(FormatNumber(opts.TotalMassKg)).Append('\n');
        sb.Append("  objective: max_range\n");

        sb.Append("mass:\n");
        if (opts.MassComponents is { Count: > 0 })
        {
            sb.Append("  components:\n");
            foreach (var comp in opts.MassComponents)
            {
                sb.Append("    - tag: ").Append(FormatYamlScalar(comp.Name.Trim())).Append('\n');
                sb.Append("      mass: ").Append(FormatNumber(comp.MassKg)).Append('\n');
                sb.Append("      at: [")
                  .Append(FormatNumber(comp.PositionM[0])).Append(", ")
                  .Append(FormatNumber(comp.PositionM[1])).Append(", ")
                  .Append(FormatNumber(comp.PositionM[2])).Append("]\n");
            }
        }
        else
        {
            sb.Append("  total: ").Append(FormatNumber(opts.TotalMassKg)).Append('\n');
            sb.Append("  cg: [")
              .Append(FormatNumber(cog[0])).Append(", ")
              .Append(FormatNumber(cog[1])).Append(", ")
              .Append(FormatNumber(cog[2])).Append("]\n");
        }

        sb.Append("airfoils:\n");
        if (airfoils.Count == 0)
        {
            sb.Append("  []\n");
        }
        else
        {
            foreach (var entry in airfoils)
            {
                sb.Append("  - name: ").Append(FormatYamlScalar(entry.NormalizedName)).Append('\n');
                sb.Append("    source: ").Append(FormatYamlScalar($"file:airfoils/{entry.FileName}")).Append('\n');
                sb.Append("    polars:\n");
                sb.Append("      ncrit: ").Append(FormatNumber(opts.NCrit)).Append('\n');
                if (opts.PolarReynolds is { Count: > 0 })
                {
                    var reItems = string.Join(", ", opts.PolarReynolds.Select(FormatNumber));
                    sb.Append("      reynolds: [").Append(reItems).Append("]\n");
                }
            }
        }

        sb.Append("wing:\n");
        AppendYamlSurface(sb, mainWing, foilNameById, indent: 2, includeName: true, includeRole: false, includeCount: false);

        sb.Append("tail:\n");
        sb.Append("  type: ").Append(tailType).Append('\n');
        if (elevatorSurface is not null)
        {
            sb.Append("  elevator:\n");
            AppendYamlSurface(sb, elevatorSurface, foilNameById, indent: 4, includeName: true, includeRole: false, includeCount: false);
        }
        if (finSurface is not null)
        {
            sb.Append("  fin:\n");
            AppendYamlSurface(sb, finSurface, foilNameById, indent: 4, includeName: true, includeRole: false, includeCount: finSurface.Count > 1);
        }

        if (extraSurfaces.Count == 0)
        {
            sb.Append("extra_surfaces: []\n");
        }
        else
        {
            sb.Append("extra_surfaces:\n");
            foreach (var extra in extraSurfaces)
            {
                sb.Append("  - name: ").Append(FormatYamlScalar(extra.Name)).Append('\n');
                AppendYamlSurface(sb, extra, foilNameById, indent: 4, includeName: false, includeRole: true, includeCount: extra.Count > 1);
            }
        }

        sb.Append("fuselage:\n");
        sb.Append("  type: none\n");

        return sb.ToString();
    }

    private static void AppendYamlSurface(
        StringBuilder sb,
        YamlSurface surface,
        IReadOnlyDictionary<Guid, string> foilNameById,
        int indent,
        bool includeName,
        bool includeRole,
        bool includeCount)
    {
        var pad = new string(' ', indent);
        if (includeName)
        {
            sb.Append(pad).Append("name: ").Append(FormatYamlScalar(surface.Name)).Append('\n');
        }
        if (includeRole)
        {
            sb.Append(pad).Append("role: ").Append(surface.Role).Append('\n');
        }

        sb.Append(pad).Append("position: [")
          .Append(FormatNumber(surface.OriginMm.X * MmToMeter)).Append(", ")
          .Append(FormatNumber(surface.OriginMm.Y * MmToMeter)).Append(", ")
          .Append(FormatNumber(surface.OriginMm.Z * MmToMeter)).Append("]\n");
        sb.Append(pad).Append("incidence: ").Append(FormatNumber(surface.IncidenceDeg)).Append('\n');
        sb.Append(pad).Append("symmetric: ").Append(surface.Symmetric ? "true" : "false").Append('\n');
        if (includeCount)
        {
            sb.Append(pad).Append("count: ").Append(surface.Count.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }

        sb.Append(pad).Append("panels:\n");
        sb.Append(pad).Append("  chordwise: ").Append(surface.Chordwise.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append(pad).Append("  spanwise: ").Append(surface.Spanwise.ToString(CultureInfo.InvariantCulture)).Append('\n');
        sb.Append(pad).Append("  chord_distribution: COSINE\n");
        sb.Append(pad).Append("  span_distribution: COSINE\n");

        sb.Append(pad).Append("sections:\n");
        foreach (var sec in surface.Sections)
        {
            var foilName = foilNameById[sec.AirfoilId];
            sb.Append(pad).Append("  - y: ").Append(FormatNumber(sec.YM)).Append('\n');
            sb.Append(pad).Append("    chord: ").Append(FormatNumber(sec.ChordM)).Append('\n');
            sb.Append(pad).Append("    offset: ").Append(FormatNumber(sec.OffsetM)).Append('\n');
            sb.Append(pad).Append("    dihedral: ").Append(FormatNumber(sec.DihedralDeg)).Append('\n');
            sb.Append(pad).Append("    twist: ").Append(FormatNumber(sec.TwistDeg)).Append('\n');
            sb.Append(pad).Append("    airfoil: ").Append(FormatYamlScalar(foilName)).Append('\n');
            sb.Append(pad).Append("    chordwise: ").Append(sec.Chordwise.ToString(CultureInfo.InvariantCulture)).Append('\n');
            sb.Append(pad).Append("    spanwise: ").Append(sec.Spanwise.ToString(CultureInfo.InvariantCulture)).Append('\n');
        }
    }

    private static void ValidateOptions(Flow5ExportOptions opts)
    {
        NumericGuards.EnsurePositive(opts.DensityKgM3, nameof(opts.DensityKgM3));
        NumericGuards.EnsurePositive(opts.ViscosityM2S, nameof(opts.ViscosityM2S));
        NumericGuards.EnsurePositive(opts.CruiseSpeedMs, nameof(opts.CruiseSpeedMs));
        NumericGuards.EnsurePositive(opts.TotalMassKg, nameof(opts.TotalMassKg));
        NumericGuards.EnsurePositive(opts.NCrit, nameof(opts.NCrit));

        if (opts.CogM is not null)
        {
            if (opts.CogM.Length != 3)
            {
                throw new ArgumentException("CogM must have exactly 3 elements [x, y, z].", nameof(opts.CogM));
            }
            for (var i = 0; i < 3; i++)
            {
                NumericGuards.EnsureFinite(opts.CogM[i], nameof(opts.CogM));
            }
        }

        if (opts.PolarReynolds is not null)
        {
            foreach (var re in opts.PolarReynolds)
            {
                NumericGuards.EnsurePositive(re, nameof(opts.PolarReynolds));
            }
        }

        if (opts.InertiaKgM2 is not null)
        {
            if (opts.InertiaKgM2.Length is not (3 or 4))
            {
                throw new ArgumentException(
                    "InertiaKgM2 must have 3 [Ixx, Iyy, Izz] or 4 [Ixx, Iyy, Izz, Ixz] elements.",
                    nameof(opts.InertiaKgM2));
            }
            for (var i = 0; i < opts.InertiaKgM2.Length; i++)
            {
                NumericGuards.EnsureFinite(opts.InertiaKgM2[i], nameof(opts.InertiaKgM2));
                if (i < 3)
                {
                    NumericGuards.EnsureNonNegative(opts.InertiaKgM2[i], nameof(opts.InertiaKgM2));
                }
            }
        }

        if (opts.MassComponents is not null)
        {
            foreach (var comp in opts.MassComponents)
            {
                ArgumentNullException.ThrowIfNull(comp, nameof(opts.MassComponents));
                ArgumentException.ThrowIfNullOrWhiteSpace(comp.Name, nameof(opts.MassComponents));
                NumericGuards.EnsurePositive(comp.MassKg, nameof(opts.MassComponents));
                if (comp.PositionM is null || comp.PositionM.Length != 3)
                {
                    throw new ArgumentException(
                        $"MassComponent '{comp.Name}' PositionM must have exactly 3 elements [x, y, z].",
                        nameof(opts.MassComponents));
                }

                for (var i = 0; i < 3; i++)
                {
                    NumericGuards.EnsureFinite(comp.PositionM[i], nameof(opts.MassComponents));
                }
            }
        }
    }

    private static IReadOnlyList<double> BuildDefaultPolarReynolds(
        IReadOnlyList<YamlSurface> surfaces,
        Flow5ExportOptions opts)
    {
        var chords = surfaces
            .SelectMany(static s => s.Sections)
            .Select(static sec => sec.ChordM)
            .Where(static c => c > 0.0 && double.IsFinite(c))
            .ToArray();

        var minChord = chords.Length > 0 ? chords.Min() : 0.08;
        var maxChord = chords.Length > 0 ? chords.Max() : 0.25;
        var minReRaw = opts.CruiseSpeedMs * minChord / opts.ViscosityM2S;
        var maxReRaw = opts.CruiseSpeedMs * maxChord / opts.ViscosityM2S;

        var start = minReRaw >= 20_000.0 ? 20_000.0 : 10_000.0;
        var end = Math.Max(100_000.0, Math.Ceiling((maxReRaw * 2.0) / 10_000.0) * 10_000.0);

        var list = new List<double>();
        var current = start;
        while (current <= end + 1e-6)
        {
            list.Add(current);
            var step = current < 100_000.0 ? 10_000.0 : (current < 200_000.0 ? 20_000.0 : 50_000.0);
            current += step;
            if (list.Count >= 16)
            {
                break;
            }
        }

        return list;
    }

    private static void WarnDuplicateRoundedReynolds(IReadOnlyList<double> reList, List<string> warnings)
    {
        var groups = new Dictionary<string, List<double>>(StringComparer.Ordinal);
        foreach (var re in reList)
        {
            var label = string.Create(CultureInfo.InvariantCulture, $"T1_Re{re / 1_000_000.0:F2}");
            if (!groups.TryGetValue(label, out var bucket))
            {
                bucket = [];
                groups[label] = bucket;
            }

            if (!bucket.Any(existing => Math.Abs(existing - re) <= 1e-6))
            {
                bucket.Add(re);
            }
        }

        foreach (var (label, values) in groups)
        {
            if (values.Count > 1)
            {
                var formatted = string.Join(", ", values.Select(static v => v.ToString("0.##", CultureInfo.InvariantCulture)));
                warnings.Add(
                    $"Distinct PolarReynolds ({formatted}) round to the same flow5 polar name '{label}', which can cause viscous interpolation collisions.");
            }
        }
    }

    private static string FormatNumber(double value)
    {
        var clean = value == 0.0 ? 0.0 : value;
        if (clean == 0.0)
        {
            return "0.0";
        }

        var abs = Math.Abs(clean);
        if (abs >= 1e-4 && abs < 1e7)
        {
            return Math.Round(clean, 6).ToString("0.0#####", CultureInfo.InvariantCulture);
        }

        return clean.ToString("0.######e+0", CultureInfo.InvariantCulture);
    }

    private static string FormatYamlScalar(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return "\"\"";
        }

        var needsQuotes =
            char.IsWhiteSpace(value[0])
            || char.IsWhiteSpace(value[^1])
            || value.Contains('\n')
            || value.Contains('\r')
            || value.Contains('\t')
            || value.Contains(": ")
            || value.Contains('#')
            || value.Contains('"')
            || value.Contains('\'')
            || value[0] is '-' or '?' or '[' or ']' or '{' or '}' or '*' or '&' or '!' or '|' or '>' or '%' or '@' or '`'
            || YamlBoolAndNullLiterals.Contains(value)
            || double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        if (!needsQuotes)
        {
            return value;
        }

        var escaped = value
            .Replace("\\", "\\\\")
            .Replace("\"", "\\\"")
            .Replace("\r", "\\r")
            .Replace("\n", "\\n")
            .Replace("\t", "\\t");
        return $"\"{escaped}\"";
    }
}
