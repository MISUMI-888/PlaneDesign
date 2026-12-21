using System.Globalization;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Storage;

namespace PlaneDesign.Core.Pdf;

/// <summary>
/// 翼型マスター (型紙) 1 件分の出力仕様。
/// </summary>
public sealed record AirfoilMasterSpec(
    AirfoilData Airfoil,
    double ChordMm,
    double EffectiveAngleDeg = 0.0,
    int Copies = 1,
    string? CustomLabel = null,
    double LabelOffsetXMm = 0.0,
    double LabelOffsetYMm = 0.0,
    string? ProjectName = null,
    string? SectionRoleLabel = null);

/// <summary>
/// 翼型マスター PDF 出力オプション（翼型マスター作成.html / Kawasaki Master レイアウト準拠）。
/// 規定は A3 横 (420 x 297 mm)、尺度 1:1、前後余白 20 mm、外枠高さ 50 mm + 上端帯 1 mm、縦 12 mm 間隔中央揃え。
/// </summary>
public sealed record AirfoilMasterPdfOptions(
    double FrameHeightMm = 50.0,
    double TopBandHeightMm = 1.0,
    double MarginForeAftMm = 20.0,
    double PrintableMarginMm = 5.0,
    double ItemGapMm = 12.0,
    bool PackMultipleOnPage = true,
    double StrokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm,
    bool ConfirmHeightOverride = false,
    PageSizeMm? PageSize = null,
    bool AllowMarginOverride = false,
    bool IncludeLabels = true,
    bool IncludeScaleBar = false);

/// <summary>
/// PDF ページ上に配置された個々の翼型マスター外枠の座標情報 (単位: mm)。
/// </summary>
public sealed record PlacedAirfoilFrame(
    string Label,
    int PageIndex,
    double FrameLeftMm,
    double FrameBottomMm,
    double FrameWidthMm,
    double TotalHeightMm,
    double LeXMm,
    double TeXMm);

/// <summary>
/// 翼型マスター PDF 出力結果。確認停止時は OutputStoppedForConfirmation = true となり PdfBytes は null になる。
/// </summary>
public sealed record AirfoilMasterPdfResult(
    byte[]? PdfBytes,
    bool OutputStoppedForConfirmation,
    string? ConfirmationMessage,
    PageSizeMm PageSizeUsed,
    int PageCount,
    IReadOnlyList<PlacedAirfoilFrame> Placements,
    IReadOnlyList<string> Warnings,
    double? RecommendedFrameHeightMm = null);

/// <summary>
/// 翼型マスター作成.html / Kawasaki Master 互換のレイアウトで
/// 尺度 1:1 の翼型マスター PDF を生成するエクスポーター。
/// </summary>
public static class AirfoilMasterPdfExporter
{
    public const double StandardMainFrameHeightMm = 50.0;
    public const double StandardTopBandHeightMm = 1.0;
    public const double FixedForeAftMarginMm = 20.0;
    public const double DefaultBlockGapMm = 12.0;

    private const double MinEffectiveAngleDeg = -80.0;
    private const double MaxEffectiveAngleDeg = 80.0;
    private const double AngleZeroEpsilon = 1e-6;
    private const double DuplicatePointEpsilon = 1e-9;
    private const double DimensionComparisonEpsilon = 1e-6;
    private const double MinSideWarningMm = 3.0;
    private const double DefaultLabelFontSizePt = 7.5;
    private const double LabelOffsetBelowFrameMm = 4.2;
    private const double ScaleBarReservedHeightMm = 18.0;

    private sealed record PreparedMasterItem(
        AirfoilMasterSpec Spec,
        string Label,
        IReadOnlyList<Point2D> RotatedPoints,
        double TeOffsetXMm,
        double FrameWidthMm,
        double FrameHeightMm,
        double TopBandHeightMm,
        double TotalHeightMm,
        double VerticalAlignmentMidY,
        double? RequiredFrameHeightMm);

