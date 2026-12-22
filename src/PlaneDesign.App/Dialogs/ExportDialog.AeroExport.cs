using System.Windows;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Export;
using PlaneDesign.Core.Weight;

namespace PlaneDesign.App.Dialogs;

public partial class ExportDialog
{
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
                NCrit: nCrit,
                InertiaKgM2: [weight.Si.IxxKgM2, weight.Si.IyyKgM2, weight.Si.IzzKgM2, weight.Si.IxzKgM2]);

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
}
