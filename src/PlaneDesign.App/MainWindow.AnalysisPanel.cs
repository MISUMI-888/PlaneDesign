using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using PlaneDesign.App.Dialogs;
using PlaneDesign.Core.Aero;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Weight;

namespace PlaneDesign.App;

public partial class MainWindow
{
    private void UpdateAnalysisDetails()
    {
        AeroDetailsTextBox.Text = BuildAeroDetailsText(_viewModel.AeroSummary, _viewModel.AeroSummaryText);
        WeightDetailsTextBox.Text = BuildWeightDetailsText(_viewModel.WeightSummary, _viewModel.WeightSummaryText, _viewModel.Project.WeightSettings);
        SyncWeightSettingsControls();
    }

    private void SyncWeightSettingsControls()
    {
        _isUpdatingWeightUi = true;
        try
        {
            var settings = _viewModel.Project.WeightSettings;
            var targetTag = settings.PropulsionLayout.ToString();
            var matched = false;
            foreach (var obj in PropulsionLayoutComboBox.Items)
            {
                if (obj is ComboBoxItem item && string.Equals(item.Tag as string, targetTag, StringComparison.Ordinal))
                {
                    PropulsionLayoutComboBox.SelectedItem = item;
                    matched = true;
                    break;
                }
            }
            if (!matched)
            {
                PropulsionLayoutComboBox.SelectedIndex = 0;
            }

            AutonomousCheckBox.IsChecked = settings.IsAutonomous;
        }
        finally
        {
            _isUpdatingWeightUi = false;
        }
    }

