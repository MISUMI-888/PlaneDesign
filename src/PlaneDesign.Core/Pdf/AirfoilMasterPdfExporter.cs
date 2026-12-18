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
    double LabelOffsetYMm = 0.0);

/// <summary>
/// 翼型マスター PDF 出力オプション (SPEC.md 5.2 節 / 機体制作前提.md 第 11 章準拠)。
/// 用紙は常に A3 横 (420 x 297 mm)、尺度 1:1、前後余白は 20 mm 固定とする。
/// </summary>
public sealed record AirfoilMasterPdfOptions(
    double FrameHeightMm = 50.0,
    double TopBandHeightMm = 1.0,
    double MarginForeAftMm = 20.0,
    double PrintableMarginMm = 5.0,
    double ItemGapMm = 8.0,
    bool PackMultipleOnPage = true,
    double StrokeWidthMm = VectorPdfWriter.DefaultStrokeWidthMm,
    bool ConfirmHeightOverride = false);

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
    IReadOnlyList<string> Warnings);

/// <summary>
/// SPEC.md 5.2 節・機体制作前提.md 第 11 章 (Kawasaki Master.exe 同等機能) に準拠した
/// A3 横・尺度 1:1 の翼型マスター PDF エクスポーター。
/// </summary>
public static class AirfoilMasterPdfExporter
{
    private const double StandardMainFrameHeightMm = 50.0;
    private const double StandardTopBandHeightMm = 1.0;
    private const double FixedForeAftMarginMm = 20.0;
    private const double MinEffectiveAngleDeg = -80.0;
    private const double MaxEffectiveAngleDeg = 80.0;
    private const double AngleZeroEpsilon = 1e-6;
    private const double DuplicatePointEpsilon = 1e-9;
    private const double DimensionComparisonEpsilon = 1e-6;
    private const double DefaultLabelFontSizePt = 8.0;
    private const double LabelWidthSafetyEmFactor = 0.72;
    private const double LabelOffsetBelowFrameMm = 4.5;
    private const double DefaultLabelClearanceBelowMm = 6.0;
    private const double ScaleBarReservedHeightMm = 18.0;

    private sealed record PreparedMasterItem(
        AirfoilMasterSpec Spec,
        string Label,
        IReadOnlyList<Point2D> RotatedPoints,
        double TeOffsetXMm,
        double FrameWidthMm,
        double TotalHeightMm,
        double VerticalAlignmentMidY,
        double OccupiedWidthMm,
        double OccupiedHeightMm,
        double FrameOffsetXMm,
        double FrameOffsetFromTopMm);

    private sealed record LayoutRow(
        IReadOnlyList<PreparedMasterItem> Items,
        double TotalWidthMm,
        double MaxOccupiedHeightMm,
        double RowTopY);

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

