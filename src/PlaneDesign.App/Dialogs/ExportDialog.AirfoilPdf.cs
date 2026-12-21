using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using SkiaSharp.Views.Desktop;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog
{
    private void AirfoilFrameHeightTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_isInitialized || AirfoilConfirmHeightOverrideCheckBox is null)
        {
            return;
        }

        UpdateAirfoilConfirmHeightState();
        RefreshAirfoilPreview();
    }

    private void UpdateAirfoilConfirmHeightState()
    {
        var isModified = double.TryParse(
                AirfoilFrameHeightTextBox.Text.Trim(),
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out var heightMm)
            && double.IsFinite(heightMm)
            && Math.Abs(heightMm - DefaultAirfoilFrameHeightMm) > 1e-6;

        AirfoilConfirmHeightOverrideCheckBox.IsEnabled = isModified;
        if (!isModified)
        {
            AirfoilConfirmHeightOverrideCheckBox.IsChecked = false;
        }
    }

    private void BrowseAirfoilPdfButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PromptSavePdfPath(AirfoilPdfPathTextBox.Text, "翼型マスター PDF の保存先");
        if (path is not null)
        {
            AirfoilPdfPathTextBox.Text = path;
        }
    }

    private void ValidateAirfoilPdf()
    {
        ClearLogs();
        try
        {
            if (!TryReadAirfoilRequest(out var outputPath, out var specs, out var options))
            {
                return;
            }

            var result = AirfoilMasterPdfExporter.Build(specs, options);
            if (result.OutputStoppedForConfirmation)
            {
                AddLog($"[WARN] 確認が必要: {result.ConfirmationMessage ?? "既定外枠高さ (50 mm) と異なります。"}");
            }
            else
            {
                AddLog($"[OK] 翼型マスター PDF 検証完了: ページ数 {result.PageCount}, 用紙 {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, 配置枠数 {result.Placements.Count}");
            }

            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
            RefreshAirfoilPreview();
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 翼型マスター PDF 検証に失敗しました: {ex.Message}");
        }
    }

    private void ExportAirfoilPdf()
    {
        ClearLogs();
        try
        {
            if (!TryReadAirfoilRequest(out var outputPath, out var specs, out var options))
            {
                return;
            }

            var result = AirfoilMasterPdfExporter.ExportToFile(outputPath, specs, options);

            if (result.OutputStoppedForConfirmation)
            {
                var isHeightOverrideConfirmation =
                    !options.ConfirmHeightOverride
                    && result.ConfirmationMessage?.Contains("ConfirmHeightOverride", StringComparison.Ordinal) == true;

                if (isHeightOverrideConfirmation)
                {
                    var msg = result.ConfirmationMessage ?? "既定の外枠高さ (50 mm) と異なります。このまま出力しますか？";
                    var answer = MessageBox.Show(
                        this,
                        msg,
                        "外枠高さの確認",
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Warning);

                    if (answer != MessageBoxResult.Yes)
                    {
                        AddLog($"[WARN] 確認により出力を中止しました: {msg}");
                        foreach (var warning in result.Warnings)
                        {
                            AddLog($"[WARN] {warning}");
                        }
                        return;
                    }

                    if (Math.Abs(options.FrameHeightMm - DefaultAirfoilFrameHeightMm) > 1e-6)
                    {
                        AirfoilConfirmHeightOverrideCheckBox.IsChecked = true;
                    }

                    var confirmedOptions = options with { ConfirmHeightOverride = true };
                    result = AirfoilMasterPdfExporter.ExportToFile(outputPath, specs, confirmedOptions);
                }
            }

            if (result.OutputStoppedForConfirmation || result.PdfBytes is null)
            {
                var stopMessage = result.ConfirmationMessage ?? "出力条件を満たさないため出力を中止しました。";
                AddLog($"[ERROR] 翼型マスター PDF の出力を中止しました: {stopMessage}");
                foreach (var warning in result.Warnings)
                {
                    AddLog($"[WARN] {warning}");
                }
                return;
            }

            AddLog($"[OK] 翼型マスター PDF を出力しました: {Path.GetFullPath(outputPath)}");
            AddLog($"[INFO] ページ数: {result.PageCount}, 用紙: {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, 配置枠数: {result.Placements.Count}");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 翼型マスター PDF 出力に失敗しました: {ex.Message}");
        }
    }

    private bool TryReadAirfoilRequest(
        out string outputPath,
        out IReadOnlyList<AirfoilMasterSpec> specs,
        out AirfoilMasterPdfOptions options)
    {
        outputPath = string.Empty;
        specs = [];
        options = default!;

        if (!TryValidateAndApplyAirfoilEditor(out var editorError))
        {
            AddLog($"[ERROR] {editorError}");
            return false;
        }

        if (_airfoilSpecs.Count == 0)
        {
            AddLog("[ERROR] 出力する断面が 1 件もありません（先に翼型を生成または読み込んで断面を追加してください）。");
            return false;
        }

        outputPath = AirfoilPdfPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
            return false;
        }

        options = BuildAirfoilPdfOptions(forPreview: false);
        specs = _airfoilSpecs.ToArray();
        return true;
    }

    private AirfoilMasterPdfOptions BuildAirfoilPdfOptions(bool forPreview)
    {
        var pageSize = (AirfoilPaperComboBox.SelectedItem as ComboBoxItem)?.Tag as string == "A4"
            ? VectorPdfWriter.A4Landscape
            : VectorPdfWriter.A3Landscape;
        var frameHeightMm = ParsePositiveDouble(AirfoilFrameHeightTextBox.Text, "外枠高さ");
        var marginMm = ParseNonNegativeDouble(AirfoilMarginTextBox.Text, "前後余白");
        var strokeWidthMm = ParsePositiveDouble(AirfoilLineWidthTextBox.Text, "線の太さ");
        var allowMarginOverride = AirfoilAllowMarginOverrideCheckBox.IsChecked == true;
        var confirmHeightOverride = forPreview || AirfoilConfirmHeightOverrideCheckBox.IsChecked == true;

        return new AirfoilMasterPdfOptions(
            FrameHeightMm: frameHeightMm,
            MarginForeAftMm: marginMm,
            PackMultipleOnPage: AirfoilPackMultipleCheckBox.IsChecked == true,
            StrokeWidthMm: strokeWidthMm,
            ConfirmHeightOverride: confirmHeightOverride,
            PageSize: pageSize,
            AllowMarginOverride: allowMarginOverride,
            IncludeLabels: true,
            IncludeScaleBar: false);
    }

    private void RefreshAirfoilSpecListBox(int selectIndex, bool reloadEditor = true)
    {
        _isUpdatingAirfoilUi = true;
        try
        {
            AirfoilSpecsListBox.ItemsSource = _airfoilSpecs
                .Select((s, idx) => string.Create(
                    CultureInfo.InvariantCulture,
                    $"#{idx + 1} [{s.SectionRoleLabel ?? "-"}] {s.Airfoil.Name} C={s.ChordMm:0.#}mm a={s.EffectiveAngleDeg:0.#}° x{s.Copies}"))
                .ToArray();

            if (_airfoilSpecs.Count > 0)
            {
                var clamped = Math.Clamp(selectIndex, 0, _airfoilSpecs.Count - 1);
                AirfoilSpecsListBox.SelectedIndex = clamped;
                if (reloadEditor)
                {
                    LoadSelectedAirfoilSpecIntoEditor(_airfoilSpecs[clamped]);
                }
            }
            else
            {
                AirfoilSpecsListBox.SelectedIndex = -1;
            }
        }
        finally
        {
            _isUpdatingAirfoilUi = false;
        }
    }

    private void LoadSelectedAirfoilSpecIntoEditor(AirfoilMasterSpec spec)
    {
        AirfoilComboBox.SelectedItem = _project.Airfoils.FirstOrDefault(a => a.Id == spec.Airfoil.Id) ?? spec.Airfoil;
        AirfoilSectionRoleTextBox.Text = spec.SectionRoleLabel ?? string.Empty;
        AirfoilChordTextBox.Text = spec.ChordMm.ToString("0.##", CultureInfo.InvariantCulture);
        AirfoilEffectiveAngleTextBox.Text = spec.EffectiveAngleDeg.ToString("0.##", CultureInfo.InvariantCulture);
        AirfoilCopiesTextBox.Text = spec.Copies.ToString(CultureInfo.InvariantCulture);
        AirfoilCustomLabelTextBox.Text = spec.CustomLabel ?? string.Empty;
    }

    private bool TryValidateAndApplyAirfoilEditor(out string? errorMessage)
    {
        errorMessage = null;
        var idx = AirfoilSpecsListBox.SelectedIndex;
        if (idx < 0 || idx >= _airfoilSpecs.Count)
        {
            return true;
        }

        if (AirfoilComboBox.SelectedItem is not AirfoilData airfoil)
        {
            errorMessage = "選択中断面の翼型を選択してください。";
            return false;
        }

        if (!double.TryParse(AirfoilChordTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var chordMm)
            || !double.IsFinite(chordMm)
            || chordMm <= 0.0)
        {
            errorMessage = "選択中断面の翼弦(mm) は正の有効な数値で入力してください。";
            return false;
        }

        if (!double.TryParse(AirfoilEffectiveAngleTextBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var effAngleDeg)
            || !double.IsFinite(effAngleDeg))
        {
            errorMessage = "選択中断面の実効角(°) は有効な数値で入力してください。";
            return false;
        }

        if (!int.TryParse(AirfoilCopiesTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var copies)
            || copies < 1)
        {
            errorMessage = "選択中断面の部数は 1 以上の整数で入力してください。";
            return false;
        }

        var role = string.IsNullOrWhiteSpace(AirfoilSectionRoleTextBox.Text) ? null : AirfoilSectionRoleTextBox.Text.Trim();
        var customLabel = string.IsNullOrWhiteSpace(AirfoilCustomLabelTextBox.Text) ? null : AirfoilCustomLabelTextBox.Text.Trim();

        _airfoilSpecs[idx] = _airfoilSpecs[idx] with
        {
            Airfoil = airfoil,
            ChordMm = chordMm,
            EffectiveAngleDeg = effAngleDeg,
            Copies = copies,
            SectionRoleLabel = role,
            CustomLabel = customLabel,
            ProjectName = _project.Name
        };
        return true;
    }

    private void LoadAirfoilSpecsFromWingButton_Click(object sender, RoutedEventArgs e)
    {
        if (AirfoilSourceWingComboBox.SelectedItem is not WingPart wing)
        {
            AddLog("[WARN] 読み込み対象の翼パーツがありません。");
            return;
        }

        var loaded = AirfoilMasterPdfExporter.BuildSpecsFromWing(_project, wing, copiesPerSection: 1);
        if (loaded.Count == 0)
        {
            AddLog($"[WARN] 翼パーツ '{wing.Name}' には翼型が割り当てられたセクションがありません（平板のままです）。");
            return;
        }

        _airfoilSpecs.Clear();
        _airfoilSpecs.AddRange(loaded);
        RefreshAirfoilSpecListBox(selectIndex: 0);
        RefreshAirfoilPreview();
    }

    private void AddAirfoilSpecButton_Click(object sender, RoutedEventArgs e)
    {
        var foil = AirfoilComboBox.SelectedItem as AirfoilData ?? _project.Airfoils.FirstOrDefault();
        if (foil is null)
        {
            AddLog("[ERROR] プロジェクト内に翼型がありません。先に翼型を読み込むか生成してください。");
            return;
        }

        _airfoilSpecs.Add(new AirfoilMasterSpec(
            Airfoil: foil,
            ChordMm: 160.0,
            EffectiveAngleDeg: 0.0,
            Copies: 1,
            ProjectName: _project.Name,
            SectionRoleLabel: $"Sec{_airfoilSpecs.Count + 1}"));
        RefreshAirfoilSpecListBox(selectIndex: _airfoilSpecs.Count - 1);
        RefreshAirfoilPreview();
    }

    private void DuplicateAirfoilSpecButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = AirfoilSpecsListBox.SelectedIndex;
        if (idx < 0 || idx >= _airfoilSpecs.Count)
        {
            return;
        }

        if (!TryValidateAndApplyAirfoilEditor(out var editorError))
        {
            AddLog($"[ERROR] {editorError}");
            return;
        }

        _airfoilSpecs.Insert(idx + 1, _airfoilSpecs[idx]);
        RefreshAirfoilSpecListBox(selectIndex: idx + 1);
        RefreshAirfoilPreview();
    }

    private void RemoveAirfoilSpecButton_Click(object sender, RoutedEventArgs e)
    {
        var idx = AirfoilSpecsListBox.SelectedIndex;
        if (idx < 0 || idx >= _airfoilSpecs.Count)
        {
            return;
        }

        _airfoilSpecs.RemoveAt(idx);
        RefreshAirfoilSpecListBox(selectIndex: Math.Min(idx, _airfoilSpecs.Count - 1));
        RefreshAirfoilPreview();
    }

    private void AirfoilSpecsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingAirfoilUi)
        {
            return;
        }

        var idx = AirfoilSpecsListBox.SelectedIndex;
        if (idx < 0 || idx >= _airfoilSpecs.Count)
        {
            return;
        }

        _isUpdatingAirfoilUi = true;
        try
        {
            LoadSelectedAirfoilSpecIntoEditor(_airfoilSpecs[idx]);
        }
        finally
        {
            _isUpdatingAirfoilUi = false;
        }
    }

    private void AirfoilSpecEditor_Changed(object sender, EventArgs e)
    {
        if (_isUpdatingAirfoilUi || !_isInitialized)
        {
            return;
        }

        var idx = AirfoilSpecsListBox.SelectedIndex;
        if (idx < 0 || idx >= _airfoilSpecs.Count)
        {
            return;
        }

        if (!TryValidateAndApplyAirfoilEditor(out var editorError))
        {
            _airfoilPreviewPages = [];
            _airfoilPreviewPageIndex = 0;
            _airfoilPreviewMessage = $"入力エラー: {editorError}";
            UpdateAirfoilPreviewStatus();
            AirfoilPreviewCanvas.InvalidateVisual();
            return;
        }

        RefreshAirfoilSpecListBox(selectIndex: idx, reloadEditor: false);
        RefreshAirfoilPreview();
    }

    private void AirfoilLayoutOption_Changed(object sender, EventArgs e)
    {
        if (!_isInitialized)
        {
            return;
        }

        RefreshAirfoilPreview();
    }

    private void AirfoilAllowMarginOverrideCheckBox_Click(object sender, RoutedEventArgs e)
    {
        var unlocked = AirfoilAllowMarginOverrideCheckBox.IsChecked == true;
        AirfoilMarginTextBox.IsEnabled = unlocked;
        if (!unlocked)
        {
            AirfoilMarginTextBox.Text = "20.0";
        }
        RefreshAirfoilPreview();
    }

    private void AirfoilFitHeightButton_Click(object sender, RoutedEventArgs e)
    {
        if (_airfoilSpecs.Count == 0)
        {
            return;
        }

        try
        {
            if (!TryValidateAndApplyAirfoilEditor(out var editorError))
            {
                AddLog($"[ERROR] {editorError}");
                return;
            }

            var stroke = ParsePositiveDouble(AirfoilLineWidthTextBox.Text, "線の太さ");
            var recommended = AirfoilMasterPdfExporter.ComputeRecommendedFrameHeightMm(_airfoilSpecs, stroke);
            AirfoilFrameHeightTextBox.Text = recommended.ToString("0.0", CultureInfo.InvariantCulture);
            if (Math.Abs(recommended - DefaultAirfoilFrameHeightMm) > 1e-6)
            {
                AirfoilConfirmHeightOverrideCheckBox.IsEnabled = true;
                AirfoilConfirmHeightOverrideCheckBox.IsChecked = true;
            }
            RefreshAirfoilPreview();
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 推奨高さの算出に失敗しました: {ex.Message}");
        }
    }

    private void AirfoilPrevPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_airfoilPreviewPageIndex > 0)
        {
            _airfoilPreviewPageIndex--;
            UpdateAirfoilPreviewStatus();
            AirfoilPreviewCanvas.InvalidateVisual();
        }
    }

    private void AirfoilNextPageButton_Click(object sender, RoutedEventArgs e)
    {
        if (_airfoilPreviewPageIndex + 1 < _airfoilPreviewPages.Count)
        {
            _airfoilPreviewPageIndex++;
            UpdateAirfoilPreviewStatus();
            AirfoilPreviewCanvas.InvalidateVisual();
        }
    }

    private void RefreshAirfoilPreviewButton_Click(object sender, RoutedEventArgs e) =>
        RefreshAirfoilPreview();

    private void RefreshAirfoilPreview()
    {
        if (!_isInitialized)
        {
            return;
        }

        if (_airfoilSpecs.Count == 0)
        {
            _airfoilPreviewPages = [];
            _airfoilPreviewPageIndex = 0;
            _airfoilPreviewMessage = "断面を追加するか翼パーツから読み込んでください";
            UpdateAirfoilPreviewStatus();
            AirfoilPreviewCanvas.InvalidateVisual();
            return;
        }

        try
        {
            if (!TryValidateAndApplyAirfoilEditor(out var editorError))
            {
                _airfoilPreviewPages = [];
                _airfoilPreviewPageIndex = 0;
                _airfoilPreviewMessage = $"入力エラー: {editorError}";
                UpdateAirfoilPreviewStatus();
                AirfoilPreviewCanvas.InvalidateVisual();
                return;
            }

            var options = BuildAirfoilPdfOptions(forPreview: true);
            var result = AirfoilMasterPdfExporter.Build(_airfoilSpecs, options);
            if (result.OutputStoppedForConfirmation || result.PdfBytes is null)
            {
                _airfoilPreviewPages = [];
                _airfoilPreviewPageIndex = 0;
                _airfoilPreviewMessage = result.ConfirmationMessage ?? "プレビュー生成を停止しました";
            }
            else
            {
                _airfoilPreviewPages = PdfStreamCoordinateExtractor.Extract(result.PdfBytes);
                _airfoilPreviewPageIndex = Math.Clamp(_airfoilPreviewPageIndex, 0, Math.Max(0, _airfoilPreviewPages.Count - 1));
                _airfoilPreviewMessage = null;
            }
        }
        catch (Exception ex)
        {
            _airfoilPreviewPages = [];
            _airfoilPreviewPageIndex = 0;
            _airfoilPreviewMessage = $"入力エラー: {ex.Message}";
        }

        UpdateAirfoilPreviewStatus();
        AirfoilPreviewCanvas.InvalidateVisual();
    }

    private void UpdateAirfoilPreviewStatus()
    {
        var total = _airfoilPreviewPages.Count;
        if (total == 0)
        {
            AirfoilPreviewStatusText.Text = "ページ 0 / 0";
            AirfoilPrevPageButton.IsEnabled = false;
            AirfoilNextPageButton.IsEnabled = false;
            return;
        }

        var page = _airfoilPreviewPages[_airfoilPreviewPageIndex];
        AirfoilPreviewStatusText.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"ページ {_airfoilPreviewPageIndex + 1} / {total} ({page.WidthMm:0}×{page.HeightMm:0} mm・1:1)");
        AirfoilPrevPageButton.IsEnabled = _airfoilPreviewPageIndex > 0;
        AirfoilNextPageButton.IsEnabled = _airfoilPreviewPageIndex + 1 < total;
    }

    private void AirfoilPreviewCanvas_PaintSurface(object? sender, SKPaintSurfaceEventArgs e)
    {
        var page = _airfoilPreviewPages.Count > 0 && _airfoilPreviewPageIndex < _airfoilPreviewPages.Count
            ? _airfoilPreviewPages[_airfoilPreviewPageIndex]
            : null;
        DrawExtractedPdfPreview(e.Surface.Canvas, e.Info.Width, e.Info.Height, page, _airfoilPreviewMessage);
    }
}
