using System.Globalization;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Sections;

namespace PlaneDesign.Core.Pdf;

public enum FuselageOversizeMode
{
    SwitchToA3,
    SplitPages,
    Error
}

public sealed record FuselageMasterItem(
    string Label,
    double XMm,
    IReadOnlyList<Point2D> OuterContour,
    IReadOnlyList<Point2D>? InnerContour,
    double WallThicknessMm,
    FuselageFilletConfig FilletConfig,
    bool IsHalfSection = true,
    bool IsLeftHalf = true,
    int? BlockIndex = null,
    string? FaceLabel = null,
    string? SideLabel = null,
    IReadOnlyList<IReadOnlyList<Point2D>>? AdditionalInnerContours = null);

public sealed record FuselageMasterPdfOptions(
    bool HalfSection = true,
    bool LeftHalf = true,
    double PageMarginMm = 12.0,
    double ItemSpacingMm = 10.0,
    double StrokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm,
    FuselageOversizeMode OversizeMode = FuselageOversizeMode.SwitchToA3);

public sealed record PlacedMasterBounds(
    string Label,
    int PageIndex,
    double MinXMm,
    double MinYMm,
    double MaxXMm,
    double MaxYMm);

public sealed record FuselageMasterPdfResult(
    byte[] PdfBytes,
    PageSizeMm PageSizeUsed,
    int PageCount,
    IReadOnlyList<PlacedMasterBounds> Placements,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 胴体断面マスター PDF（1:1 実寸、半割り・延長タブ・中実/中空切替・非重複レイアウト・連番出力）を生成するエクスポーター。
/// </summary>
public static class FuselageMasterPdfExporter
{
    private const double FooterSpaceMm = 10.0;
    private const double LabelHeaderHeightMm = 10.0;
    private const double LabelFontSizePt = 7.5;
    private const double ConservativeCharWidthEm = 0.72;
    private const double TileOverlapMm = 10.0;
    private const double AlignmentTickHalfLenMm = 2.0;
    private const double GeometryEpsilon = 1e-9;

    private sealed record PreparedMasterItem(
        FuselageMasterItem Source,
        IReadOnlyList<PolylineDrawOp> Polylines,
        IReadOnlyList<(Point2D Start, Point2D End)> Lines,
        double GeomMinX,
        double GeomMinY,
        double GeomWidth,
        double GeomHeight,
        string HeaderLine1,
        string HeaderLine2,
        double ItemWidthMm,
        double ItemHeightMm);

    private sealed record PolylineDrawOp(IReadOnlyList<Point2D> Points, bool Closed);

    /// <summary>
    /// 指定された <see cref="FuselageMasterItem"/> 列から 1:1 実寸の胴体断面マスター PDF を構築します。
    /// </summary>
    /// <remarks>
    /// 半割り設定および左右判定は各要素の <see cref="FuselageMasterItem.IsHalfSection"/> / <see cref="FuselageMasterItem.IsLeftHalf"/> が優先されます。
    /// <see cref="FuselageMasterPdfOptions.HalfSection"/> / <see cref="FuselageMasterPdfOptions.LeftHalf"/> は
    /// <see cref="BuildFromFuselageStations"/> および <see cref="BuildFromWingFilletBatch"/> でアイテムを生成する際の既定値として使用されます。
    /// </remarks>
    public static FuselageMasterPdfResult BuildFromItems(
        IReadOnlyList<FuselageMasterItem> items,
        FuselageMasterPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            throw new ArgumentException("At least one fuselage master item is required.", nameof(items));
        }

        var opts = options ?? new FuselageMasterPdfOptions();
        ValidateOptions(opts);

        var warnings = new List<string>();
        var prepared = new List<PreparedMasterItem>(items.Count);
        foreach (var item in items)
        {
            prepared.Add(PrepareItem(item, warnings));
        }

        var a4 = VectorPdfWriter.A4Landscape;
        var a4UsableW = a4.WidthMm - 2.0 * opts.PageMarginMm;
        var a4UsableH = a4.HeightMm - 2.0 * opts.PageMarginMm - FooterSpaceMm;

        if (a4UsableW <= 1.0 || a4UsableH <= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                opts.PageMarginMm,
                $"PageMarginMm ({opts.PageMarginMm:F2}mm) leaves insufficient usable area on A4 Landscape.");
        }

        var oversizedForA4 = prepared
            .Where(p => p.ItemWidthMm > a4UsableW + GeometryEpsilon || p.ItemHeightMm > a4UsableH + GeometryEpsilon)
            .ToList();

        var pageSize = a4;
        var useSplitTiling = false;

        if (oversizedForA4.Count > 0)
        {
            var first = oversizedForA4[0];
            switch (opts.OversizeMode)
            {
                case FuselageOversizeMode.Error:
                    throw new InvalidOperationException(
                        $"Item '{first.Source.Label}' ({first.ItemWidthMm:F2}mm x {first.ItemHeightMm:F2}mm) exceeds A4 Landscape usable area ({a4UsableW:F2}mm x {a4UsableH:F2}mm).");

                case FuselageOversizeMode.SwitchToA3:
                    pageSize = VectorPdfWriter.A3Landscape;
                    var a3UsableW = pageSize.WidthMm - 2.0 * opts.PageMarginMm;
                    var a3UsableH = pageSize.HeightMm - 2.0 * opts.PageMarginMm - FooterSpaceMm;

                    foreach (var ov in oversizedForA4)
                    {
                        warnings.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"Item '{ov.Source.Label}' ({ov.ItemWidthMm:F2}mm x {ov.ItemHeightMm:F2}mm) exceeds A4 usable area ({a4UsableW:F2}mm x {a4UsableH:F2}mm); switched to A3 Landscape ({pageSize.WidthMm:F0}mm x {pageSize.HeightMm:F0}mm)."));

                        if (ov.ItemWidthMm > a3UsableW + GeometryEpsilon || ov.ItemHeightMm > a3UsableH + GeometryEpsilon)
                        {
                            throw new InvalidOperationException(
                                $"Item '{ov.Source.Label}' ({ov.ItemWidthMm:F2}mm x {ov.ItemHeightMm:F2}mm) also exceeds A3 Landscape usable area ({a3UsableW:F2}mm x {a3UsableH:F2}mm).");
                        }
                    }
                    break;

                case FuselageOversizeMode.SplitPages:
                    useSplitTiling = true;
                    foreach (var ov in oversizedForA4)
                    {
                        warnings.Add(string.Create(
                            CultureInfo.InvariantCulture,
                            $"Item '{ov.Source.Label}' ({ov.ItemWidthMm:F2}mm x {ov.ItemHeightMm:F2}mm) exceeds A4 usable area ({a4UsableW:F2}mm x {a4UsableH:F2}mm); splitting across tiled A4 pages with overlap alignment ticks."));
                    }
                    break;

                default:
                    throw new ArgumentOutOfRangeException(nameof(options), opts.OversizeMode, "Unsupported FuselageOversizeMode.");
            }
        }

        var doc = new VectorPdfDocument();
        var placements = new List<PlacedMasterBounds>(prepared.Count);

        if (useSplitTiling)
        {
            RenderWithSplitTiling(doc, prepared, pageSize, opts, placements);
        }
        else
        {
            RenderWithShelfPacking(doc, prepared, pageSize, opts, placements);
        }

        var pdfBytes = doc.BuildBytes();

        if (doc.HasNonAsciiSubstitutions)
        {
            warnings.Add("標準フォント非対応文字（非ASCII等）が '?' に置換されました。");
        }

        return new FuselageMasterPdfResult(
            PdfBytes: pdfBytes,
            PageSizeUsed: pageSize,
            PageCount: doc.PageCount,
            Placements: placements,
            Warnings: warnings.Distinct(StringComparer.Ordinal).ToList());
    }

    public static FuselageMasterPdfResult BuildFromFuselageStations(
        FuselagePart fuselage,
        IReadOnlyList<double> xPositionsMm,
        FuselageMasterPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(fuselage);
        ArgumentNullException.ThrowIfNull(xPositionsMm);
        if (xPositionsMm.Count == 0)
        {
            throw new ArgumentException("At least one X position is required.", nameof(xPositionsMm));
        }

        var opts = options ?? new FuselageMasterPdfOptions();
        ValidateOptions(opts);

        var stationWarnings = new List<string>();
        var items = new List<FuselageMasterItem>(xPositionsMm.Count);

        foreach (var xMm in xPositionsMm)
        {
            NumericGuards.EnsureFinite(xMm, nameof(xPositionsMm));
            var eval = HollowSectionEngine.EvaluateAtX(fuselage, xMm);
            stationWarnings.AddRange(eval.Warnings);

            var label = string.Create(CultureInfo.InvariantCulture, $"{fuselage.Name} X={xMm:F1}mm");
            items.Add(new FuselageMasterItem(
                Label: label,
                XMm: xMm,
                OuterContour: eval.OuterContour,
                InnerContour: eval.IsHollow ? eval.InnerContour : null,
                WallThicknessMm: eval.IsHollow ? eval.AppliedWallThicknessMm : 0.0,
                FilletConfig: fuselage.FilletConfig,
                IsHalfSection: opts.HalfSection,
                IsLeftHalf: opts.LeftHalf,
                AdditionalInnerContours: eval.IsHollow ? eval.AdditionalInnerContours : null));
        }

        var result = BuildFromItems(items, opts);
        if (stationWarnings.Count == 0)
        {
            return result;
        }

        var mergedWarnings = stationWarnings
            .Concat(result.Warnings)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return result with { Warnings = mergedWarnings };
    }

    public static FuselageMasterPdfResult BuildFromWingFilletBatch(
        WingFilletBatchResult batch,
        FuselageFilletConfig filletConfig,
        double wallThicknessMm,
        FuselageMasterPdfOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(batch);
        ArgumentNullException.ThrowIfNull(filletConfig);
        NumericGuards.EnsureNonNegative(wallThicknessMm, nameof(wallThicknessMm));
        filletConfig.Validate();

        if (batch.BlockEntries.Count == 0)
        {
            throw new ArgumentException("WingFilletBatchResult must contain at least one block entry.", nameof(batch));
        }

        var opts = options ?? new FuselageMasterPdfOptions();
        ValidateOptions(opts);

        var batchWarnings = new List<string>(batch.ContinuityWarnings);
        var items = new List<FuselageMasterItem>(batch.BlockEntries.Count);

        foreach (var entry in batch.BlockEntries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            ArgumentNullException.ThrowIfNull(entry.Section);
            batchWarnings.AddRange(entry.Section.Warnings);

            var isLeft = entry.SideLabel.Equals("L", StringComparison.OrdinalIgnoreCase)
                || (!entry.SideLabel.Equals("R", StringComparison.OrdinalIgnoreCase) && opts.LeftHalf);

            var label = string.Create(
                CultureInfo.InvariantCulture,
                $"Block {entry.BlockIndex} {entry.FaceLabel} {entry.SideLabel}");

            var isHollow = entry.Section.InnerContourUnfilleted is not null;
            items.Add(new FuselageMasterItem(
                Label: label,
                XMm: entry.XMm,
                OuterContour: entry.Section.OuterContourWithFillet,
                InnerContour: entry.Section.InnerContourUnfilleted,
                WallThicknessMm: isHollow ? wallThicknessMm : 0.0,
                FilletConfig: filletConfig,
                IsHalfSection: opts.HalfSection,
                IsLeftHalf: isLeft,
                BlockIndex: entry.BlockIndex,
                FaceLabel: entry.FaceLabel,
                SideLabel: entry.SideLabel));
        }

        var result = BuildFromItems(items, opts);
        if (batchWarnings.Count == 0)
        {
            return result;
        }

        var mergedWarnings = batchWarnings
            .Concat(result.Warnings)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return result with { Warnings = mergedWarnings };
    }

    public static FuselageMasterPdfResult ExportToFile(
        string outputPath,
        IReadOnlyList<FuselageMasterItem> items,
        FuselageMasterPdfOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var result = BuildFromItems(items, options);
        VectorPdfWriter.WriteFileAtomically(outputPath, result.PdfBytes);
        return result;
    }

    private static void ValidateOptions(FuselageMasterPdfOptions options)
    {
        NumericGuards.EnsureNonNegative(options.PageMarginMm, nameof(options.PageMarginMm));
        NumericGuards.EnsureNonNegative(options.ItemSpacingMm, nameof(options.ItemSpacingMm));
        NumericGuards.EnsurePositive(options.StrokeWidthMm, nameof(options.StrokeWidthMm));
        if (!Enum.IsDefined(options.OversizeMode))
        {
            throw new ArgumentOutOfRangeException(
                nameof(options.OversizeMode),
                options.OversizeMode,
                "Invalid FuselageOversizeMode value.");
        }
    }

    private static PreparedMasterItem PrepareItem(FuselageMasterItem item, List<string> warnings)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentException.ThrowIfNullOrWhiteSpace(item.Label, nameof(item.Label));
        NumericGuards.EnsureFinite(item.XMm, nameof(item.XMm));
        ArgumentNullException.ThrowIfNull(item.OuterContour, nameof(item.OuterContour));
        NumericGuards.EnsureNonNegative(item.WallThicknessMm, nameof(item.WallThicknessMm));
        ArgumentNullException.ThrowIfNull(item.FilletConfig, nameof(item.FilletConfig));
        item.FilletConfig.Validate();

        if (item.OuterContour.Count < 3)
        {
            throw new ArgumentException(
                $"Item '{item.Label}' OuterContour must contain at least 3 points.",
                nameof(item));
        }

        foreach (var pt in item.OuterContour)
        {
            NumericGuards.EnsureFinite(pt, nameof(item.OuterContour));
        }

        if (item.InnerContour is not null)
        {
            if (item.InnerContour.Count < 3)
            {
                throw new ArgumentException(
                    $"Item '{item.Label}' InnerContour must contain at least 3 points when non-null.",
                    nameof(item));
            }

            foreach (var pt in item.InnerContour)
            {
                NumericGuards.EnsureFinite(pt, nameof(item.InnerContour));
            }
        }

        if (item.AdditionalInnerContours is not null)
        {
            foreach (var extraContour in item.AdditionalInnerContours)
            {
                ArgumentNullException.ThrowIfNull(extraContour, nameof(item.AdditionalInnerContours));
                if (extraContour.Count < 3)
                {
                    throw new ArgumentException(
                        $"Item '{item.Label}' AdditionalInnerContours entries must each contain at least 3 points.",
                        nameof(item));
                }

                foreach (var pt in extraContour)
                {
                    NumericGuards.EnsureFinite(pt, nameof(item.AdditionalInnerContours));
                }
            }
        }

        var polylines = new List<PolylineDrawOp>(2);
        var lines = new List<(Point2D Start, Point2D End)>(1);

        if (item.IsHalfSection)
        {
            var half = WingFilletEngine.BuildHalfSectionWithTabs(
                item.OuterContour,
                item.InnerContour,
                item.FilletConfig,
                item.XMm,
                item.IsLeftHalf);

            warnings.AddRange(half.Warnings);

            if (half.OuterHalfContour.Count < 2)
            {
                throw new InvalidOperationException(
                    $"Item '{item.Label}' (X={item.XMm:F2}mm) produced a degenerate half-section contour.");
            }

            polylines.Add(new PolylineDrawOp(half.OuterHalfContour, Closed: false));
            if (half.InnerHalfContour is { Count: >= 2 })
            {
                polylines.Add(new PolylineDrawOp(half.InnerHalfContour, Closed: false));
            }

            if (half.CenterlineStart.DistanceTo(half.CenterlineEnd) > GeometryEpsilon)
            {
                lines.Add((half.CenterlineStart, half.CenterlineEnd));
            }

            if (item.AdditionalInnerContours is not null)
            {
                AppendAdditionalInnerHalfContours(
                    item.AdditionalInnerContours,
                    item.XMm,
                    item.IsLeftHalf,
                    polylines,
                    lines,
                    warnings);
            }
        }
        else
        {
            var outerClosed = StripTrailingDuplicate(item.OuterContour);
            polylines.Add(new PolylineDrawOp(outerClosed, Closed: true));

            if (item.InnerContour is { Count: >= 3 })
            {
                var innerClosed = StripTrailingDuplicate(item.InnerContour);
                polylines.Add(new PolylineDrawOp(innerClosed, Closed: true));
            }

            if (item.AdditionalInnerContours is not null)
            {
                foreach (var extraContour in item.AdditionalInnerContours)
                {
                    polylines.Add(new PolylineDrawOp(StripTrailingDuplicate(extraContour), Closed: true));
                }
            }

            var (clStart, clEnd) = ComputeFullSectionCenterline(outerClosed);
            if (clStart.DistanceTo(clEnd) > GeometryEpsilon)
            {
                lines.Add((clStart, clEnd));
            }
        }

        ComputeGeometryBounds(polylines, lines, out var minX, out var minY, out var maxX, out var maxY);
        var geomW = maxX - minX;
        var geomH = maxY - minY;

        var (line1, line2) = FormatMetadataLines(item);
        if (ContainsPdfUnsupportedAscii(line1) || ContainsPdfUnsupportedAscii(line2))
        {
            warnings.Add(
                $"Item '{item.Label}' contains non-ASCII or control characters in its metadata label; unsupported characters are replaced with '?' in Helvetica PDF text output.");
        }

        var estTextWidthMm = EstimateTextWidthMm(Math.Max(line1.Length, line2.Length), LabelFontSizePt);
        var itemW = Math.Max(geomW, estTextWidthMm);
        var itemH = geomH + LabelHeaderHeightMm;

        return new PreparedMasterItem(
            Source: item,
            Polylines: polylines,
            Lines: lines,
            GeomMinX: minX,
            GeomMinY: minY,
            GeomWidth: geomW,
            GeomHeight: geomH,
            HeaderLine1: line1,
            HeaderLine2: line2,
            ItemWidthMm: itemW,
            ItemHeightMm: itemH);
    }

    private static void RenderWithShelfPacking(
        VectorPdfDocument doc,
        IReadOnlyList<PreparedMasterItem> items,
        PageSizeMm pageSize,
        FuselageMasterPdfOptions opts,
        List<PlacedMasterBounds> placements)
    {
        var usableMinX = opts.PageMarginMm;
        var usableMaxX = pageSize.WidthMm - opts.PageMarginMm;
        var usableMinY = opts.PageMarginMm + FooterSpaceMm;
        var usableMaxY = pageSize.HeightMm - opts.PageMarginMm;

        var pageIndex = 0;
        var page = StartNewPage(doc, pageSize, opts);
        var cursorX = usableMinX;
        var shelfTopY = usableMaxY;
        var shelfHeight = 0.0;

        foreach (var item in items)
        {
            if (cursorX > usableMinX + GeometryEpsilon && cursorX + item.ItemWidthMm > usableMaxX + GeometryEpsilon)
            {
                shelfTopY -= shelfHeight + opts.ItemSpacingMm;
                cursorX = usableMinX;
                shelfHeight = 0.0;
            }

            if (shelfTopY - item.ItemHeightMm < usableMinY - GeometryEpsilon)
            {
                pageIndex++;
                page = StartNewPage(doc, pageSize, opts);
                cursorX = usableMinX;
                shelfTopY = usableMaxY;
                shelfHeight = 0.0;
            }

            var minX = cursorX;
            var maxX = minX + item.ItemWidthMm;
            var maxY = shelfTopY;
            var minY = maxY - item.ItemHeightMm;

            DrawPreparedItem(page, item, minX, minY, opts.StrokeWidthMm);
            placements.Add(new PlacedMasterBounds(item.Source.Label, pageIndex, minX, minY, maxX, maxY));

            cursorX = maxX + opts.ItemSpacingMm;
            shelfHeight = Math.Max(shelfHeight, item.ItemHeightMm);
        }
    }

    private static void RenderWithSplitTiling(
        VectorPdfDocument doc,
        IReadOnlyList<PreparedMasterItem> items,
        PageSizeMm pageSize,
        FuselageMasterPdfOptions opts,
        List<PlacedMasterBounds> placements)
    {
        var usableMinX = opts.PageMarginMm;
        var usableMaxX = pageSize.WidthMm - opts.PageMarginMm;
        var usableMinY = opts.PageMarginMm + FooterSpaceMm;
        var usableMaxY = pageSize.HeightMm - opts.PageMarginMm;
        var usableW = usableMaxX - usableMinX;
        var usableH = usableMaxY - usableMinY;
        var tileGeomUsableH = usableH - LabelHeaderHeightMm;
        if (tileGeomUsableH <= 1.0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(opts),
                opts.PageMarginMm,
                $"PageMarginMm ({opts.PageMarginMm:F2}mm) leaves insufficient height for tiled geometry and label header.");
        }

        var overlap = Math.Min(TileOverlapMm, Math.Min(usableW, tileGeomUsableH) * 0.2);
        var stepX = Math.Max(1.0, usableW - overlap);
        var stepY = Math.Max(1.0, tileGeomUsableH - overlap);

        var pageIndex = -1;
        PdfPageBuilder? currentShelfPage = null;
        var cursorX = usableMinX;
        var shelfTopY = usableMaxY;
        var shelfHeight = 0.0;

        foreach (var item in items)
        {
            var isOversized = item.ItemWidthMm > usableW + GeometryEpsilon
                || item.ItemHeightMm > usableH + GeometryEpsilon;

            if (!isOversized)
            {
                if (currentShelfPage is null)
                {
                    pageIndex++;
                    currentShelfPage = StartNewPage(doc, pageSize, opts);
                    cursorX = usableMinX;
                    shelfTopY = usableMaxY;
                    shelfHeight = 0.0;
                }
                else if (cursorX > usableMinX + GeometryEpsilon
                    && cursorX + item.ItemWidthMm > usableMaxX + GeometryEpsilon)
                {
                    shelfTopY -= shelfHeight + opts.ItemSpacingMm;
                    cursorX = usableMinX;
                    shelfHeight = 0.0;
                }

                if (shelfTopY - item.ItemHeightMm < usableMinY - GeometryEpsilon)
                {
                    pageIndex++;
                    currentShelfPage = StartNewPage(doc, pageSize, opts);
                    cursorX = usableMinX;
                    shelfTopY = usableMaxY;
                    shelfHeight = 0.0;
                }

                var minX = cursorX;
                var maxX = minX + item.ItemWidthMm;
                var maxY = shelfTopY;
                var minY = maxY - item.ItemHeightMm;

                DrawPreparedItem(currentShelfPage, item, minX, minY, opts.StrokeWidthMm);
                placements.Add(new PlacedMasterBounds(item.Source.Label, pageIndex, minX, minY, maxX, maxY));

                cursorX = maxX + opts.ItemSpacingMm;
                shelfHeight = Math.Max(shelfHeight, item.ItemHeightMm);
                continue;
            }

            // タイル分割ページは独立ページとして出力するため、後続の通常配置棚も新ページから再開する
            currentShelfPage = null;

            var cols = item.ItemWidthMm <= usableW + GeometryEpsilon
                ? 1
                : 1 + (int)Math.Ceiling((item.ItemWidthMm - usableW) / stepX);
            var rows = item.GeomHeight <= tileGeomUsableH + GeometryEpsilon
                ? 1
                : 1 + (int)Math.Ceiling((item.GeomHeight - tileGeomUsableH) / stepY);

            for (var row = 0; row < rows; row++)
            {
                var tileGeomMinY = row * stepY;
                var tileGeomMaxY = Math.Min(item.GeomHeight, tileGeomMinY + tileGeomUsableH);
                var tileGeomH = tileGeomMaxY - tileGeomMinY;
                var tileTotalH = tileGeomH + LabelHeaderHeightMm;

                for (var col = 0; col < cols; col++)
                {
                    var tileLocalMinX = col * stepX;
                    var tileLocalMaxX = Math.Min(item.ItemWidthMm, tileLocalMinX + usableW);
                    var tileW = tileLocalMaxX - tileLocalMinX;

                    pageIndex++;
                    var tilePage = StartNewPage(doc, pageSize, opts);

                    var placeMinX = usableMinX;
                    var placeMaxX = placeMinX + tileW;
                    var placeMaxY = usableMaxY;
                    var placeMinY = placeMaxY - tileTotalH;
                    var geomTopY = placeMinY + tileGeomH;

                    var offsetX = placeMinX - item.GeomMinX - tileLocalMinX;
                    var offsetY = placeMinY - item.GeomMinY - tileGeomMinY;

                    var clipMinX = item.GeomMinX + tileLocalMinX;
                    var clipMaxX = item.GeomMinX + tileLocalMaxX;
                    var clipMinY = item.GeomMinY + tileGeomMinY;
                    var clipMaxY = item.GeomMinY + tileGeomMaxY;

                    if (clipMaxY > clipMinY + GeometryEpsilon)
                    {
                        DrawClippedItemGeometry(
                            tilePage,
                            item,
                            clipMinX,
                            clipMinY,
                            clipMaxX,
                            clipMaxY,
                            offsetX,
                            offsetY,
                            opts.StrokeWidthMm);
                    }

                    DrawTileOverlapAlignmentTicks(
                        tilePage,
                        placeMinX,
                        placeMinY,
                        placeMaxX,
                        geomTopY,
                        row,
                        rows,
                        col,
                        cols,
                        overlap,
                        opts.StrokeWidthMm);

                    var tileTag = string.Create(CultureInfo.InvariantCulture, $"[Tile R{row + 1}C{col + 1}/{rows}x{cols}]");
                    tilePage.DrawText($"{item.HeaderLine1} {tileTag}", placeMinX, geomTopY + 6.5, LabelFontSizePt);
                    tilePage.DrawText(item.HeaderLine2, placeMinX, geomTopY + 2.5, LabelFontSizePt);

                    placements.Add(new PlacedMasterBounds(
                        Label: $"{item.Source.Label} {tileTag}",
                        PageIndex: pageIndex,
                        MinXMm: placeMinX,
                        MinYMm: placeMinY,
                        MaxXMm: placeMaxX,
                        MaxYMm: placeMaxY));
                }
            }
        }
    }

    private static PdfPageBuilder StartNewPage(
        VectorPdfDocument doc,
        PageSizeMm pageSize,
        FuselageMasterPdfOptions opts)
    {
        var page = doc.AddPage(pageSize);
        page.DrawScaleBar50mm(opts.PageMarginMm, opts.PageMarginMm);
        return page;
    }

    private static void DrawPreparedItem(
        PdfPageBuilder page,
        PreparedMasterItem item,
        double placeMinX,
        double placeMinY,
        double strokeWidthMm)
    {
        var offsetX = placeMinX - item.GeomMinX;
        var offsetY = placeMinY - item.GeomMinY;

        foreach (var poly in item.Polylines)
        {
            var shifted = new Point2D[poly.Points.Count];
            for (var i = 0; i < poly.Points.Count; i++)
            {
                var p = poly.Points[i];
                shifted[i] = new Point2D(p.X + offsetX, p.Y + offsetY);
            }

            page.DrawPolyline(shifted, poly.Closed, strokeWidthMm);
        }

        foreach (var (start, end) in item.Lines)
        {
            page.DrawLine(
                new Point2D(start.X + offsetX, start.Y + offsetY),
                new Point2D(end.X + offsetX, end.Y + offsetY),
                strokeWidthMm);
        }

        var headerBaseY = placeMinY + item.GeomHeight;
        page.DrawText(item.HeaderLine1, placeMinX, headerBaseY + 6.5, LabelFontSizePt);
        page.DrawText(item.HeaderLine2, placeMinX, headerBaseY + 2.5, LabelFontSizePt);
    }

    private static void DrawClippedItemGeometry(
        PdfPageBuilder page,
        PreparedMasterItem item,
        double clipMinX,
        double clipMinY,
        double clipMaxX,
        double clipMaxY,
        double offsetX,
        double offsetY,
        double strokeWidthMm)
    {
        foreach (var poly in item.Polylines)
        {
            var count = poly.Points.Count;
            var edgeCount = poly.Closed ? count : count - 1;
            for (var i = 0; i < edgeCount; i++)
            {
                var a = poly.Points[i];
                var b = poly.Points[(i + 1) % count];
                if (TryClipSegment(a, b, clipMinX, clipMinY, clipMaxX, clipMaxY, out var ca, out var cb))
                {
                    page.DrawLine(
                        new Point2D(ca.X + offsetX, ca.Y + offsetY),
                        new Point2D(cb.X + offsetX, cb.Y + offsetY),
                        strokeWidthMm);
                }
            }
        }

        foreach (var (start, end) in item.Lines)
        {
            if (TryClipSegment(start, end, clipMinX, clipMinY, clipMaxX, clipMaxY, out var ca, out var cb))
            {
                page.DrawLine(
                    new Point2D(ca.X + offsetX, ca.Y + offsetY),
                    new Point2D(cb.X + offsetX, cb.Y + offsetY),
                    strokeWidthMm);
            }
        }
    }

    private static void DrawTileOverlapAlignmentTicks(
        PdfPageBuilder page,
        double minX,
        double minY,
        double maxX,
        double maxY,
        int row,
        int rows,
        int col,
        int cols,
        double overlap,
        double strokeWidthMm)
    {
        var tickPositions = new List<Point2D>(8);

        if (col > 0)
        {
            var xLeftInner = Math.Min(maxX, minX + overlap);
            tickPositions.Add(new Point2D(minX, minY));
            tickPositions.Add(new Point2D(minX, maxY));
            tickPositions.Add(new Point2D(xLeftInner, minY));
            tickPositions.Add(new Point2D(xLeftInner, maxY));
        }

        if (col < cols - 1)
        {
            var xRightInner = Math.Max(minX, maxX - overlap);
            tickPositions.Add(new Point2D(maxX, minY));
            tickPositions.Add(new Point2D(maxX, maxY));
            tickPositions.Add(new Point2D(xRightInner, minY));
            tickPositions.Add(new Point2D(xRightInner, maxY));
        }

        if (row > 0)
        {
            var yBottomInner = Math.Min(maxY, minY + overlap);
            tickPositions.Add(new Point2D(minX, minY));
            tickPositions.Add(new Point2D(maxX, minY));
            tickPositions.Add(new Point2D(minX, yBottomInner));
            tickPositions.Add(new Point2D(maxX, yBottomInner));
        }

        if (row < rows - 1)
        {
            var yTopInner = Math.Max(minY, maxY - overlap);
            tickPositions.Add(new Point2D(minX, maxY));
            tickPositions.Add(new Point2D(maxX, maxY));
            tickPositions.Add(new Point2D(minX, yTopInner));
            tickPositions.Add(new Point2D(maxX, yTopInner));
        }

        foreach (var pt in tickPositions.Distinct())
        {
            page.DrawLine(
                new Point2D(pt.X - AlignmentTickHalfLenMm, pt.Y),
                new Point2D(pt.X + AlignmentTickHalfLenMm, pt.Y),
                strokeWidthMm);
            page.DrawLine(
                new Point2D(pt.X, pt.Y - AlignmentTickHalfLenMm),
                new Point2D(pt.X, pt.Y + AlignmentTickHalfLenMm),
                strokeWidthMm);
        }
    }

    private static bool TryClipSegment(
        Point2D a,
        Point2D b,
        double minX,
        double minY,
        double maxX,
        double maxY,
        out Point2D clippedA,
        out Point2D clippedB)
    {
        // Liang-Barsky 2D 線分クリッピング
        var dx = b.X - a.X;
        var dy = b.Y - a.Y;
        var t0 = 0.0;
        var t1 = 1.0;

        if (!ClipTest(-dx, a.X - minX, ref t0, ref t1)
            || !ClipTest(dx, maxX - a.X, ref t0, ref t1)
            || !ClipTest(-dy, a.Y - minY, ref t0, ref t1)
            || !ClipTest(dy, maxY - a.Y, ref t0, ref t1))
        {
            clippedA = default;
            clippedB = default;
            return false;
        }

        clippedA = new Point2D(a.X + t0 * dx, a.Y + t0 * dy);
        clippedB = new Point2D(a.X + t1 * dx, a.Y + t1 * dy);
        return clippedA.DistanceTo(clippedB) > GeometryEpsilon;
    }

    private static bool ClipTest(double p, double q, ref double t0, ref double t1)
    {
        if (Math.Abs(p) <= 1e-12)
        {
            return q >= -1e-9;
        }

        var r = q / p;
        if (p < 0.0)
        {
            if (r > t1) return false;
            if (r > t0) t0 = r;
        }
        else
        {
            if (r < t0) return false;
            if (r < t1) t1 = r;
        }

        return true;
    }

    private static (string Line1, string Line2) FormatMetadataLines(FuselageMasterItem item)
    {
        var blockParts = new List<string>(3);
        if (item.BlockIndex.HasValue)
        {
            blockParts.Add(string.Create(CultureInfo.InvariantCulture, $"B{item.BlockIndex.Value}"));
        }
        if (!string.IsNullOrWhiteSpace(item.FaceLabel))
        {
            blockParts.Add(item.FaceLabel.Trim());
        }
        if (!string.IsNullOrWhiteSpace(item.SideLabel))
        {
            blockParts.Add(item.SideLabel.Trim());
        }

        var line1 = blockParts.Count > 0
            ? $"{item.Label} [{string.Join(' ', blockParts)}]"
            : item.Label;

        var line2 = string.Create(
            CultureInfo.InvariantCulture,
            $"X={item.XMm:F1}mm t={item.WallThicknessMm:F1}mm Scale 1:1");

        return (line1, line2);
    }

    private static void AppendAdditionalInnerHalfContours(
        IReadOnlyList<IReadOnlyList<Point2D>> additionalInnerContours,
        double xMm,
        bool isLeftHalf,
        List<PolylineDrawOp> polylines,
        List<(Point2D Start, Point2D End)> lines,
        List<string> warnings)
    {
        var noTabConfig = new FuselageFilletConfig(0.0, 0.0, 0.0);

        foreach (var extraContour in additionalInnerContours)
        {
            var minX = extraContour.Min(p => p.X);
            var maxX = extraContour.Max(p => p.X);

            if (isLeftHalf)
            {
                // 完全に右半側 (+Y) のポケットは左半断面に含まれない
                if (minX > 1e-6)
                {
                    continue;
                }

                // 完全に左半側 (-Y) に収まり Y=0 を跨がないポケットは閉ループのまま描画する
                if (maxX <= 1e-6)
                {
                    polylines.Add(new PolylineDrawOp(StripTrailingDuplicate(extraContour), Closed: true));
                    continue;
                }
            }
            else
            {
                // 完全に左半側 (-Y) のポケットは右半断面に含まれない
                if (maxX < -1e-6)
                {
                    continue;
                }

                // 完全に右半側 (+Y) に収まり Y=0 を跨がないポケットは閉ループのまま描画する
                if (minX >= -1e-6)
                {
                    polylines.Add(new PolylineDrawOp(StripTrailingDuplicate(extraContour), Closed: true));
                    continue;
                }
            }

            var extraHalf = WingFilletEngine.BuildHalfSectionWithTabs(
                extraContour,
                innerContour: null,
                noTabConfig,
                xMm,
                isLeftHalf);

            warnings.AddRange(extraHalf.Warnings);

            if (extraHalf.OuterHalfContour.Count >= 2)
            {
                polylines.Add(new PolylineDrawOp(extraHalf.OuterHalfContour, Closed: false));
                if (extraHalf.CenterlineStart.DistanceTo(extraHalf.CenterlineEnd) > GeometryEpsilon)
                {
                    lines.Add((extraHalf.CenterlineStart, extraHalf.CenterlineEnd));
                }
            }
        }
    }

    private static bool ContainsPdfUnsupportedAscii(string text)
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

    private static double EstimateTextWidthMm(int charCount, double fontSizePt)
    {
        if (charCount <= 0)
        {
            return 0.0;
        }

        // Helvetica 大文字・数字でも右隣アイテムと重ならない保守的な字幅係数 (>= 0.72 em)
        var charWidthMm = fontSizePt * ConservativeCharWidthEm / VectorPdfWriter.MmToPt;
        return charCount * charWidthMm;
    }

    private static IReadOnlyList<Point2D> StripTrailingDuplicate(IReadOnlyList<Point2D> polygon)
    {
        if (polygon.Count >= 2 && polygon[0].DistanceTo(polygon[^1]) <= 1e-7)
        {
            return polygon.Take(polygon.Count - 1).ToArray();
        }
        return polygon;
    }

    private static (Point2D Start, Point2D End) ComputeFullSectionCenterline(IReadOnlyList<Point2D> closedPolygon)
    {
        var zHits = new List<double>();
        var n = closedPolygon.Count;
        var minZ = double.PositiveInfinity;
        var maxZ = double.NegativeInfinity;

        for (var i = 0; i < n; i++)
        {
            var a = closedPolygon[i];
            var b = closedPolygon[(i + 1) % n];
            if (a.Y < minZ) minZ = a.Y;
            if (a.Y > maxZ) maxZ = a.Y;

            if (Math.Abs(a.X) <= 1e-7)
            {
                zHits.Add(a.Y);
            }

            if ((a.X < -1e-7 && b.X > 1e-7) || (a.X > 1e-7 && b.X < -1e-7))
            {
                var t = Math.Clamp(-a.X / (b.X - a.X), 0.0, 1.0);
                zHits.Add(a.Y + t * (b.Y - a.Y));
            }
        }

        if (zHits.Count >= 2)
        {
            return (new Point2D(0.0, zHits.Max()), new Point2D(0.0, zHits.Min()));
        }

        return (new Point2D(0.0, maxZ), new Point2D(0.0, minZ));
    }

    private static void ComputeGeometryBounds(
        IReadOnlyList<PolylineDrawOp> polylines,
        IReadOnlyList<(Point2D Start, Point2D End)> lines,
        out double minX,
        out double minY,
        out double maxX,
        out double maxY)
    {
        minX = double.PositiveInfinity;
        minY = double.PositiveInfinity;
        maxX = double.NegativeInfinity;
        maxY = double.NegativeInfinity;

        foreach (var poly in polylines)
        {
            foreach (var p in poly.Points)
            {
                if (p.X < minX) minX = p.X;
                if (p.Y < minY) minY = p.Y;
                if (p.X > maxX) maxX = p.X;
                if (p.Y > maxY) maxY = p.Y;
            }
        }

        foreach (var (start, end) in lines)
        {
            if (start.X < minX) minX = start.X;
            if (start.Y < minY) minY = start.Y;
            if (start.X > maxX) maxX = start.X;
            if (start.Y > maxY) maxY = start.Y;

            if (end.X < minX) minX = end.X;
            if (end.Y < minY) minY = end.Y;
            if (end.X > maxX) maxX = end.X;
            if (end.Y > maxY) maxY = end.Y;
        }
    }
}