        var pageSize = VectorPdfWriter.A3Landscape;
        var warnings = new List<string>();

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
                    warnings);
            }

            warnings.Add(
                $"主外枠高さ FrameHeightMm ({options.FrameHeightMm:F1}mm) を規定値 {StandardMainFrameHeightMm:F1}mm から変更して出力します (ConfirmHeightOverride 有効)。");
        }

        var preparedSpecs = new List<PreparedMasterItem>(specs.Count);

        foreach (var spec in specs)
        {
            var prepared = PrepareSpec(spec, options, pageSize, warnings, out var stopMessage);
            if (stopMessage is not null)
            {
                return CreateStoppedResult(pageSize, stopMessage, warnings);
            }

            preparedSpecs.Add(prepared!);
        }

        var expandedItems = ExpandCopies(preparedSpecs);
        var pagesLayout = options.PackMultipleOnPage
            ? PackItemsOntoPages(expandedItems, options, pageSize)
            : LayoutOneItemPerPage(expandedItems, options, pageSize);

        var document = new VectorPdfDocument();
        var placements = new List<PlacedAirfoilFrame>(expandedItems.Count);

        for (var pageIndex = 0; pageIndex < pagesLayout.Count; pageIndex++)
        {
            var page = document.AddPage(pageSize);
            var rows = pagesLayout[pageIndex];

            foreach (var row in rows)
            {
                var cursorX = (pageSize.WidthMm - row.TotalWidthMm) * 0.5;

                foreach (var item in row.Items)
                {
                    var frameLeft = cursorX + item.FrameOffsetXMm;
                    var frameBottom = row.RowTopY - item.FrameOffsetFromTopMm - item.TotalHeightMm;

                    var placement = DrawMasterItem(page, pageIndex, frameLeft, frameBottom, item, options);
                    placements.Add(placement);

                    cursorX += item.OccupiedWidthMm + options.ItemGapMm;
                }
            }

            DrawPageScaleBar(page, options);
        }

        var pdfBytes = document.BuildBytes();
        return new AirfoilMasterPdfResult(
            PdfBytes: pdfBytes,
            OutputStoppedForConfirmation: false,
            ConfirmationMessage: null,
            PageSizeUsed: pageSize,
            PageCount: document.PageCount,
            Placements: placements,
            Warnings: warnings);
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
        IReadOnlyList<string> warnings) =>
        new(
            PdfBytes: null,
            OutputStoppedForConfirmation: true,
            ConfirmationMessage: confirmationMessage,
            PageSizeUsed: pageSize,
            PageCount: 0,
            Placements: [],
            Warnings: warnings);

    private static void ValidateOptions(AirfoilMasterPdfOptions options)
    {
        NumericGuards.EnsurePositive(options.FrameHeightMm, nameof(options.FrameHeightMm));
        NumericGuards.EnsureNonNegative(options.TopBandHeightMm, nameof(options.TopBandHeightMm));
        NumericGuards.EnsureFinite(options.MarginForeAftMm, nameof(options.MarginForeAftMm));
        NumericGuards.EnsureNonNegative(options.PrintableMarginMm, nameof(options.PrintableMarginMm));
        NumericGuards.EnsureNonNegative(options.ItemGapMm, nameof(options.ItemGapMm));
        NumericGuards.EnsurePositive(options.StrokeWidthMm, nameof(options.StrokeWidthMm));

        if (Math.Abs(options.MarginForeAftMm - FixedForeAftMarginMm) > DimensionComparisonEpsilon)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.MarginForeAftMm,
                $"MarginForeAftMm must be fixed at {FixedForeAftMarginMm:F1} mm per SPEC.md 5.2 and nokolat.md.");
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
        out string? stopMessage)
    {
        // 前縁 (0, 0) 中心の回転: 実効角正 = 機首上げ (時計回り: 後縁が下がる)
        var angleRad = spec.EffectiveAngleDeg * Math.PI / 180.0;
        var cos = Math.Cos(angleRad);
        var sin = Math.Sin(angleRad);

        var teOffsetX = spec.ChordMm * cos;
        var frameWidth = teOffsetX + 2.0 * options.MarginForeAftMm;
        var totalHeight = options.FrameHeightMm + options.TopBandHeightMm;

        // A3 横幅超過時は出力停止
        if (frameWidth > pageSize.WidthMm)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の外枠幅 {frameWidth:F1}mm " +
                $"(回転後弦長 {teOffsetX:F1}mm + 前後余白 {2.0 * options.MarginForeAftMm:F1}mm) が A3 横幅 {pageSize.WidthMm:F1}mm を超えているため出力を停止しました。" +
                "翼弦長を確認するか、分割出力をご検討ください。";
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

        // 回転後の翼型実座標 X 範囲が外枠 [-MarginForeAftMm, teOffsetX + MarginForeAftMm] を越える場合は停止
        if (minX < -options.MarginForeAftMm || maxX > teOffsetX + options.MarginForeAftMm)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の回転後 X 範囲 " +
                $"[{minX:F1}, {maxX:F1}]mm が外枠範囲 [{-options.MarginForeAftMm:F1}, {teOffsetX + options.MarginForeAftMm:F1}]mm を超えているため出力を停止しました。" +
                "実効角または翼弦長をご確認ください。";
            return null;
        }

        // 高さ超過チェック
        var verticalSpan = maxY - minY;
        if (verticalSpan > options.FrameHeightMm)
        {
            if (!options.ConfirmHeightOverride)
            {
                stopMessage =
                    $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の上下幅 " +
                    $"{verticalSpan:F1}mm が外枠高さ {options.FrameHeightMm:F1}mm を超えているため出力を停止しました。" +
                    "外枠高さの引き上げを確認するか、ConfirmHeightOverride を有効にしてください。";
                return null;
            }

            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm, 実効角 {spec.EffectiveAngleDeg:F1}deg) の上下幅 " +
                $"{verticalSpan:F1}mm が外枠高さ {options.FrameHeightMm:F1}mm を超えていますが、高さ超過確認済みのため出力を続行します。");
        }

        // 垂直位置合わせ (実効角 0° でも高キャンバー等で翼弦線基準では枠を突き抜ける場合は BB 中央揃えへ切替)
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
                    $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm) は実効角 0deg で翼弦線基準のままでは上下枠 (±{halfFrameHeight:F1}mm) を超えるため、" +
                    "バウンディングボックス中心を枠高さ中央へ自動調整しました。");
            }
        }
        else
        {
            verticalAlignmentMidY = (minY + maxY) * 0.5;
        }

        var label = FormatLabel(spec);
        if (ContainsPdfReplacedCharacters(label))
        {
            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' のラベル \"{label}\" に非 ASCII 文字または制御文字が含まれているため、PDF 上では '?' に置換して描画されます。");
        }

        // ラベルの推定幅 (0.72 em 安全係数) とオフセットを含む占有範囲を算出
        var emMm = DefaultLabelFontSizePt / VectorPdfWriter.MmToPt;
        var estimatedLabelWidthMm = label.Length * emMm * LabelWidthSafetyEmFactor;

        var relLabelLeft = spec.LabelOffsetXMm;
        var relLabelRight = spec.LabelOffsetXMm + estimatedLabelWidthMm;
        var relLabelBaselineY = -LabelOffsetBelowFrameMm + spec.LabelOffsetYMm;
        var relLabelBottom = Math.Min(
            relLabelBaselineY - 0.3 * emMm - 0.5,
            spec.LabelOffsetYMm <= 0.0 ? -DefaultLabelClearanceBelowMm + spec.LabelOffsetYMm : double.PositiveInfinity);
        var relLabelTop = relLabelBaselineY + emMm + 0.5;

        var relMinX = Math.Min(0.0, relLabelLeft);
        var relMaxX = Math.Max(frameWidth, relLabelRight);
        var relMinY = Math.Min(0.0, relLabelBottom);
        var relMaxY = Math.Max(totalHeight, relLabelTop);

        var occupiedWidth = relMaxX - relMinX;
        var occupiedHeight = relMaxY - relMinY;
        var frameOffsetX = -relMinX;
        var frameOffsetFromTop = relMaxY - totalHeight;

        var usableWidth = pageSize.WidthMm - 2.0 * options.PrintableMarginMm;
        var usableBottomY = options.PrintableMarginMm + ScaleBarReservedHeightMm;
        var usableTopY = pageSize.HeightMm - options.PrintableMarginMm;
        var usableHeight = usableTopY - usableBottomY;

        if (occupiedWidth > pageSize.WidthMm)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' の外枠・ラベル占有幅 {occupiedWidth:F1}mm (外枠 {frameWidth:F1}mm, ラベルオフセット {spec.LabelOffsetXMm:F1}mm) が " +
                $"A3 横幅 {pageSize.WidthMm:F1}mm を超えているため出力を停止しました。ラベル位置または翼弦長をご確認ください。";
            return null;
        }

        if (usableHeight <= 0.0 || occupiedHeight > usableHeight)
        {
            stopMessage =
                $"翼型 '{spec.Airfoil.Name}' の外枠・ラベル占有高さ {occupiedHeight:F1}mm が " +
                $"A3 有効高さ {Math.Max(0.0, usableHeight):F1}mm (下端 50mm スケールバー領域を除く) を超えているため出力を停止しました。" +
                "外枠高さまたはラベル位置をご確認ください。";
            return null;
        }

        // 印刷可能余白 (3〜5mm) への干渉警告
        if (frameWidth > usableWidth)
        {
            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' (翼弦長 {spec.ChordMm:F1}mm) の外枠幅 {frameWidth:F1}mm が " +
                $"印刷可能領域幅 {usableWidth:F1}mm (左右余白 {options.PrintableMarginMm:F1}mm) を超えており、" +
                "プリンタの印刷不可余白 (3〜5mm) に掛かるおそれがあります。");
        }
        else if (occupiedWidth > usableWidth)
        {
            warnings.Add(
                $"翼型 '{spec.Airfoil.Name}' の外枠・ラベル占有幅 {occupiedWidth:F1}mm が " +
                $"印刷可能領域幅 {usableWidth:F1}mm (左右余白 {options.PrintableMarginMm:F1}mm) を超えています。");
        }

        stopMessage = null;
        return new PreparedMasterItem(
            Spec: spec,
            Label: label,
            RotatedPoints: rotatedPoints,
            TeOffsetXMm: teOffsetX,
            FrameWidthMm: frameWidth,
            TotalHeightMm: totalHeight,
            VerticalAlignmentMidY: verticalAlignmentMidY,
            OccupiedWidthMm: occupiedWidth,
            OccupiedHeightMm: occupiedHeight,
            FrameOffsetXMm: frameOffsetX,
            FrameOffsetFromTopMm: frameOffsetFromTop);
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

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{spec.Airfoil.Name} C={spec.ChordMm:F1}mm a={spec.EffectiveAngleDeg:F1}deg");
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

    private static List<List<LayoutRow>> PackItemsOntoPages(
        IReadOnlyList<PreparedMasterItem> items,
        AirfoilMasterPdfOptions options,
        PageSizeMm pageSize)
    {
        var margin = options.PrintableMarginMm;
        var usableWidth = Math.Max(0.0, pageSize.WidthMm - 2.0 * margin);
        var usableTopY = pageSize.HeightMm - margin;
        var usableBottomY = margin + ScaleBarReservedHeightMm;

        // 1. 行 (shelf) ごとにラベル占有範囲込みで水平詰め込みを行う
        var allRows = new List<(List<PreparedMasterItem> Items, double Width, double Height)>();
        var currentItems = new List<PreparedMasterItem>();
        var currentWidth = 0.0;
        var currentHeight = 0.0;

        foreach (var item in items)
        {
            var nextWidth = currentItems.Count == 0
                ? item.OccupiedWidthMm
                : currentWidth + options.ItemGapMm + item.OccupiedWidthMm;

            if (currentItems.Count > 0 && nextWidth > usableWidth)
            {
                allRows.Add((currentItems, currentWidth, currentHeight));
                currentItems = [item];
                currentWidth = item.OccupiedWidthMm;
                currentHeight = item.OccupiedHeightMm;
            }
            else
            {
                currentItems.Add(item);
                currentWidth = nextWidth;
                if (item.OccupiedHeightMm > currentHeight)
                {
                    currentHeight = item.OccupiedHeightMm;
                }
            }
        }

        if (currentItems.Count > 0)
        {
            allRows.Add((currentItems, currentWidth, currentHeight));
        }

        // 2. 行をページへ上から順に割り付ける (下端の 50mm スケールバー領域を除外)
        var pages = new List<List<LayoutRow>>();
        var currentPageRows = new List<LayoutRow>();
        var cursorTopY = usableTopY;

        foreach (var row in allRows)
        {
            var rowBottomY = cursorTopY - row.Height;
            if (currentPageRows.Count > 0 && rowBottomY < usableBottomY)
            {
                pages.Add(currentPageRows);
                currentPageRows = [];
                cursorTopY = usableTopY;
                rowBottomY = cursorTopY - row.Height;
            }

            currentPageRows.Add(new LayoutRow(row.Items, row.Width, row.Height, cursorTopY));
            cursorTopY = rowBottomY - options.ItemGapMm;
        }

        if (currentPageRows.Count > 0)
        {
            pages.Add(currentPageRows);
        }

        return pages;
    }

    private static List<List<LayoutRow>> LayoutOneItemPerPage(
        IReadOnlyList<PreparedMasterItem> items,
        AirfoilMasterPdfOptions options,
        PageSizeMm pageSize)
    {
        var margin = options.PrintableMarginMm;
        var usableTopY = pageSize.HeightMm - margin;
        var usableBottomY = margin + ScaleBarReservedHeightMm;
        var availableHeight = usableTopY - usableBottomY;

        var pages = new List<List<LayoutRow>>(items.Count);
        foreach (var item in items)
        {
            var rowTopY = availableHeight >= item.OccupiedHeightMm
                ? usableBottomY + (availableHeight + item.OccupiedHeightMm) * 0.5
                : usableTopY;

            pages.Add([new LayoutRow([item], item.OccupiedWidthMm, item.OccupiedHeightMm, rowTopY)]);
        }

        return pages;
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
        var frameTop = frameBottom + options.FrameHeightMm;

        // 1. 総高 (FrameHeightMm + TopBandHeightMm = 51mm) の連続閉外枠を描画 (butt cap による外角欠けを防止)
        page.DrawRect(frameLeft, frameBottom, item.FrameWidthMm, item.TotalHeightMm, strokeWidth);

        // 2. 上端 1mm 帯の下辺 (主枠 50mm 上辺の水平線)
        if (options.TopBandHeightMm > 0.0)
        {
            page.DrawLine(new Point2D(frameLeft, frameTop), new Point2D(frameRight, frameTop), strokeWidth);
        }

        // 3. 前縁・後縁の縦線 (50mm 主枠の上辺〜下辺のみ。上端 1mm 帯には入れない)
        var leX = frameLeft + options.MarginForeAftMm;
        var teX = leX + item.TeOffsetXMm;
        page.DrawLine(new Point2D(leX, frameBottom), new Point2D(leX, frameTop), strokeWidth);
        page.DrawLine(new Point2D(teX, frameBottom), new Point2D(teX, frameTop), strokeWidth);

        // 4. 回転済み翼型輪郭の配置・描画
        var leY = frameBottom + options.FrameHeightMm * 0.5 - item.VerticalAlignmentMidY;
        var placedPoints = new Point2D[item.RotatedPoints.Count];
        for (var i = 0; i < item.RotatedPoints.Count; i++)
        {
            var pt = item.RotatedPoints[i];
            placedPoints[i] = new Point2D(leX + pt.X, leY + pt.Y);
        }

        page.DrawPolyline(placedPoints, closed: true, strokeWidth);

        // 5. ラベル描画
        var labelX = frameLeft + item.Spec.LabelOffsetXMm;
        var labelY = frameBottom - LabelOffsetBelowFrameMm + item.Spec.LabelOffsetYMm;
        page.DrawText(item.Label, labelX, labelY, DefaultLabelFontSizePt);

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
