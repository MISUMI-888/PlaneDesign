using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Pdf;
using PlaneDesign.Core.Weight;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog : Window
{
    private const double DefaultFallbackMassKg = 0.2;
    private const double DefaultFallbackCruiseSpeedMs = 4.5;
    private const double DefaultAirfoilFrameHeightMm = 50.0;

    private readonly PlaneProject _project;
    private readonly string _defaultDirectory;

    public ExportDialog(PlaneProject project, string? currentFilePath = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        _project = project;

        InitializeComponent();

        _defaultDirectory = SafeResolveDirectory(currentFilePath);

        InitializeDefaults();
    }

    private void InitializeDefaults()
    {
        var fuselages = _project.Parts.OfType<FuselagePart>().ToArray();
        FuselagePartComboBox.ItemsSource = fuselages;
        if (fuselages.Length > 0)
        {
            FuselagePartComboBox.SelectedIndex = 0;
            LoadStationsFromSelectedFuselage();
        }

        var safeProjectName = SanitizeFileStem(_project.Name);
        FuselagePdfPathTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_fuselage_master.pdf");
        AirfoilPdfPathTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_airfoil_master.pdf");
        Xflr5OutputDirTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_xflr5");
        Flow5OutputDirTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_flow5");

        AirfoilComboBox.ItemsSource = _project.Airfoils;
        if (_project.Airfoils.Count > 0)
        {
            AirfoilComboBox.SelectedIndex = 0;
        }

        var mainWing = _project.Parts
            .OfType<WingPart>()
            .FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing);
        if (mainWing is not null && mainWing.Sections.Count > 0)
        {
            var root = mainWing.Sections[0];
            AirfoilChordTextBox.Text = root.ChordMm.ToString("F1", CultureInfo.InvariantCulture);
            AirfoilEffectiveAngleTextBox.Text = root.EffectiveAngleDeg.ToString("F2", CultureInfo.InvariantCulture);
            if (root.AirfoilId.HasValue)
            {
                var matched = _project.Airfoils.FirstOrDefault(a => a.Id == root.AirfoilId.Value);
                if (matched is not null)
                {
                    AirfoilComboBox.SelectedItem = matched;
                }
            }
        }

        UpdateAirfoilConfirmHeightState();

        double massKg = DefaultFallbackMassKg;
        try
        {
            var weight = WeightAndInertiaCalculator.Calculate(_project);
            if (weight.Si.TotalMassKg > 0.0 && double.IsFinite(weight.Si.TotalMassKg))
            {
                massKg = weight.Si.TotalMassKg;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ArithmeticException)
        {
            AddLog($"[WARN] 重量計算の初期評価に失敗したため既定質量 ({DefaultFallbackMassKg:F3} kg) を使用します: {ex.Message}");
        }

        var cruiseSpeedMs = ResolveDefaultCruiseSpeedMs(massKg);

        Xflr5MassKgTextBox.Text = massKg.ToString("F4", CultureInfo.InvariantCulture);
        Xflr5CruiseSpeedTextBox.Text = cruiseSpeedMs.ToString("F2", CultureInfo.InvariantCulture);
        Flow5MassKgTextBox.Text = massKg.ToString("F4", CultureInfo.InvariantCulture);
        Flow5CruiseSpeedTextBox.Text = cruiseSpeedMs.ToString("F2", CultureInfo.InvariantCulture);

        if (_project.PolarReynolds is { Count: > 0 })
        {
            Flow5PolarReTextBox.Text = string.Join(
                ", ",
                _project.PolarReynolds.Select(static r => r.ToString("0.##", CultureInfo.InvariantCulture)));
        }

        AddLog($"[INFO] プロジェクト '{_project.Name}' (rev {_project.Revision}) を出力対象として読込済。");
    }

    private double ResolveDefaultCruiseSpeedMs(double massKg)
    {
        if (_project.AeroSettings.AssumedSpeedOverrideMs.HasValue)
        {
            return _project.AeroSettings.AssumedSpeedOverrideMs.Value;
        }

        try
        {
            var mapping = _project.AeroEdgeMapping;
            var aero = AerodynamicsCalculator.CalculateFromProject(
                _project,
                new ProjectAeroOptions(
                    MainWingPartId: mapping?.MainWingId,
                    HTailPartId: mapping?.HTailId,
                    VTailPartId: mapping?.VTailId,
                    FuselagePartId: mapping?.FuselageId,
                    AircraftMassKg: massKg,
                    HTailMomentArmOverrideMm: mapping?.HTailMomentArmOverrideMm,
                    VTailMomentArmOverrideMm: mapping?.VTailMomentArmOverrideMm));
            if (double.IsFinite(aero.Exact.CruiseSpeedMs) && aero.Exact.CruiseSpeedMs > 0.0)
            {
                return aero.Exact.CruiseSpeedMs;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // Fallback below
        }

        return DefaultFallbackCruiseSpeedMs;
    }

    private void FuselagePartComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        LoadStationsFromSelectedFuselage();
    }

    private void LoadFuselageStationsButton_Click(object sender, RoutedEventArgs e)
    {
        LoadStationsFromSelectedFuselage();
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

    private void AirfoilFrameHeightTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded && AirfoilConfirmHeightOverrideCheckBox is null)
        {
            return;
        }

        UpdateAirfoilConfirmHeightState();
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

    private void BrowseFuselagePdfButton_Click(object sender, RoutedEventArgs e)
    {
        var path = PromptSavePdfPath(FuselagePdfPathTextBox.Text, "胴体マスター PDF の保存先");
        if (path is not null)
        {
            FuselagePdfPathTextBox.Text = path;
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

    private void BrowseXflr5DirButton_Click(object sender, RoutedEventArgs e)
    {
        var dir = PromptFolderPath(Xflr5OutputDirTextBox.Text, "XFLR5 パッケージ出力先フォルダ");
        if (dir is not null)
        {
            Xflr5OutputDirTextBox.Text = dir;
        }
    }

    private void BrowseFlow5DirButton_Click(object sender, RoutedEventArgs e)
    {
        var dir = PromptFolderPath(Flow5OutputDirTextBox.Text, "flow5 出力先フォルダ");
        if (dir is not null)
        {
            Flow5OutputDirTextBox.Text = dir;
        }
    }

    private void ValidateButton_Click(object sender, RoutedEventArgs e)
    {
        switch (ExportTabControl.SelectedIndex)
        {
            case 0:
                ValidateFuselagePdf();
                break;
            case 1:
                ValidateAirfoilPdf();
                break;
            case 2:
                ValidateXflr5();
                break;
            case 3:
                ValidateFlow5();
                break;
            default:
                AddLog("[ERROR] 未知のタブが選択されています。");
                break;
        }
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        switch (ExportTabControl.SelectedIndex)
        {
            case 0:
                ExportFuselagePdf();
                break;
            case 1:
                ExportAirfoilPdf();
                break;
            case 2:
                ExportXflr5();
                break;
            case 3:
                ExportFlow5();
                break;
            default:
                AddLog("[ERROR] 未知のタブが選択されています。");
                break;
        }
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

            var xPositions = ParseNumberList(FuselageXPositionsTextBox.Text, "X 座標列");
            if (xPositions.Count == 0)
            {
                AddLog("[ERROR] 少なくとも 1 つの X 座標を指定してください。");
                return;
            }

            var options = BuildFuselagePdfOptions();
            var result = FuselageMasterPdfExporter.BuildFromFuselageStations(fuselage, xPositions, options);

            AddLog($"[OK] 胴体マスター PDF 検証完了: ページ数 {result.PageCount}, 用紙 {result.PageSizeUsed.WidthMm:F0}x{result.PageSizeUsed.HeightMm:F0} mm, 配置数 {result.Placements.Count}");
            foreach (var warning in result.Warnings)
            {
                AddLog($"[WARN] {warning}");
            }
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

            var xPositions = ParseNumberList(FuselageXPositionsTextBox.Text, "X 座標列");
            if (xPositions.Count == 0)
            {
                AddLog("[ERROR] 少なくとも 1 つの X 座標を指定してください。");
                return;
            }

            var options = BuildFuselagePdfOptions();
            var result = FuselageMasterPdfExporter.BuildFromFuselageStations(fuselage, xPositions, options);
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

    private void ValidateAirfoilPdf()
    {
        ClearLogs();
        try
        {
            if (!TryReadAirfoilRequest(out var outputPath, out var spec, out var options))
            {
                return;
            }

            var result = AirfoilMasterPdfExporter.Build([spec], options);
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
            if (!TryReadAirfoilRequest(out var outputPath, out var spec, out var options))
            {
                return;
            }

            var result = AirfoilMasterPdfExporter.ExportToFile(outputPath, [spec], options);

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
                    result = AirfoilMasterPdfExporter.ExportToFile(outputPath, [spec], confirmedOptions);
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
        out AirfoilMasterSpec spec,
        out AirfoilMasterPdfOptions options)
    {
        outputPath = string.Empty;
        spec = default!;
        options = default!;

        if (AirfoilComboBox.SelectedItem is not AirfoilData airfoil)
        {
            AddLog("[ERROR] 出力する翼型を選択してください（先に翼型を生成またはインポートしてください）。");
            return false;
        }

        outputPath = AirfoilPdfPathTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            AddLog("[ERROR] 出力 PDF ファイルパスを指定してください。");
            return false;
        }

        var chordMm = ParsePositiveDouble(AirfoilChordTextBox.Text, "翼弦長");
        var effectiveAngleDeg = ParseFiniteDouble(AirfoilEffectiveAngleTextBox.Text, "実効角");
        var copies = ParsePositiveInt(AirfoilCopiesTextBox.Text, "部数");
        var frameHeightMm = ParsePositiveDouble(AirfoilFrameHeightTextBox.Text, "外枠高さ");

        var customLabel = string.IsNullOrWhiteSpace(AirfoilCustomLabelTextBox.Text)
            ? null
            : AirfoilCustomLabelTextBox.Text.Trim();

        spec = new AirfoilMasterSpec(
            Airfoil: airfoil,
            ChordMm: chordMm,
            EffectiveAngleDeg: effectiveAngleDeg,
            Copies: copies,
            CustomLabel: customLabel);

        options = new AirfoilMasterPdfOptions(
            FrameHeightMm: frameHeightMm,
            PackMultipleOnPage: AirfoilPackMultipleCheckBox.IsChecked == true,
            ConfirmHeightOverride: AirfoilConfirmHeightOverrideCheckBox.IsChecked == true);

        return true;
    }

    private void ValidateXflr5()
    {
        ClearLogs();
        try
        {
            var outputDir = Xflr5OutputDirTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                AddLog("[ERROR] 出力先フォルダを指定してください。");
                return;
            }

            RunAndLogPreflight(outputDir, _project.PolarReynolds);
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 事前検証に失敗しました: {ex.Message}");
        }
    }

    private void ExportXflr5()
    {
        ClearLogs();
        try
        {
            var outputDir = Xflr5OutputDirTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                AddLog("[ERROR] 出力先フォルダを指定してください。");
                return;
            }

            var preflight = RunAndLogPreflight(outputDir, _project.PolarReynolds);
            if (!preflight.CanExport)
            {
                AddLog("[ERROR] 事前検証でエラーが検出されたため XFLR5 出力を中止しました。");
                return;
            }

            var cruiseSpeedMs = ParsePositiveDouble(Xflr5CruiseSpeedTextBox.Text, "巡航速度");
            var massKg = ParsePositiveDouble(Xflr5MassKgTextBox.Text, "全備質量");
            var includeBody = Xflr5IncludeBodyCheckBox.IsChecked == true;
            var useComputedInertia = Xflr5UseInertiaCheckBox.IsChecked == true;

            var atmosphere = AtmosphereModel.Compute(_project.AeroSettings);
            var weight = WeightAndInertiaCalculator.Calculate(_project);

            double[] cogM = [weight.Si.CgXM, weight.Si.CgYM, weight.Si.CgZM];
            double[]? inertiaKgM2 = useComputedInertia
                ? [weight.Si.IxxKgM2, weight.Si.IyyKgM2, weight.Si.IzzKgM2, weight.Si.IxzKgM2]
                : null;

            var options = new Xflr5ExportOptions(
                IncludeBody: includeBody,
                DensityKgM3: atmosphere.DensityKgM3,
                ViscosityM2S: atmosphere.KinematicViscosityM2S,
                CruiseSpeedMs: cruiseSpeedMs,
                TotalMassKg: massKg,
                CogM: cogM,
                InertiaKgM2: inertiaKgM2);

            var result = Xflr5Exporter.ExportPackage(_project, outputDir, options);

            AddLog($"[OK] XFLR5 パッケージを出力しました: {result.PlaneXmlPath}");
            AddLog($"[INFO] Polar XML: {result.PolarXmlPaths.Count} 件, 翼型 .dat: {result.AirfoilDatPaths.Count} 件");
            foreach (var w in weight.Warnings.Concat(result.Warnings).Distinct(StringComparer.Ordinal))
            {
                AddLog($"[WARN] {w}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] XFLR5 出力に失敗しました: {ex.Message}");
        }
    }

    private void ValidateFlow5()
    {
        ClearLogs();
        try
        {
            var outputDir = Flow5OutputDirTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                AddLog("[ERROR] 出力先フォルダを指定してください。");
                return;
            }

            var polarRe = ParseOptionalPositiveNumberList(Flow5PolarReTextBox.Text, "Re 数列");
            RunAndLogPreflight(outputDir, polarRe);
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] 事前検証に失敗しました: {ex.Message}");
        }
    }

    private void ExportFlow5()
    {
        ClearLogs();
        try
        {
            var outputDir = Flow5OutputDirTextBox.Text.Trim();
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                AddLog("[ERROR] 出力先フォルダを指定してください。");
                return;
            }

            var polarRe = ParseOptionalPositiveNumberList(Flow5PolarReTextBox.Text, "Re 数列");
            var preflight = RunAndLogPreflight(outputDir, polarRe);
            if (!preflight.CanExport)
            {
                AddLog("[ERROR] 事前検証でエラーが検出されたため flow5 出力を中止しました。");
                return;
            }

            var cruiseSpeedMs = ParsePositiveDouble(Flow5CruiseSpeedTextBox.Text, "巡航速度");
            var massKg = ParsePositiveDouble(Flow5MassKgTextBox.Text, "全備質量");
            var nCrit = ParsePositiveDouble(Flow5NCritTextBox.Text, "Ncrit");

            var atmosphere = AtmosphereModel.Compute(_project.AeroSettings);
            var weight = WeightAndInertiaCalculator.Calculate(_project);

            var options = new Flow5ExportOptions(
                DensityKgM3: atmosphere.DensityKgM3,
                ViscosityM2S: atmosphere.KinematicViscosityM2S,
                CruiseSpeedMs: cruiseSpeedMs,
                TotalMassKg: massKg,
                CogM: [weight.Si.CgXM, weight.Si.CgYM, weight.Si.CgZM],
                PolarReynolds: polarRe,
                NCrit: nCrit);

            var result = Flow5Exporter.ExportDesign(_project, outputDir, options);

            AddLog($"[OK] flow5 design.yaml を出力しました: {result.DesignYamlPath}");
            AddLog($"[INFO] 翼型 .dat: {result.AirfoilDatPaths.Count} 件");
            foreach (var w in weight.Warnings.Concat(result.Warnings).Distinct(StringComparer.Ordinal))
            {
                AddLog($"[WARN] {w}");
            }
        }
        catch (Exception ex)
        {
            AddLog($"[ERROR] flow5 出力に失敗しました: {ex.Message}");
        }
    }

    private PreflightResult RunAndLogPreflight(string outputDir, IReadOnlyList<double>? polarRe)
    {
        var preflight = AeroPreflightChecker.Check(_project, outputDir, polarRe);
        if (preflight.Issues.Count == 0)
        {
            AddLog("[OK] 事前検証: 問題なし。");
            return preflight;
        }

        foreach (var issue in preflight.Issues)
        {
            var tag = issue.Severity == PreflightSeverity.Error ? "ERROR" : "WARN";
            AddLog($"[{tag}] ({issue.Code}) {issue.Message}");
        }

        return preflight;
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

    private string? PromptSavePdfPath(string currentPath, string title)
    {
        var dialog = new SaveFileDialog
        {
            Title = title,
            Filter = "PDF ファイル (*.pdf)|*.pdf",
            DefaultExt = ".pdf",
            AddExtension = true
        };

        if (!string.IsNullOrWhiteSpace(currentPath))
        {
            try
            {
                var fullPath = Path.GetFullPath(currentPath);
                dialog.InitialDirectory = Path.GetDirectoryName(fullPath) ?? string.Empty;
                dialog.FileName = Path.GetFileName(fullPath);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Keep default dialog directory if user-entered path is malformed
            }
        }

        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? PromptFolderPath(string currentDir, string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title
        };

        if (!string.IsNullOrWhiteSpace(currentDir))
        {
            try
            {
                var fullPath = Path.GetFullPath(currentDir);
                if (Directory.Exists(fullPath))
                {
                    dialog.InitialDirectory = fullPath;
                }
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException)
            {
                // Keep default dialog directory if user-entered path is malformed or inaccessible
            }
        }

        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    private static string SafeResolveDirectory(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return Environment.CurrentDirectory;
        }

        try
        {
            return Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? Environment.CurrentDirectory;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Environment.CurrentDirectory;
        }
    }

    private static IReadOnlyList<double> ParseNumberList(string text, string fieldName)
    {
        var parts = text.Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var values = new List<double>(parts.Length);
        foreach (var part in parts)
        {
            if (!double.TryParse(part, NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || !double.IsFinite(val))
            {
                throw new FormatException($"{fieldName} に不正な数値が含まれています: '{part}'");
            }

            values.Add(val);
        }

        return values;
    }

    private static IReadOnlyList<double>? ParseOptionalPositiveNumberList(string text, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var values = ParseNumberList(text, fieldName);
        foreach (var val in values)
        {
            if (val <= 0.0)
            {
                throw new ArgumentOutOfRangeException(fieldName, val, $"{fieldName} の値は正である必要があります。");
            }
        }

        return values;
    }

    private static double ParsePositiveDouble(string text, string fieldName)
    {
        var val = ParseFiniteDouble(text, fieldName);
        if (val <= 0.0)
        {
            throw new ArgumentOutOfRangeException(fieldName, val, $"{fieldName} は正の数値である必要があります。");
        }
        return val;
    }

    private static double ParseFiniteDouble(string text, string fieldName)
    {
        if (!double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val) || !double.IsFinite(val))
        {
            throw new FormatException($"{fieldName} は有効な数値である必要があります: '{text}'");
        }
        return val;
    }

    private static int ParsePositiveInt(string text, string fieldName)
    {
        if (!int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) || val <= 0)
        {
            throw new FormatException($"{fieldName} は正の整数である必要があります: '{text}'");
        }
        return val;
    }

    private static string SanitizeFileStem(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "project" : cleaned;
    }

    private void ClearLogs() => LogListBox.Items.Clear();

    private void AddLog(string message)
    {
        LogListBox.Items.Add(message);
        LogListBox.ScrollIntoView(message);
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