    /// <summary>
    /// 翼パーツの全セクションから翼型マスター仕様リストを自動構築する。
    /// 翼型が割り当てられているセクションのみ対象とする。
    /// </summary>
    public static IReadOnlyList<AirfoilMasterSpec> BuildSpecsFromWing(
        PlaneProject project,
        WingPart wing,
        int copiesPerSection = 1)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(wing);
        if (copiesPerSection < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(copiesPerSection), copiesPerSection, "Copies must be >= 1.");
        }

        var airfoilsById = project.Airfoils.ToDictionary(static a => a.Id);
        var specs = new List<AirfoilMasterSpec>();
        var total = wing.Sections.Count;
        var projectLabel = string.IsNullOrWhiteSpace(project.Name) ? "PlaneDesign" : project.Name.Trim();

        for (var i = 0; i < total; i++)
        {
            var sec = wing.Sections[i];
            if (!sec.AirfoilId.HasValue || !airfoilsById.TryGetValue(sec.AirfoilId.Value, out var foil))
            {
                continue;
            }

            var role = i == 0
                ? "Root"
                : i == total - 1
                    ? "Tip"
                    : $"Sec{i + 1}";

            specs.Add(new AirfoilMasterSpec(
                Airfoil: foil,
                ChordMm: sec.ChordMm,
                EffectiveAngleDeg: sec.EffectiveAngleDeg,
                Copies: copiesPerSection,
                ProjectName: projectLabel,
                SectionRoleLabel: role));
        }

        return specs;
    }

    /// <summary>
    /// 指定された断面一覧が外枠内に収まる推奨外枠高さ (mm) を算出する（全断面が規定 50 mm に収まる場合も必要高さを返す）。
    /// </summary>
    public static double ComputeRecommendedFrameHeightMm(
        IReadOnlyList<AirfoilMasterSpec> specs,
        double strokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm)
    {
        ArgumentNullException.ThrowIfNull(specs);
        NumericGuards.EnsurePositive(strokeWidthMm, nameof(strokeWidthMm));

        var maxSpanY = 0.0;
        foreach (var spec in specs)
        {
            ValidateSpec(spec);
            var angleRad = spec.EffectiveAngleDeg * Math.PI / 180.0;
            var cos = Math.Cos(angleRad);
            var sin = Math.Sin(angleRad);
            var minY = double.PositiveInfinity;
            var maxY = double.NegativeInfinity;

            foreach (var p in spec.Airfoil.Points)
            {
                var sx = p.X * spec.ChordMm;
                var sy = p.Y * spec.ChordMm;
                var ry = -sx * sin + sy * cos;
                if (ry < minY) minY = ry;
                if (ry > maxY) maxY = ry;
            }

            var span = maxY - minY;
            if (span > maxSpanY)
            {
                maxSpanY = span;
            }
        }

        var clearance = Math.Max(1.0, strokeWidthMm * 2.0 + 0.5);
        return Math.Max(StandardMainFrameHeightMm, Math.Ceiling((maxSpanY + clearance) * 10.0) / 10.0);
    }

    public static AirfoilMasterPdfResult Build(
        IReadOnlyList<AirfoilMasterSpec> specs,
        AirfoilMasterPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(specs);
        if (specs.Count == 0)
        {
            throw new ArgumentException("At least one airfoil master spec is required.", nameof(specs));
        }

        options ??= new AirfoilMasterPdfOptions();
        ValidateOptions(options);

        foreach (var spec in specs)
        {
            ValidateSpec(spec);
        }

        var pageSize = options.PageSize ?? VectorPdfWriter.A3Landscape;
        var warnings = new List<string>();

        if (Math.Abs(pageSize.WidthMm - VectorPdfWriter.A3Landscape.WidthMm) > DimensionComparisonEpsilon ||
            Math.Abs(pageSize.HeightMm - VectorPdfWriter.A3Landscape.HeightMm) > DimensionComparisonEpsilon)
        {
            warnings.Add(
                $"用紙サイズが規定の A3 横 (420×297 mm) ではなく {pageSize.WidthMm:0.#}×{pageSize.HeightMm:0.#} mm に変更されています。");
        }

        if (Math.Abs(options.MarginForeAftMm - FixedForeAftMarginMm) > DimensionComparisonEpsilon)
        {
            warnings.Add(
                $"前後余白が規定の {FixedForeAftMarginMm:0.#} mm ではなく {options.MarginForeAftMm:0.#} mm に変更されています。");
        }

        if (Math.Abs(options.TopBandHeightMm - StandardTopBandHeightMm) > DimensionComparisonEpsilon)
        {
            warnings.Add(
                $"上端帯の高さ TopBandHeightMm ({options.TopBandHeightMm:F2}mm) が規定値 {StandardTopBandHeightMm:F1}mm と異なります。");
        }

        if (Math.Abs(options.FrameHeightMm - StandardMainFrameHeightMm) > DimensionComparisonEpsilon)
        {
            if (!options.ConfirmHeightOverride)
            {
                return CreateStoppedResult(
                    pageSize,
                    $"主外枠高さ FrameHeightMm ({options.FrameHeightMm:F1}mm) が規定値 {StandardMainFrameHeightMm:F1}mm と異なります。" +
                    "外枠高さの変更を確定する場合は ConfirmHeightOverride を有効にしてください。",
                    warnings,
                    recommendedFrameHeightMm: null);
            }

            warnings.Add(
                $"主外枠高さ FrameHeightMm ({options.FrameHeightMm:F1}mm) を規定値 {StandardMainFrameHeightMm:F1}mm から変更して出力します。");
        }

        var preparedSpecs = new List<PreparedMasterItem>(specs.Count);
        double? maxRecommendedHeight = null;

        foreach (var spec in specs)
        {
            var prepared = PrepareSpec(spec, options, pageSize, warnings, out var stopMessage, out var reqHeight);
            if (reqHeight.HasValue && (!maxRecommendedHeight.HasValue || reqHeight.Value > maxRecommendedHeight.Value))
            {
                maxRecommendedHeight = reqHeight.Value;
            }

            if (stopMessage is not null)
            {
                return CreateStoppedResult(pageSize, stopMessage, warnings, maxRecommendedHeight);
            }

            preparedSpecs.Add(prepared!);
        }

        var expandedItems = ExpandCopies(preparedSpecs);
        var pages = options.PackMultipleOnPage
            ? PaginateVerticalStack(expandedItems, options, pageSize)
            : expandedItems.Select(static item => (IReadOnlyList<PreparedMasterItem>)[item]).ToList();

        var document = new VectorPdfDocument();
        var placements = new List<PlacedAirfoilFrame>(expandedItems.Count);
        var bottomReserved = options.IncludeScaleBar ? options.PrintableMarginMm + ScaleBarReservedHeightMm : options.PrintableMarginMm;
        var verticalCenterY = options.IncludeScaleBar
            ? (pageSize.HeightMm - options.PrintableMarginMm + bottomReserved) * 0.5
            : pageSize.HeightMm * 0.5;

        for (var pageIndex = 0; pageIndex < pages.Count; pageIndex++)
        {
            var page = document.AddPage(pageSize);
            page.SetRoundLineCapAndJoin();
            var pageItems = pages[pageIndex];

            var sumOuter = 0.0;
            for (var i = 0; i < pageItems.Count; i++)
            {
                sumOuter += pageItems[i].TotalHeightMm;
            }

            var totalSpan = sumOuter + options.ItemGapMm * Math.Max(0, pageItems.Count - 1);
            var cursorTopY = verticalCenterY + totalSpan * 0.5;

            for (var i = 0; i < pageItems.Count; i++)
            {
                var item = pageItems[i];
                var frameLeft = (pageSize.WidthMm - item.FrameWidthMm) * 0.5;
                var frameBottom = cursorTopY - item.TotalHeightMm;

                var placement = DrawMasterItem(page, pageIndex, frameLeft, frameBottom, item, options);
                placements.Add(placement);

                cursorTopY = frameBottom - options.ItemGapMm;
            }

            if (options.IncludeScaleBar)
            {
                DrawPageScaleBar(page, options);
            }
        }

        var pdfBytes = document.BuildBytes();

        if (document.HasNonAsciiSubstitutions)
        {
            warnings.Add("標準フォント非対応文字（非ASCII等）が '?' に置換されました。");
        }

        return new AirfoilMasterPdfResult(
            PdfBytes: pdfBytes,
            OutputStoppedForConfirmation: false,
            ConfirmationMessage: null,
            PageSizeUsed: pageSize,
            PageCount: document.PageCount,
            Placements: placements,
            Warnings: warnings,
            RecommendedFrameHeightMm: maxRecommendedHeight);
    }

    public static AirfoilMasterPdfResult ExportToFile(
        string outputPath,
        IReadOnlyList<AirfoilMasterSpec> specs,
        AirfoilMasterPdfOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        var result = Build(specs, options);
        if (result.OutputStoppedForConfirmation || result.PdfBytes is null)
        {
            return result;
        }

        AtomicFileWriter.WriteBytesAtomically(outputPath, result.PdfBytes);
        return result;
    }

    private static AirfoilMasterPdfResult CreateStoppedResult(
        PageSizeMm pageSize,
        string confirmationMessage,
        IReadOnlyList<string> warnings,
        double? recommendedFrameHeightMm) =>
        new(
            PdfBytes: null,
            OutputStoppedForConfirmation: true,
            ConfirmationMessage: confirmationMessage,
            PageSizeUsed: pageSize,
            PageCount: 0,
            Placements: [],
            Warnings: warnings,
            RecommendedFrameHeightMm: recommendedFrameHeightMm);

    private static void ValidateOptions(AirfoilMasterPdfOptions options)
    {
        NumericGuards.EnsurePositive(options.FrameHeightMm, nameof(options.FrameHeightMm));
        NumericGuards.EnsureNonNegative(options.TopBandHeightMm, nameof(options.TopBandHeightMm));
        NumericGuards.EnsureNonNegative(options.MarginForeAftMm, nameof(options.MarginForeAftMm));
        NumericGuards.EnsureNonNegative(options.PrintableMarginMm, nameof(options.PrintableMarginMm));
        NumericGuards.EnsureNonNegative(options.ItemGapMm, nameof(options.ItemGapMm));
        NumericGuards.EnsurePositive(options.StrokeWidthMm, nameof(options.StrokeWidthMm));

        if (!options.AllowMarginOverride &&
            Math.Abs(options.MarginForeAftMm - FixedForeAftMarginMm) > DimensionComparisonEpsilon)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MarginForeAftMm,
                $"MarginForeAftMm は規定値 {FixedForeAftMarginMm:F1} mm です。変更する場合は AllowMarginOverride を有効にしてください。");
        }
    }

    private static void ValidateSpec(AirfoilMasterSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Airfoil);
        spec.Airfoil.Validate();

        NumericGuards.EnsurePositive(spec.ChordMm, nameof(spec.ChordMm));
        NumericGuards.EnsureFinite(spec.EffectiveAngleDeg, nameof(spec.EffectiveAngleDeg));

        if (spec.EffectiveAngleDeg < MinEffectiveAngleDeg || spec.EffectiveAngleDeg > MaxEffectiveAngleDeg)
        {
            throw new ArgumentOutOfRangeException(
                nameof(spec.EffectiveAngleDeg),
                spec.EffectiveAngleDeg,
                $"EffectiveAngleDeg must be within [{MinEffectiveAngleDeg:F1}, {MaxEffectiveAngleDeg:F1}] degrees.");
        }

        if (spec.Copies < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(spec.Copies), spec.Copies, "Copies must be >= 1.");
        }

        NumericGuards.EnsureFinite(spec.LabelOffsetXMm, nameof(spec.LabelOffsetXMm));
        NumericGuards.EnsureFinite(spec.LabelOffsetYMm, nameof(spec.LabelOffsetYMm));
    }

    private static PreparedMasterItem? PrepareSpec(
        AirfoilMasterSpec spec,
        AirfoilMasterPdfOptions options,
        PageSizeMm pageSize,
        List<string> warnings,
        out string? stopMessage,
        out double? requiredFrameHeightMm)
    {
        requiredFrameHeightMm = null;
        var angleRad = spec.EffectiveAngleDeg * Math.PI / 180.0;
        var cos = Math.Cos(angleRad);
        var sin = Math.Sin(angleRad);

        var teOffsetX = spec.ChordMm * cos;
        var frameWidth = teOffsetX + 2.0 * options.MarginForeAftMm;
        var totalHeight = options.FrameHeightMm + options.TopBandHeightMm;

        if (frameWidth > pageSize.WidthMm)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の外枠幅 {frameWidth:F1}mm " +
                $"(回転後弦長 {teOffsetX:F1}mm + 前後余白 {2.0 * options.MarginForeAftMm:F1}mm) が用紙横幅 {pageSize.WidthMm:F1}mm を超えているため出力を停止しました。";
            return null;
        }

        var sourcePoints = TrimDuplicateClosingPoint(spec.Airfoil.Points);
        var rotatedPoints = new Point2D[sourcePoints.Count];
        var minX = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var minY = double.PositiveInfinity;
        var maxY = double.NegativeInfinity;

        for (var i = 0; i < sourcePoints.Count; i++)
        {
            var sx = sourcePoints[i].X * spec.ChordMm;
            var sy = sourcePoints[i].Y * spec.ChordMm;
            var rx = sx * cos + sy * sin;
            var ry = -sx * sin + sy * cos;

            rotatedPoints[i] = new Point2D(rx, ry);
            if (rx < minX) minX = rx;
            if (rx > maxX) maxX = rx;
            if (ry < minY) minY = ry;
            if (ry > maxY) maxY = ry;
        }

        if (minX < -options.MarginForeAftMm || maxX > teOffsetX + options.MarginForeAftMm)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の回転後 X 範囲 " +
                $"[{minX:F1}, {maxX:F1}]mm が外枠範囲 [{-options.MarginForeAftMm:F1}, {teOffsetX + options.MarginForeAftMm:F1}]mm を超えているため出力を停止しました。";
            return null;
        }

        var verticalSpan = maxY - minY;
        if (verticalSpan > options.FrameHeightMm)
        {
            var clearance = Math.Max(1.0, options.StrokeWidthMm * 2.0 + 0.5);
            requiredFrameHeightMm = Math.Ceiling((verticalSpan + clearance) * 10.0) / 10.0;

            if (!options.ConfirmHeightOverride)
            {
                stopMessage =
                    $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の上下幅 " +
                    $"{verticalSpan:F1}mm が外枠高さ {options.FrameHeightMm:F1}mm を超えているため出力を停止しました " +
                    $"（推奨外枠高さ {requiredFrameHeightMm.Value:F1}mm 以上）。";
                return null;
            }

            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' の上下幅 {verticalSpan:F1}mm が外枠高さ {options.FrameHeightMm:F1}mm を超えています（推奨 {requiredFrameHeightMm.Value:F1}mm 以上）。");
        }

        double verticalAlignmentMidY;
        if (Math.Abs(spec.EffectiveAngleDeg) < AngleZeroEpsilon)
        {
            var halfFrameHeight = options.FrameHeightMm * 0.5;
            var chordLineFits = maxY <= halfFrameHeight && minY >= -halfFrameHeight;
            if (chordLineFits)
            {
                verticalAlignmentMidY = 0.0;
            }
            else
            {
                verticalAlignmentMidY = (minY + maxY) * 0.5;
                warnings.Add(
                    $"翼型 '{spec.Airfoil.Name}' は実効角 0deg で翼弦線基準のままでは上下枠 (±{halfFrameHeight:F1}mm) を超えるため、中央へ自動調整しました。");
            }
        }
        else
        {
            verticalAlignmentMidY = (minY + maxY) * 0.5;
        }

        var label = FormatLabel(spec);
        if (options.IncludeLabels && ContainsPdfReplacedCharacters(label))
        {
            warnings.Add(
                $"ラベル \"{label}\" に非 ASCII 文字が含まれているため、PDF 上では '?' に置換して描画されます。");
        }

        var maxStackH = pageSize.HeightMm - 2.0 * options.PrintableMarginMm - (options.IncludeScaleBar ? ScaleBarReservedHeightMm : 0.0);
        if (totalHeight > maxStackH)
        {
            stopMessage =
                $"外枠高さ {totalHeight:F1}mm が用紙の有効高さ {Math.Max(0.0, maxStackH):F1}mm を超えているため出力を停止しました。";
            return null;
        }

        var sideRemaining = (pageSize.WidthMm - frameWidth) * 0.5;
        if (sideRemaining < MinSideWarningMm)
        {
            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' (翼弦 {spec.ChordMm:F1}mm): 用紙左右の余白が {sideRemaining:F1}mm（最小目安 {MinSideWarningMm:0.#}mm 未満）です。");
        }
        else if (sideRemaining < options.PrintableMarginMm)
        {
            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' (翼弦 {spec.ChordMm:F1}mm): 用紙左右の余白が {sideRemaining:F1}mm で {options.PrintableMarginMm:0.#}mm 未満のため、端が欠けるおそれがあります。");
        }

        stopMessage = null;
        return new PreparedMasterItem(
            Spec: spec,
            Label: label,
            RotatedPoints: rotatedPoints,
            TeOffsetXMm: teOffsetX,
            FrameWidthMm: frameWidth,
            FrameHeightMm: options.FrameHeightMm,
            TopBandHeightMm: options.TopBandHeightMm,
            TotalHeightMm: totalHeight,
            VerticalAlignmentMidY: verticalAlignmentMidY,
            RequiredFrameHeightMm: requiredFrameHeightMm);
    }

    private static IReadOnlyList<Point2D> TrimDuplicateClosingPoint(IReadOnlyList<Point2D> points)
    {
        if (points.Count > 2 && points[0].DistanceTo(points[^1]) <= DuplicatePointEpsilon)
        {
            var trimmed = new Point2D[points.Count - 1];
            for (var i = 0; i < trimmed.Length; i++)
            {
                trimmed[i] = points[i];
            }
            return trimmed;
        }

        return points;
    }

    private static string FormatLabel(AirfoilMasterSpec spec)
    {
        if (!string.IsNullOrWhiteSpace(spec.CustomLabel))
        {
            return spec.CustomLabel.Trim();
        }

        var prefix = !string.IsNullOrWhiteSpace(spec.ProjectName)
            ? spec.ProjectName.Trim()
            : spec.Airfoil.Name;
        var rolePart = !string.IsNullOrWhiteSpace(spec.SectionRoleLabel)
            ? $" [{spec.SectionRoleLabel.Trim()}]"
            : string.Empty;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{prefix}{rolePart} C={spec.ChordMm:0.#}mm a={spec.EffectiveAngleDeg:0.#}deg");
    }

    private static bool ContainsPdfReplacedCharacters(string text)
    {
        foreach (var ch in text)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t')
            {
                continue;
            }

            if (ch < 0x20 || ch > 0x7E)
            {
                return true;
            }
        }

        return false;
    }

    private static List<PreparedMasterItem> ExpandCopies(IReadOnlyList<PreparedMasterItem> preparedSpecs)
    {
        var expanded = new List<PreparedMasterItem>();
        foreach (var item in preparedSpecs)
        {
            for (var c = 0; c < item.Spec.Copies; c++)
            {
                expanded.Add(item);
            }
        }
        return expanded;
    }

    private static List<IReadOnlyList<PreparedMasterItem>> PaginateVerticalStack(
        IReadOnlyList<PreparedMasterItem> expandedItems,
        AirfoilMasterPdfOptions options,
        PageSizeMm pageSize)
    {
        var maxStackH = pageSize.HeightMm - 2.0 * options.PrintableMarginMm - (options.IncludeScaleBar ? ScaleBarReservedHeightMm : 0.0);
        var pages = new List<List<PreparedMasterItem>>();

        foreach (var item in expandedItems)
        {
            if (pages.Count > 0)
            {
                var current = pages[^1];
                var candidateHeight = current.Sum(static x => x.TotalHeightMm)
                    + item.TotalHeightMm
                    + options.ItemGapMm * current.Count;
                if (candidateHeight <= maxStackH + DimensionComparisonEpsilon)
                {
                    current.Add(item);
                    continue;
                }
            }

            pages.Add([item]);
        }

        return pages.Cast<IReadOnlyList<PreparedMasterItem>>().ToList();
    }

    private static PlacedAirfoilFrame DrawMasterItem(
        PdfPageBuilder page,
        int pageIndex,
        double frameLeft,
        double frameBottom,
        PreparedMasterItem item,
        AirfoilMasterPdfOptions options)
    {
        var strokeWidth = options.StrokeWidthMm;
        var frameRight = frameLeft + item.FrameWidthMm;
        var frameTop = frameBottom + item.FrameHeightMm;

        // 1. 総高 (FrameHeightMm + TopBandHeightMm = 51mm) の連続閉外枠
        page.DrawRect(frameLeft, frameBottom, item.FrameWidthMm, item.TotalHeightMm, strokeWidth);

        // 2. 上端 1mm 帯の下線 (主枠 50mm 上辺)
        if (item.TopBandHeightMm > 0.0)
        {
            page.DrawLine(new Point2D(frameLeft, frameTop), new Point2D(frameRight, frameTop), strokeWidth);
        }

        // 3. 前縁・後縁の縦線 (50mm 主枠のみ、上端 1mm 帯の中には引かない)
        var leX = frameLeft + options.MarginForeAftMm;
        var teX = leX + item.TeOffsetXMm;
        page.DrawLine(new Point2D(leX, frameBottom), new Point2D(leX, frameTop), strokeWidth);
        page.DrawLine(new Point2D(teX, frameBottom), new Point2D(teX, frameTop), strokeWidth);

        // 4. 回転済み翼型輪郭の配置・描画
        var leY = frameBottom + item.FrameHeightMm * 0.5 - item.VerticalAlignmentMidY;
        var placedPoints = new Point2D[item.RotatedPoints.Count];
        for (var i = 0; i < item.RotatedPoints.Count; i++)
        {
            var pt = item.RotatedPoints[i];
            placedPoints[i] = new Point2D(leX + pt.X, leY + pt.Y);
        }

        page.DrawPolyline(placedPoints, closed: true, strokeWidth);

        // 5. ラベル描画 (プロジェクト名・部位・翼弦・実効角)
        if (options.IncludeLabels && !string.IsNullOrWhiteSpace(item.Label))
        {
            var labelX = frameLeft + item.Spec.LabelOffsetXMm;
            var labelY = frameBottom - LabelOffsetBelowFrameMm + item.Spec.LabelOffsetYMm;
            page.DrawText(item.Label, labelX, labelY, DefaultLabelFontSizePt);
        }

        return new PlacedAirfoilFrame(
            Label: item.Label,
            PageIndex: pageIndex,
            FrameLeftMm: frameLeft,
            FrameBottomMm: frameBottom,
            FrameWidthMm: item.FrameWidthMm,
            TotalHeightMm: item.TotalHeightMm,
            LeXMm: leX,
            TeXMm: teX);
    }

    private static void DrawPageScaleBar(PdfPageBuilder page, AirfoilMasterPdfOptions options)
    {
        var scaleBarX = Math.Max(options.PrintableMarginMm, 10.0);
        var scaleBarY = Math.Max(options.PrintableMarginMm + 4.0, 9.0);
        page.DrawScaleBar50mm(scaleBarX, scaleBarY);
    }
}