    private void PropulsionLayoutComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingWeightUi || !IsLoaded)
        {
            return;
        }

        var tag = (PropulsionLayoutComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        if (!Enum.TryParse<PropulsionLayout>(tag, out var layout))
        {
            return;
        }

        var current = _viewModel.Project.WeightSettings;
        if (current.PropulsionLayout == layout && current.IsMultiEngine == (layout != PropulsionLayout.Single))
        {
            return;
        }

        _viewModel.UpdateWeightSettings(
            current with
            {
                PropulsionLayout = layout,
                IsMultiEngine = layout != PropulsionLayout.Single
            },
            $"推進構成を変更: {FormatPropulsionLayout(layout)}");
    }

    private void AutonomousCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingWeightUi)
        {
            return;
        }

        var current = _viewModel.Project.WeightSettings;
        var isAutonomous = AutonomousCheckBox.IsChecked == true;
        if (current.IsAutonomous == isAutonomous)
        {
            return;
        }

        _viewModel.UpdateWeightSettings(current with { IsAutonomous = isAutonomous }, "自動操縦設定を変更");
    }

    private void EditWeightItemsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new WeightItemsDialog(_viewModel.Project.WeightSettings)
        {
            Owner = this
        };
        if (dialog.ShowDialog() == true && dialog.ResultWeightSettings is { } updated)
        {
            _viewModel.UpdateWeightSettings(updated, "メカ・重量項目を編集");
        }
    }

    private static string FormatPropulsionLayout(PropulsionLayout layout) => layout switch
    {
        PropulsionLayout.Single => "単発",
        PropulsionLayout.TwinWingMounted => "双発 (左右配置)",
        PropulsionLayout.TwinPushPull => "双発 (前後配置 / プッシュプル)",
        PropulsionLayout.TwinCoaxial => "双発 (二重反転 / 同軸)",
        _ => layout.ToString()
    };

    private static string BuildAeroDetailsText(ProjectAeroSummary? aero, string summaryText)
    {
        if (aero is null)
        {
            return string.IsNullOrWhiteSpace(summaryText)
                ? "空力計算を実行できません（主翼など必要パーツを確認してください）。"
                : $"{summaryText}\n\n空力計算を実行できません（主翼など必要パーツを確認してください）。";
        }

        var sb = new StringBuilder();
        var ex = aero.Exact;
        var cm = aero.Compat;

        sb.AppendLine("[概要]");
        sb.AppendLine($"  {summaryText}");
        sb.AppendLine();
        sb.AppendLine("[厳密 MAC / 全翼面積]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  全翼面積 S       : {ex.TotalWingAreaM2:F4} m² (露呈 {ex.ExposedWingAreaM2:F4} m²)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  翼幅 b           : {ex.TotalWingSpanM:F3} m");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  厳密 MAC         : {ex.ExactMacM * 1000.0:F1} mm (Y={ex.MacSpanPositionM * 1000.0:F1} mm)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  主翼空力中心     : X={ex.AerodynamicCenter25XMm:F1} mm (25% MAC)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  アスペクト比 AR  : {ex.AspectRatioExact:F2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  翼面荷重         : {ex.WingLoadingKgM2:F2} kg/m² ({ex.WingLoadingGDm2:F2} g/dm²)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  巡航機速 V       : {ex.CruiseSpeedMs:F2} m/s | 代表 Re: {ex.RepresentativeRe:F0}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  水平尾翼 Sh/Ch   : {ex.HTailAreaM2:F4} m² / Ch={ex.HTailVolumeCoeffCh:F3}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  垂直尾翼 Sv/Cv   : {ex.VTailAreaM2:F4} m² / Cv={ex.VTailVolumeCoeffCv:F3}");

        sb.AppendLine();
        sb.AppendLine("[空力計算.xlsx 互換値]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  露呈主翼面積     : {cm.ExposedWingAreaM2:F4} m² | 平均翼弦: {cm.MeanChordCompatM * 1000.0:F1} mm");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Re (根/央/端)    : {cm.RootRe:F0} / {cm.MidRe:F0} / {cm.TipRe:F0}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  Re (胴体)        : {cm.FuselageRe:F0} | Ch={cm.HTailVolumeCoeffCh:F3}, Cv={cm.VTailVolumeCoeffCv:F3}");

        if (aero.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[警告]");
            foreach (var warning in aero.Warnings)
            {
                sb.AppendLine($"  ! {warning}");
            }
        }

        return sb.ToString().TrimEnd();
    }

    private static string BuildWeightDetailsText(WeightAndInertiaResult? weight, string summaryText, WeightSettings settings)
    {
        if (weight is null)
        {
            return string.IsNullOrWhiteSpace(summaryText)
                ? "重量・重心計算結果がありません。"
                : $"{summaryText}\n\n重量・重心計算結果がありません。";
        }

        var sb = new StringBuilder();
        sb.AppendLine("[概要]");
        sb.AppendLine($"  {summaryText}");
        sb.AppendLine($"  推進構成: {FormatPropulsionLayout(settings.PropulsionLayout)}{(settings.EffectiveIsMultiEngine ? " [多発]" : string.Empty)}{(settings.IsAutonomous ? " [自動操縦]" : string.Empty)}");
        sb.AppendLine();
        sb.AppendLine("[4要素内訳]");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  主尾翼発泡材 : {weight.WingFoamMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  胴体発泡材   : {weight.FuselageFoamMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  メカ類       : {weight.ElectronicsMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  追加部品等   : {weight.CustomItemsMassGrams:F1} g");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  総重量       : {weight.TotalMassGrams:F1} g (最小 {weight.MinTotalMassGrams:F1} g – 最大 {weight.MaxTotalMassGrams:F1} g)");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  全機 CG (mm) : ({weight.CenterOfGravityMm.X:F1}, {weight.CenterOfGravityMm.Y:F1}, {weight.CenterOfGravityMm.Z:F1})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"  SI 慣性(kg·m²): Ixx={weight.Si.IxxKgM2:E3}, Iyy={weight.Si.IyyKgM2:E3}, Izz={weight.Si.IzzKgM2:E3}");

        if (weight.Rows.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[部品詳細]");
            foreach (var row in weight.Rows)
            {
                var volText = row.VolumeCm3.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $" ({row.VolumeCm3.Value:F1} cm³)")
                    : string.Empty;
                sb.AppendLine(CultureInfo.InvariantCulture, $"  - {row.Name} [{row.Category}] x{row.Quantity}: {row.SubtotalGrams:F1} g{volText}");
            }
        }

        if (weight.Warnings.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("[警告]");
            foreach (var warning in weight.Warnings)
            {
                sb.AppendLine($"  ! {warning}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
