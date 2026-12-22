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
using SkiaSharp;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog : Window
{
    private const double DefaultFallbackMassKg = 0.2;
    private const double DefaultFallbackCruiseSpeedMs = 4.5;
    private const double DefaultAirfoilFrameHeightMm = 50.0;

    private static readonly SKTypeface PreviewTypeface = ResolvePreviewTypeface();

    private readonly PlaneProject _project;
    private readonly long _initialRevision;
    private readonly Func<long>? _currentRevisionProvider;
    private readonly string _defaultDirectory;
    private readonly List<AirfoilMasterSpec> _airfoilSpecs = [];
    private bool _isUpdatingAirfoilUi;
    private bool _isUpdatingFuselageFilletUi;
    private bool _isInitialized;
    private IReadOnlyList<ExtractedPdfPage> _fuselagePreviewPages = [];
    private int _fuselagePreviewPageIndex;
    private string? _fuselagePreviewMessage;
    private IReadOnlyList<ExtractedPdfPage> _airfoilPreviewPages = [];
    private int _airfoilPreviewPageIndex;
    private string? _airfoilPreviewMessage;
    private ExtractedPdfPage? _threeViewPreviewPage;
    private string? _threeViewPreviewMessage;

    public ExportDialog(
        PlaneProject project,
        string? currentFilePath = null,
        Func<long>? currentRevisionProvider = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        _project = project;
        _initialRevision = project.Revision;
        _currentRevisionProvider = currentRevisionProvider;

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
        var safeAeroDirName = AeroAsciiSanitizer.SanitizeFileName(_project.Name, "Plane");
        FuselagePdfPathTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_fuselage_master.pdf");
        AirfoilPdfPathTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_airfoil_master.pdf");
        ThreeViewPdfPathTextBox.Text = Path.Combine(_defaultDirectory, $"{safeProjectName}_three_view.pdf");
        Xflr5OutputDirTextBox.Text = Path.Combine(_defaultDirectory, $"{safeAeroDirName}_xflr5");
        Flow5OutputDirTextBox.Text = Path.Combine(_defaultDirectory, $"{safeAeroDirName}_flow5");

        AirfoilComboBox.ItemsSource = _project.Airfoils;
        var wings = _project.Parts.OfType<WingPart>().ToArray();
        AirfoilSourceWingComboBox.ItemsSource = wings;
        FuselageFilletWingComboBox.ItemsSource = wings;
        var mainWing = wings.FirstOrDefault(static w => w.Kind == PartKind.MainWing || w.Role == PartRole.MainWing)
                       ?? wings.FirstOrDefault();
        if (mainWing is not null)
        {
            AirfoilSourceWingComboBox.SelectedItem = mainWing;
            FuselageFilletWingComboBox.SelectedItem = mainWing;
            var loaded = AirfoilMasterPdfExporter.BuildSpecsFromWing(_project, mainWing, copiesPerSection: 1);
            _airfoilSpecs.AddRange(loaded);
        }

        LoadFuselageWingFilletDefaults();

        if (_airfoilSpecs.Count == 0 && _project.Airfoils.Count > 0)
        {
            _airfoilSpecs.Add(new AirfoilMasterSpec(
                Airfoil: _project.Airfoils[0],
                ChordMm: 160.0,
                EffectiveAngleDeg: 0.0,
                Copies: 1,
                ProjectName: _project.Name,
                SectionRoleLabel: "Root"));
        }

        RefreshAirfoilSpecListBox(selectIndex: _airfoilSpecs.Count > 0 ? 0 : -1);
        UpdateAirfoilConfirmHeightState();
        _isInitialized = true;
        RefreshFuselagePreview();
        RefreshAirfoilPreview();
        RefreshThreeViewPreview();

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

    private void ExportTabControl_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_isInitialized || !ReferenceEquals(e.Source, ExportTabControl))
        {
            return;
        }

        if (ExportTabControl.SelectedIndex == 0)
        {
            RefreshFuselagePreview();
        }
        else if (ExportTabControl.SelectedIndex == 1)
        {
            RefreshAirfoilPreview();
        }
        else if (ExportTabControl.SelectedIndex == 2)
        {
            RefreshThreeViewPreview();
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
                ValidateThreeViewPdf();
                break;
            case 3:
                ValidateXflr5();
                break;
            case 4:
                ValidateFlow5();
                break;
            default:
                AddLog("[ERROR] 未知のタブが選択されています。");
                break;
        }
    }

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ConfirmRevisionUnchangedBeforeExport())
        {
            return;
        }

        switch (ExportTabControl.SelectedIndex)
        {
            case 0:
                ExportFuselagePdf();
                break;
            case 1:
                ExportAirfoilPdf();
                break;
            case 2:
                ExportThreeViewPdf();
                break;
            case 3:
                ExportXflr5();
                break;
            case 4:
                ExportFlow5();
                break;
            default:
                AddLog("[ERROR] 未知のタブが選択されています。");
                break;
        }
    }

    private bool ConfirmRevisionUnchangedBeforeExport()
    {
        if (_currentRevisionProvider is null)
        {
            return true;
        }

        long currentRevision;
        try
        {
            currentRevision = _currentRevisionProvider();
        }
        catch (Exception ex)
        {
            AddLog($"[WARN] 最新リビジョンの取得に失敗しました: {ex.Message}");
            return true;
        }

        if (currentRevision == _initialRevision)
        {
            return true;
        }

        var message =
            $"エクスポート画面を開いた後にプロジェクトが更新されています。\n" +
            $"画面上の対象: rev {_initialRevision} / 現在のセッション: rev {currentRevision}\n\n" +
            $"このまま起動時の内容 (rev {_initialRevision}) で出力を続行しますか？";
        AddLog($"[WARN] リビジョン変更を検出しました (rev {_initialRevision} -> rev {currentRevision})。");

        var answer = MessageBox.Show(
            this,
            message,
            "プロジェクト更新の確認",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No);

        if (answer != MessageBoxResult.Yes)
        {
            AddLog("[WARN] リビジョン変更のため出力を中止しました。ダイアログを開き直してください。");
            return false;
        }

        return true;
    }

    private static SKTypeface ResolvePreviewTypeface()
    {
        ReadOnlySpan<string> preferredFamilies = ["MS UI Gothic", "Meiryo", "Yu Gothic UI"];
        foreach (var family in preferredFamilies)
        {
            var typeface = SKTypeface.FromFamilyName(family);
            if (typeface is not null && string.Equals(typeface.FamilyName, family, StringComparison.OrdinalIgnoreCase))
            {
                return typeface;
            }

            typeface?.Dispose();
        }

        var matched = SKFontManager.Default.MatchCharacter('あ');
        if (matched is not null)
        {
            return matched;
        }

        return SKTypeface.Default;
    }

    private static void DrawExtractedPdfPreview(
        SKCanvas canvas,
        int pixelWidth,
        int pixelHeight,
        ExtractedPdfPage? page,
        string? message)
    {
        canvas.Clear(new SKColor(0xDC, 0xE2, 0xEA));
        if (pixelWidth <= 4 || pixelHeight <= 4)
        {
            return;
        }

        if (page is null)
        {
            using var msgFont = new SKFont(PreviewTypeface, 12f);
            using var msgPaint = new SKPaint { Color = new SKColor(0x46, 0x53, 0x66), IsAntialias = true };
            canvas.DrawText(message ?? "プレビューなし", 16f, 28f, msgFont, msgPaint);
            return;
        }

        const float pad = 14f;
        var availW = Math.Max(20f, pixelWidth - pad * 2f);
        var availH = Math.Max(20f, pixelHeight - pad * 2f);
        var scale = MathF.Min(availW / (float)page.WidthMm, availH / (float)page.HeightMm);

        var paperW = (float)page.WidthMm * scale;
        var paperH = (float)page.HeightMm * scale;
        var paperLeft = (pixelWidth - paperW) * 0.5f;
        var paperTop = (pixelHeight - paperH) * 0.5f;
        var paperBottom = paperTop + paperH;

        using var shadowPaint = new SKPaint { Color = new SKColor(0xA0, 0xAA, 0xB8), Style = SKPaintStyle.Fill };
        canvas.DrawRect(paperLeft + 3f, paperTop + 3f, paperW, paperH, shadowPaint);

        using var paperFill = new SKPaint { Color = SKColors.White, Style = SKPaintStyle.Fill };
        using var paperBorder = new SKPaint { Color = new SKColor(0x70, 0x78, 0x84), Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        canvas.DrawRect(paperLeft, paperTop, paperW, paperH, paperFill);
        canvas.DrawRect(paperLeft, paperTop, paperW, paperH, paperBorder);

        using var strokePaint = new SKPaint
        {
            Color = SKColors.Black,
            Style = SKPaintStyle.Stroke,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true
        };

        foreach (var seg in page.Segments)
        {
            strokePaint.StrokeWidth = MathF.Max(0.8f, (float)seg.StrokeWidthMm * scale);
            var x1 = paperLeft + (float)seg.StartMm.X * scale;
            var y1 = paperBottom - (float)seg.StartMm.Y * scale;
            var x2 = paperLeft + (float)seg.EndMm.X * scale;
            var y2 = paperBottom - (float)seg.EndMm.Y * scale;
            canvas.DrawLine(x1, y1, x2, y2, strokePaint);
        }

        if (page.TextPlacements is { Count: > 0 } texts)
        {
            using var textPaint = new SKPaint { Color = SKColors.Black, IsAntialias = true };
            using var font = new SKFont(PreviewTypeface, 10f);
            foreach (var t in texts)
            {
                font.Size = MathF.Max(7f, (float)(t.FontSizePt * (25.4 / 72.0)) * scale);
                var tx = paperLeft + (float)t.XMm * scale;
                var ty = paperBottom - (float)t.YMm * scale;
                canvas.DrawText(t.Text, tx, ty, font, textPaint);
            }
        }
    }

    private static double ParseNonNegativeDouble(string raw, string fieldName)
    {
        var value = ParseFiniteDouble(raw, fieldName);
        if (value < 0.0)
        {
            throw new ArgumentOutOfRangeException(fieldName, $"{fieldName} は 0 以上で指定してください。");
        }
        return value;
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
