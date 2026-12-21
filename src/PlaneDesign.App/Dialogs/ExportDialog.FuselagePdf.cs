using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Sections;
using SkiaSharp.Views.Desktop;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog
{
    private void FuselagePartComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadStationsFromSelectedFuselage();
        LoadFuselageWingFilletDefaults();
        RefreshFuselagePreview();
    }

    private void FuselageWingFilletOption_Changed(object sender, EventArgs e)
    {
        if (!_isInitialized || _isUpdatingFuselageFilletUi)
        {
            return;
        }

        var useBatch = FuselageUseWingFilletBatchCheckBox.IsChecked == true;
        FuselageWingFilletOptionsGrid.IsEnabled = useBatch;
        FuselageXPositionsTextBox.IsEnabled = !useBatch;

        if (ReferenceEquals(sender, FuselageFilletWingComboBox))
        {
            LoadFuselageWingFilletDefaults();
        }

        RefreshFuselagePreview();
    }

    private void LoadFuselageWingFilletDefaults()
    {
        _isUpdatingFuselageFilletUi = true;
        try
        {
            var fuselage = FuselagePartComboBox.SelectedItem as FuselagePart;
            var wing = FuselageFilletWingComboBox.SelectedItem as WingPart;

            var blockCount = wing?.WingFillet?.BlockCount ?? 1;
            FuselageFilletBlockCountTextBox.Text = Math.Max(1, blockCount).ToString(CultureInfo.InvariantCulture);

            if (fuselage is not null)
            {
                var (xStart, xEnd) = ResolveDefaultFilletXRange(fuselage, wing);
                FuselageFilletXStartTextBox.Text = xStart.ToString("F1", CultureInfo.InvariantCulture);
                FuselageFilletXEndTextBox.Text = xEnd.ToString("F1", CultureInfo.InvariantCulture);
            }
            else
            {
                FuselageFilletXStartTextBox.Text = string.Empty;
                FuselageFilletXEndTextBox.Text = string.Empty;
            }
        }
        finally
        {
            _isUpdatingFuselageFilletUi = false;
        }
    }

    private static (double XStartMm, double XEndMm) ResolveDefaultFilletXRange(FuselagePart fuselage, WingPart? wing)
    {
        var fuseMinX = 0.0;
        var fuseMaxX = 100.0;
        if (fuselage.Stations.Count >= 2)
        {
            fuseMinX = fuselage.Stations[0].XMm;
            fuseMaxX = fuselage.Stations[^1].XMm;
        }
        else if (fuselage.WidthProfile.Count >= 2)
        {
            fuseMinX = fuselage.WidthProfile.Min(static p => p.X);
            fuseMaxX = fuselage.WidthProfile.Max(static p => p.X);
        }

        if (wing is { Sections.Count: > 0 })
        {
            var root = wing.Sections[0];
            var wingStartLocal = (wing.Origin.X + root.XOffsetMm) - fuselage.Origin.X;
            var wingEndLocal = wingStartLocal + root.ChordMm;
            var clampedStart = Math.Max(fuseMinX, wingStartLocal);
            var clampedEnd = Math.Min(fuseMaxX, wingEndLocal);
            if (clampedEnd > clampedStart)
            {
                return (clampedStart, clampedEnd);
            }
        }

        return fuseMaxX > fuseMinX ? (fuseMinX, fuseMaxX) : (fuseMinX, fuseMinX + 100.0);
    }

    private static double ResolveFuselageWallThicknessForRange(FuselagePart fuselage, double xStartMm, double xEndMm)
    {
        var overlapping = fuselage.HollowZones
            .FirstOrDefault(z => z.XEndMm >= xStartMm && z.XStartMm <= xEndMm);
        return overlapping?.WallThicknessMm ?? 0.0;
    }

    private void LoadFuselageStationsButton_Click(object sender, RoutedEventArgs e)
    {
        LoadStationsFromSelectedFuselage();
        RefreshFuselagePreview();
    }

    private void LoadStationsFromSelectedFuselage()
    {
        if (FuselagePartComboBox.SelectedItem is FuselagePart fuselage && fuselage.Stations.Count > 0)
        {
            FuselageXPositionsTextBox.Text = string.Join(
                ", ",
                fuselage.Stations.Select(static s => s.XMm.ToString("F1", CultureInfo.InvariantCulture)));
        }
    }

    private void BrowseFuselagePdfButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PromptSavePdfPath(FuselagePdfPathTextBox.Text, "胴体マスター PDF の保存先");
        if (path is not null)
        {
            FuselagePdfPathTextBox.Text = path;
        }
    }

    private FuselageMasterPdfResult? BuildFuselagePdfResult(
        FuselagePart fuselage,
        FuselageMasterPdfOptions options,
        out string? errorMessage,
        out string? infoNote)
    {
        errorMessage = null;
        infoNote = null;

        if (FuselageUseWingFilletBatchCheckBox.IsChecked == true)
        {
            if (FuselageFilletWingComboBox.SelectedItem is not WingPart wing)
            {
                errorMessage = "ウィングフィレット対象の翼パーツを選択してください。";
                return null;
            }

            var blockCount = ParsePositiveInt(FuselageFilletBlockCountTextBox.Text, "ブロック数");
            var xStart = ParseFiniteDouble(FuselageFilletXStartTextBox.Text, "開始 X");
            var xEnd = ParseFiniteDouble(FuselageFilletXEndTextBox.Text, "終了 X");
            if (xEnd <= xStart)
            {
                errorMessage = "終了 X は開始 X より大きい値にしてください。";
                return null;
            }

            var wallThicknessMm = string.IsNullOrWhiteSpace(FuselageFilletWallThicknessTextBox.Text)
                ? ResolveFuselageWallThicknessForRange(fuselage, xStart, xEnd)
                : ParseNonNegativeDouble(FuselageFilletWallThicknessTextBox.Text, "肉厚");

            var batch = WingFilletEngine.GenerateMultiBlockMasters(
                fuselage,
                wing,
                _project.Airfoils,
                blockCount,
                xStart,
                xEnd);

            if (wing.WingFillet is not { Enabled: true })
            {
                infoNote = $"翼パーツ '{wing.Name}' の WingFillet が無効のため、フィレット半径 0 mm として複数ブロック連番出力します。";
            }

            return FuselageMasterPdfExporter.BuildFromWingFilletBatch(
                batch,
                fuselage.FilletConfig,
                wallThicknessMm,
                options);
        }

        var xPositions = ParseNumberList(FuselageXPositionsTextBox.Text, "X 座標列");
        if (xPositions.Count == 0)
        {
            errorMessage = "少なくとも 1 つの X 座標を指定してください。";
            return null;
        }

        return FuselageMasterPdfExporter.BuildFromFuselageStations(fuselage, xPositions, options);
    }

    private void ValidateFuselagePdf()
    {
        ClearLogs();
        try
        {
            if (FuselagePartComboBox.SelectedItem is not FuselagePart fuselage)
            {
                AddLog("[ERROR] 出力対象の胴体パーツがありません。");
                return;
            }

            var outputPath = FuselagePdfPathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
                return;
            }

            var options = BuildFuselagePdfOptions();
            var result = BuildFuselagePdfResult(fuselage, options, out var errorMessage, out var infoNote);
            if (result is null)
            {
                AddLog($"[ERROR] {errorMessage}");
                return;
            }

            if (infoNote is not null)
            {
                AddLog($"[WARN] {infoNote}");
            }

            AddLog($"[OK] 胴体マスター PDF 検証完了: ページ数 {result.PageCount}, 用紙 {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, 配置数 {result.Placements.Count}");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
            RefreshFuselagePreview();
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 胴体マスター PDF 検証に失敗しました: {ex.Message}");
        }
    }

    private void ExportFuselagePdf()
    {
        ClearLogs();
        try
        {
            if (FuselagePartComboBox.SelectedItem is not FuselagePart fuselage)
            {
                AddLog("[ERROR] 出力対象の胴体パーツがありません。");
                return;
            }

            var outputPath = FuselagePdfPathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
                return;
            }

            var options = BuildFuselagePdfOptions();
            var result = BuildFuselagePdfResult(fuselage, options, out var errorMessage, out var infoNote);
            if (result is null)
            {
                AddLog($"[ERROR] {errorMessage}");
                return;
            }

            if (infoNote is not null)
            {
                AddLog($"[WARN] {infoNote}");
            }

            VectorPdfWriter.WriteFileAtomically(outputPath, result.PdfBytes);

            AddLog($"[OK] 胴体マスター PDF を出力しました: {Path.GetFullPath(outputPath)}");
            AddLog($"[INFO] ページ数: {result.PageCount}, 用紙: {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, 配置数: {result.Placements.Count}");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 胴体マスター PDF 出力に失敗しました: {ex.Message}");
        }
    }

    private FuselageMasterPdfOptions BuildFuselagePdfOptions()
    {
        var oversizeMode = GetSelectedFuselageOversizeMode();
        return new FuselageMasterPdfOptions(
            HalfSection: FuselageHalfSectionCheckBox.IsChecked == true,
            LeftHalf: FuselageLeftHalfRadio.IsChecked == true,
            OversizeMode: oversizeMode);
    }

    private void FuselageOption_Changed(object sender, EventArgs e)
    {
        if (!_isInitialized)
        {
            return;
        }

        RefreshFuselagePreview();
    }

    private void FuselagePrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fuselagePreviewPageIndex > 0)
        {
            _fuselagePreviewPageIndex--;
            UpdateFuselagePreviewStatus();
            FuselagePreviewCanvas.InvalidateVisual();
        }
    }

    private void FuselageNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_fuselagePreviewPageIndex + 1 < _fuselagePreviewPages.Count)
        {
            _fuselagePreviewPageIndex++;
            UpdateFuselagePreviewStatus();
            FuselagePreviewCanvas.InvalidateVisual();
        }
    }

    private void RefreshFuselagePreviewButton_Click(object sender, RoutedEventArgs e) =>
        RefreshFuselagePreview();

    private void RefreshFuselagePreview()
    {
        if (!_isInitialized)
        {
            return;
        }

        if (FuselagePartComboBox.SelectedItem is not FuselagePart fuselage)
        {
            _fuselagePreviewPages = [];
            _fuselagePreviewPageIndex = 0;
            _fuselagePreviewMessage = "出力対象の胴体パーツがありません";
            UpdateFuselagePreviewStatus();
            FuselagePreviewCanvas.InvalidateVisual();
            return;
        }

        try
        {
            var options = BuildFuselagePdfOptions();
            var result = BuildFuselagePdfResult(fuselage, options, out var errorMessage, out _);
            if (result is null)
            {
                _fuselagePreviewPages = [];
                _fuselagePreviewPageIndex = 0;
                _fuselagePreviewMessage = errorMessage;
            }
            else
            {
                _fuselagePreviewPages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
                _fuselagePreviewPageIndex = Math.Clamp(_fuselagePreviewPageIndex, 0, Math.Max(0, _fuselagePreviewPages.Count - 1));
                _fuselagePreviewMessage = null;
            }
        }
        catch (Exception ex)
        {
            _fuselagePreviewPages = [];
            _fuselagePreviewPageIndex = 0;
            _fuselagePreviewMessage = $"プレビュー不可: {ex.Message}";
        }

        UpdateFuselagePreviewStatus();
        FuselagePreviewCanvas.InvalidateVisual();
    }

    private void UpdateFuselagePreviewStatus()
    {
        var total = _fuselagePreviewPages.Count;
        if (total == 0)
        {
            FuselagePreviewStatusText.Text = "ページ 0 / 0";
            FuselagePrevPageButton.IsEnabled = false;
            FuselageNextPageButton.IsEnabled = false;
            return;
        }

        var page = _fuselagePreviewPages[_fuselagePreviewPageIndex];
        FuselagePreviewStatusText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"ページ {_fuselagePreviewPageIndex + 1} / {total} ({page.WidthMm:0}×{page.HeightMm:0} mm・1:1)");
        FuselagePrevPageButton.IsEnabled = _fuselagePreviewPageIndex > 0;
        FuselageNextPageButton.IsEnabled = _fuselagePreviewPageIndex + 1 < total;
    }

    private void FuselagePreviewCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var page = _fuselagePreviewPages.Count > 0 && _fuselagePreviewPageIndex < _fuselagePreviewPages.Count
            ? _fuselagePreviewPages[_fuselagePreviewPageIndex]
            : null;
        DrawExtractedPdfPreview(e.Surface.Canvas, e.Info.Width, e.Info.Height, page, _fuselagePreviewMessage);
    }

    private FuselageOversizeMode GetSelectedFuselageOversizeMode()
    {
        if (FuselageOversizeModeComboBox.SelectedItem is ComboBoxItem item && item.Tag is string tag)
        {
            return tag switch
            {
                "SwitchToA3" => FuselageOversizeMode.SwitchToA3,
                "SplitPages" => FuselageOversizeMode.SplitPages,
                "Error" => FuselageOversizeMode.Error,
                _ => FuselageOversizeMode.SwitchToA3
            };
        }

        return FuselageOversizeMode.SwitchToA3;
    }
}
