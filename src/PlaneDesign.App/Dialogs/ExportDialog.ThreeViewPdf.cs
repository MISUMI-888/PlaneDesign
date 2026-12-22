using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PlaneDesign.Core.Pdf;
using SkiaSharp.Views.Desktop;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog
{
    private void BrowseThreeViewPdfButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PromptSavePdfPath(ThreeViewPdfPathTextBox.Text, "三面図 PDF の保存先");
        if (path is not null)
        {
            ThreeViewPdfPathTextBox.Text = path;
        }
    }

    private void ThreeViewOption_Changed(object sender, EventArgs e)
    {
        if (!_isInitialized)
        {
            return;
        }

        ThreeViewScaleDenominatorTextBox.IsEnabled = ThreeViewAutoScaleCheckBox.IsChecked != true;
        RefreshThreeViewPreview();
    }

    private void RefreshThreeViewPreviewButton_Click(object sender, RoutedEventArgs e) =>
        RefreshThreeViewPreview();

    private ThreeViewPdfOptions BuildThreeViewPdfOptions()
    {
        var pageSize = ((ThreeViewPaperComboBox.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "A4L" => VectorPdfWriter.A4Landscape,
            "A3P" => VectorPdfWriter.A3Portrait,
            "A4P" => VectorPdfWriter.A4Portrait,
            _ => VectorPdfWriter.A3Landscape
        };

        double? scaleDenom = ThreeViewAutoScaleCheckBox.IsChecked == true
            ? null
            : ParsePositiveDouble(ThreeViewScaleDenominatorTextBox.Text, "指定縮尺");

        double? sectionX = string.IsNullOrWhiteSpace(ThreeViewSectionXTextBox.Text)
            ? null
            : ParseFiniteDouble(ThreeViewSectionXTextBox.Text, "断面 X");

        return new ThreeViewPdfOptions(
            PageSize: pageSize,
            ScaleDenominator: scaleDenom,
            SectionXMm: sectionX,
            ShowStationsAndHollow: ThreeViewShowAuxCheckBox.IsChecked == true,
            ShowAerodynamicCenter: ThreeViewShowAcCheckBox.IsChecked == true,
            ShowDimensions: ThreeViewShowDimensionsCheckBox.IsChecked == true);
    }

    private void RefreshThreeViewPreview()
    {
        if (!_isInitialized)
        {
            return;
        }

        try
        {
            var options = BuildThreeViewPdfOptions();
            var result = ThreeViewPdfExporter.Build(_project, options);
            var pages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
            _threeViewPreviewPage = pages.FirstOrDefault();
            _threeViewPreviewMessage = null;
            ThreeViewPreviewStatusText.Text = string.Create(
                CultureInfo.InvariantCulture,
                $"1:{result.ScaleDenominatorUsed:0.##} ({result.PageSizeUsed.WidthMm:0}×{result.PageSizeUsed.HeightMm:0} mm) L={result.ModelLengthMm:0.#} B={result.ModelSpanMm:0.#}");
        }
        catch (Exception ex)
        {
            _threeViewPreviewPage = null;
            _threeViewPreviewMessage = ex.Message;
            ThreeViewPreviewStatusText.Text = "プレビュー不可";
        }

        ThreeViewPreviewCanvas.InvalidateVisual();
    }

    private void ThreeViewPreviewCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        DrawExtractedPdfPreview(e.Surface.Canvas, e.Info.Width, e.Info.Height, _threeViewPreviewPage, _threeViewPreviewMessage);
    }

    private void ValidateThreeViewPdf()
    {
        ClearLogs();
        try
        {
            var outputPath = ThreeViewPdfPathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
                return;
            }

            var options = BuildThreeViewPdfOptions();
            var result = ThreeViewPdfExporter.Build(_project, options);
            AddLog($"[OK] 三面図 PDF 検証完了: 縮尺 1:{result.ScaleDenominatorUsed:0.##}, 用紙 {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, L={result.ModelLengthMm:F1}mm / B={result.ModelSpanMm:F1}mm / H={result.ModelHeightMm:F1}mm");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
            RefreshThreeViewPreview();
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 三面図 PDF 検証に失敗しました: {ex.Message}");
        }
    }

    private void ExportThreeViewPdf()
    {
        ClearLogs();
        try
        {
            var outputPath = ThreeViewPdfPathTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputPath))
            {
                AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
                return;
            }

            var options = BuildThreeViewPdfOptions();
            var result = ThreeViewPdfExporter.ExportToFile(outputPath, _project, options);
            AddLog($"[OK] 三面図 PDF を出力しました: {Path.GetFullPath(outputPath)}");
            AddLog($"[INFO] 縮尺: 1:{result.ScaleDenominatorUsed:0.##}, 用紙: {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 三面図 PDF 出力に失敗しました: {ex.Message}");
        }
    }
}
