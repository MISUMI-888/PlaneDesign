using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using PlaneDesign.App.ViewModels;
using PlaneDesign.Core.Geometry;
using PlaneDesign.Core.Models;

namespace PlaneDesign.App;

public partial class MainWindow
{
    private void ProjectNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyProjectName();
            e.Handled = true;
        }
    }

    private void ApplyProjectNameButton_Click(object sender, RoutedEventArgs e) =>
        ApplyProjectName();

    private void ApplyProjectName()
    {
        try
        {
            _viewModel.RenameProject(ProjectNameTextBox.Text);
            ProjectNameTextBox.Text = _viewModel.Project.Name;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            MessageBox.Show(this, $"プロジェクト名の変更に失敗しました:\n{ex.Message}", "名称入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            ProjectNameTextBox.Text = _viewModel.Project.Name;
        }
    }

    private void SelectedPartNameTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplySelectedPartName();
            e.Handled = true;
        }
    }

    private void ApplyPartNameButton_Click(object sender, RoutedEventArgs e) =>
        ApplySelectedPartName();

    private void ApplySelectedPartName()
    {
        if (_viewModel.SelectedPart is not { } part)
        {
            return;
        }

        try
        {
            _viewModel.RenamePart(part.Id, SelectedPartNameTextBox.Text);
            if (_viewModel.SelectedPart is { } updated)
            {
                SelectedPartNameTextBox.Text = updated.Name;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"パーツ名の変更に失敗しました:\n{ex.Message}", "名称入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            SelectedPartNameTextBox.Text = part.Name;
        }
    }

    private void UpdateSelectedPartInfo()
    {
        var part = _viewModel.SelectedPart;
        if (part is null)
        {
            SelectedPartRenamePanel.Visibility = Visibility.Collapsed;
            SelectedPartNameTextBox.Text = string.Empty;
            SelectedPartInfoText.Text = "パーツ未選択";
            UpdatePartDimensionEditor();
            return;
        }

        SelectedPartRenamePanel.Visibility = Visibility.Visible;
        SelectedPartNameTextBox.Text = part.Name;

        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"名称: {part.Name}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"種別: {FormatPartKind(part.Kind)} ({part.Role})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"対称: {(part.Symmetry ? "ON" : "OFF")} | 原点: ({part.Origin.X:F1}, {part.Origin.Y:F1}, {part.Origin.Z:F1}) mm");

        switch (part)
        {
            case FuselagePart fuselage:
                sb.AppendLine(CultureInfo.InvariantCulture, $"ステーション: {fuselage.Stations.Count} 個 | 中空区間: {fuselage.HollowZones.Count} 個");
                if (fuselage.Stations.Count > 0)
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"X範囲: {fuselage.Stations[0].XMm:F1}–{fuselage.Stations[^1].XMm:F1} mm");
                }
                break;

            case WingPart wing:
                sb.AppendLine(CultureInfo.InvariantCulture, $"セクション: {wing.Sections.Count} 個 | 編集: {wing.SpanEditMode}");
                if (wing.Sections.Count >= 2)
                {
                    var root = wing.Sections[0];
                    var tip = wing.Sections[^1];
                    sb.AppendLine(CultureInfo.InvariantCulture, $"翼根弦: {root.ChordMm:F1} mm / 翼端弦: {tip.ChordMm:F1} mm / 上反角: {root.DihedralDeg:F1}°");
                }

                var assignedAirfoilId = wing.Sections.Select(static s => s.AirfoilId).FirstOrDefault(static id => id.HasValue);
                if (assignedAirfoilId.HasValue)
                {
                    var foilName = _viewModel.Project.Airfoils.FirstOrDefault(a => a.Id == assignedAirfoilId.Value)?.Name ?? "(不明)";
                    sb.AppendLine(CultureInfo.InvariantCulture, $"翼型: {foilName}");
                }
                else
                {
                    sb.AppendLine(CultureInfo.InvariantCulture, $"断面: 平板 (板厚 {wing.EffectivePlateThicknessMm:0.##} mm)");
                }
                break;

            case CustomPart custom:
                var validation = custom.Segments.Count > 0
                    ? ClosedLoopValidator.Validate(custom.Segments)
                    : null;
                var loopStatus = validation is null
                    ? "セグメントなし"
                    : validation.IsClosed
                        ? "閉ループ OK"
                        : $"未接続 {validation.OpenEndpoints.Count} 箇所";
                sb.AppendLine(CultureInfo.InvariantCulture, $"平面: {custom.Plane} | セグメント: {custom.Segments.Count} 本 ({loopStatus})");
                break;
        }

        SelectedPartInfoText.Text = sb.ToString().TrimEnd();
        UpdatePartDimensionEditor();
    }

    private void UpdatePartDimensionEditor()
    {
        _isUpdatingDimensionEditor = true;
        try
        {
            var part = _viewModel.SelectedPart;
            if (part is not (FuselagePart or WingPart))
            {
                PartDimensionsGroupBox.Visibility = Visibility.Collapsed;
                FuselageDimensionPanel.Visibility = Visibility.Collapsed;
                WingDimensionPanel.Visibility = Visibility.Collapsed;
                _dimensionEditorPartId = null;
                return;
            }

            var partChanged = _dimensionEditorPartId != part.Id;
            _dimensionEditorPartId = part.Id;

            PartDimensionsGroupBox.Visibility = Visibility.Visible;
            PartOriginXTextBox.Text = FormatDimension(part.Origin.X);
            PartOriginYTextBox.Text = FormatDimension(part.Origin.Y);
            PartOriginZTextBox.Text = FormatDimension(part.Origin.Z);
            PartSymmetryCheckBox.IsChecked = part.Symmetry;

            switch (part)
            {
                case FuselagePart fuselage:
                    FuselageDimensionPanel.Visibility = Visibility.Visible;
                    WingDimensionPanel.Visibility = Visibility.Collapsed;

                    if (partChanged)
                    {
                        _selectedFuselageStationIndex = 0;
                        _selectedFuselageHollowZoneIndex = 0;
                    }

                    var stationItems = fuselage.Stations
                        .Select((st, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} (X={st.XMm:0.##} mm)"))
                        .ToArray();
                    FuselageStationComboBox.ItemsSource = stationItems;

                    if (fuselage.Stations.Count > 0)
                    {
                        _selectedFuselageStationIndex = Math.Clamp(_selectedFuselageStationIndex, 0, fuselage.Stations.Count - 1);
                        FuselageStationComboBox.SelectedIndex = _selectedFuselageStationIndex;
                        PopulateFuselageStationFields(fuselage.Stations[_selectedFuselageStationIndex]);
                    }
                    else
                    {
                        FuselageStationComboBox.SelectedIndex = -1;
                    }

                    UpdateFuselageHollowZoneEditor(fuselage);
                    break;

                case WingPart wing:
                    FuselageDimensionPanel.Visibility = Visibility.Collapsed;
                    WingDimensionPanel.Visibility = Visibility.Visible;
                    WingSpanPositionLabel.Text = wing.Kind == PartKind.VTail ? "高さ:" : "スパン:";

                    var airfoilOptions = new List<WingAirfoilOption>(_viewModel.Project.Airfoils.Count + 1)
                    {
                        new(null, "なし (平板)")
                    };
                    foreach (var foil in _viewModel.Project.Airfoils)
                    {
                        airfoilOptions.Add(new WingAirfoilOption(foil.Id, foil.Name));
                    }

                    WingAirfoilComboBox.ItemsSource = airfoilOptions;
                    var currentAirfoilId = wing.Sections.Select(static s => s.AirfoilId).FirstOrDefault(static id => id.HasValue);
                    var selectedOption = airfoilOptions.FirstOrDefault(opt => opt.AirfoilId == currentAirfoilId) ?? airfoilOptions[0];
                    WingAirfoilComboBox.SelectedItem = selectedOption;
                    WingPlateThicknessComboBox.Text = FormatDimension(wing.EffectivePlateThicknessMm);
                    UpdateWingPlateThicknessControlState(selectedOption.AirfoilId is null);

                    var fillet = wing.WingFillet;
                    var filletEnabled = fillet?.Enabled ?? false;
                    WingFilletEnabledCheckBox.IsChecked = filletEnabled;
                    WingFilletRadiusTextBox.Text = FormatDimension(fillet?.FilletRadiusMm ?? 5.0);
                    WingFilletBlockCountTextBox.Text = (fillet?.BlockCount ?? 1).ToString(CultureInfo.InvariantCulture);
                    UpdateWingFilletControlState(filletEnabled);

                    if (partChanged)
                    {
                        _selectedWingSectionIndex = 0;
                    }

                    var axisLabel = wing.Kind == PartKind.VTail ? "Z" : "Y";
                    var sectionItems = wing.Sections
                        .Select((sec, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} ({axisLabel}={sec.SpanPositionMm:0.##} mm)"))
                        .ToArray();
                    WingSectionComboBox.ItemsSource = sectionItems;

                    if (wing.Sections.Count > 0)
                    {
                        _selectedWingSectionIndex = Math.Clamp(_selectedWingSectionIndex, 0, wing.Sections.Count - 1);
                        WingSectionComboBox.SelectedIndex = _selectedWingSectionIndex;
                        PopulateWingSectionFields(wing.Sections[_selectedWingSectionIndex]);
                    }
                    else
                    {
                        WingSectionComboBox.SelectedIndex = -1;
                    }
                    break;
            }
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void PopulateFuselageStationFields(FuselageStation station)
    {
        FuselageStationXTextBox.Text = FormatDimension(station.XMm);
        FuselageStationWidthTextBox.Text = FormatDimension(station.WidthMm);
        FuselageStationTopTextBox.Text = FormatDimension(station.TopHeightMm);
        FuselageStationBottomTextBox.Text = FormatDimension(station.BottomHeightMm);
        FuselageStationCornerRTextBox.Text = FormatDimension(station.CornerRadiusMm);

        var presetOption = EditableSectionPresets.FirstOrDefault(opt => opt.Kind == station.Preset);
        FuselageStationPresetComboBox.SelectedItem = presetOption;
    }

    private void PopulateWingSectionFields(WingSection section)
    {
        WingSectionSpanTextBox.Text = FormatDimension(section.SpanPositionMm);
        WingSectionChordTextBox.Text = FormatDimension(section.ChordMm);
        WingSectionXOffsetTextBox.Text = FormatDimension(section.XOffsetMm);
        WingSectionDihedralTextBox.Text = FormatDimension(section.DihedralDeg);
        WingSectionIncidenceTextBox.Text = FormatDimension(section.IncidenceDeg);
        WingSectionWashoutTextBox.Text = FormatDimension(section.WashoutDeg);
    }

    private static string FormatDimension(double value) =>
        string.Create(CultureInfo.InvariantCulture, $"{value:0.##}");

    private static bool TryParseDimension(TextBox textBox, string fieldName, out double value, out string error)
    {
        var raw = textBox.Text.Trim();
        if (double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
            double.IsFinite(value))
        {
            error = string.Empty;
            return true;
        }

        error = $"「{fieldName}」に有効な数値を入力してください。";
        return false;
    }

    private void FuselageStationComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        var idx = FuselageStationComboBox.SelectedIndex;
        if (idx < 0 || idx >= fuselage.Stations.Count)
        {
            return;
        }

        _selectedFuselageStationIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateFuselageStationFields(fuselage.Stations[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void WingSectionComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        var idx = WingSectionComboBox.SelectedIndex;
        if (idx < 0 || idx >= wing.Sections.Count)
        {
            return;
        }

        _selectedWingSectionIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateWingSectionFields(wing.Sections[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void DimensionTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyPartDimensions();
            e.Handled = true;
        }
    }

    private void ApplyPartDimensionsButton_Click(object sender, RoutedEventArgs e) =>
        ApplyPartDimensions();

    private void ApplyPartDimensions()
    {
        var part = _viewModel.SelectedPart;
        if (part is not (FuselagePart or WingPart))
        {
            return;
        }

        if (!TryParseDimension(PartOriginXTextBox, "原点X", out var originX, out var err) ||
            !TryParseDimension(PartOriginYTextBox, "原点Y", out var originY, out err) ||
            !TryParseDimension(PartOriginZTextBox, "原点Z", out var originZ, out err))
        {
            MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var newOrigin = new PlaneDesign.Core.Models.Point3D(originX, originY, originZ);

        try
        {
            switch (part)
            {
                case FuselagePart fuselage:
                {
                    var idx = Math.Clamp(_selectedFuselageStationIndex, 0, Math.Max(0, fuselage.Stations.Count - 1));
                    if (fuselage.Stations.Count == 0)
                    {
                        return;
                    }

                    if (!TryParseDimension(FuselageStationXTextBox, "X(mm)", out var xMm, out err) ||
                        !TryParseDimension(FuselageStationWidthTextBox, "幅(mm)", out var widthMm, out err) ||
                        !TryParseDimension(FuselageStationTopTextBox, "上高", out var topMm, out err) ||
                        !TryParseDimension(FuselageStationBottomTextBox, "下高", out var bottomMm, out err) ||
                        !TryParseDimension(FuselageStationCornerRTextBox, "角R", out var cornerRMm, out err))
                    {
                        MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var current = fuselage.Stations[idx];
                    var preset = FuselageStationPresetComboBox.SelectedItem is SectionPresetOption opt
                        ? opt.Kind
                        : current.Preset;
                    var updatedStation = current with
                    {
                        XMm = xMm,
                        Preset = preset,
                        WidthMm = widthMm,
                        TopHeightMm = topMm,
                        BottomHeightMm = bottomMm,
                        CornerRadiusMm = cornerRMm,
                        CustomContour = preset == SectionPresetKind.Custom ? current.CustomContour : null
                    };

                    _selectedFuselageStationIndex = _viewModel.UpdateFuselageOriginAndStation(
                        fuselage.Id,
                        newOrigin,
                        idx,
                        updatedStation);
                    UpdatePartDimensionEditor();
                    break;
                }

                case WingPart wing:
                {
                    var idx = Math.Clamp(_selectedWingSectionIndex, 0, Math.Max(0, wing.Sections.Count - 1));
                    if (wing.Sections.Count == 0)
                    {
                        return;
                    }

                    var spanLabel = wing.Kind == PartKind.VTail ? "高さ" : "スパン";
                    if (!TryParseDimension(WingSectionSpanTextBox, spanLabel, out var spanMm, out err) ||
                        !TryParseDimension(WingSectionChordTextBox, "翼弦長", out var chordMm, out err) ||
                        !TryParseDimension(WingSectionXOffsetTextBox, "X位置", out var xOffsetMm, out err) ||
                        !TryParseDimension(WingSectionDihedralTextBox, "上反角", out var dihedralDeg, out err) ||
                        !TryParseDimension(WingSectionIncidenceTextBox, "取付角", out var incidenceDeg, out err) ||
                        !TryParseDimension(WingSectionWashoutTextBox, "ねじり下げ", out var washoutDeg, out err))
                    {
                        MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    var current = wing.Sections[idx];
                    var selectedAirfoilId = WingAirfoilComboBox.SelectedItem is WingAirfoilOption airfoilOpt
                        ? airfoilOpt.AirfoilId
                        : current.AirfoilId;
                    double? plateThicknessToApply = null;
                    if (selectedAirfoilId is null)
                    {
                        var rawThickness = WingPlateThicknessComboBox.Text.Trim();
                        if (!double.TryParse(rawThickness, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedThickness) ||
                            !double.IsFinite(parsedThickness) ||
                            parsedThickness <= 0.0)
                        {
                            MessageBox.Show(this, "「板厚(mm)」に 0 より大きい数値を入力してください。", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        plateThicknessToApply = parsedThickness;
                    }

                    WingFilletConfig? newFillet;
                    if (WingFilletEnabledCheckBox.IsChecked == true)
                    {
                        if (!TryParseDimension(WingFilletRadiusTextBox, "フィレットR(mm)", out var filletRadiusMm, out err))
                        {
                            MessageBox.Show(this, err, "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        if (filletRadiusMm < 0.0)
                        {
                            MessageBox.Show(this, "「フィレットR(mm)」に 0 以上の数値を入力してください。", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        var rawBlockCount = WingFilletBlockCountTextBox.Text.Trim();
                        if (!int.TryParse(rawBlockCount, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blockCount) || blockCount < 1)
                        {
                            MessageBox.Show(this, "「ブロック数」に 1 以上の整数を入力してください。", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        newFillet = new WingFilletConfig(Enabled: true, FilletRadiusMm: filletRadiusMm, BlockCount: blockCount);
                    }
                    else
                    {
                        newFillet = wing.WingFillet is { } existingFillet
                            ? existingFillet with { Enabled = false }
                            : null;
                    }

                    var needAirfoilOrThicknessUpdate =
                        selectedAirfoilId is null &&
                        plateThicknessToApply.HasValue &&
                        (!wing.IsFlatPlate ||
                         !wing.PlateThicknessMm.HasValue ||
                         Math.Abs(wing.EffectivePlateThicknessMm - plateThicknessToApply.Value) > 1e-6);
                    var needFilletUpdate = !Equals(wing.WingFillet, newFillet);

                    var updatedSection = current with
                    {
                        SpanPositionMm = spanMm,
                        ChordMm = chordMm,
                        XOffsetMm = xOffsetMm,
                        DihedralDeg = dihedralDeg,
                        IncidenceDeg = incidenceDeg,
                        WashoutDeg = washoutDeg
                    };

                    _selectedWingSectionIndex = _viewModel.UpdateWingDimensions(
                        wing.Id,
                        newOrigin,
                        idx,
                        updatedSection,
                        airfoilId: selectedAirfoilId,
                        plateThicknessMm: plateThicknessToApply,
                        updateAirfoilAndThickness: needAirfoilOrThicknessUpdate,
                        wingFillet: newFillet,
                        updateWingFillet: needFilletUpdate);

                    UpdatePartDimensionEditor();
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"寸法の適用に失敗しました:\n{ex.Message}", "寸法入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddFuselageStationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _selectedFuselageStationIndex = _viewModel.AddFuselageStation(fuselage.Id, _selectedFuselageStationIndex);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"ステーションの追加に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveFuselageStationButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _viewModel.RemoveFuselageStation(fuselage.Id, _selectedFuselageStationIndex);
            _selectedFuselageStationIndex = Math.Max(0, _selectedFuselageStationIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"ステーションの削除に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void UpdateFuselageHollowZoneEditor(FuselagePart fuselage)
    {
        var zoneItems = fuselage.HollowZones
            .Select((z, idx) => string.Create(CultureInfo.InvariantCulture, $"#{idx + 1} (X={z.XStartMm:0.##}–{z.XEndMm:0.##} mm)"))
            .ToArray();

        if (zoneItems.Length == 0)
        {
            FuselageHollowZoneComboBox.ItemsSource = new[] { "(中抜きなし)" };
            FuselageHollowZoneComboBox.SelectedIndex = 0;
            FuselageHollowZoneComboBox.IsEnabled = false;
            RemoveHollowZoneButton.IsEnabled = false;
            FuselageHollowZoneEditPanel.Visibility = Visibility.Collapsed;
            return;
        }

        FuselageHollowZoneComboBox.ItemsSource = zoneItems;
        FuselageHollowZoneComboBox.IsEnabled = true;
        RemoveHollowZoneButton.IsEnabled = true;
        FuselageHollowZoneEditPanel.Visibility = Visibility.Visible;

        _selectedFuselageHollowZoneIndex = Math.Clamp(_selectedFuselageHollowZoneIndex, 0, fuselage.HollowZones.Count - 1);
        FuselageHollowZoneComboBox.SelectedIndex = _selectedFuselageHollowZoneIndex;
        PopulateHollowZoneFields(fuselage.HollowZones[_selectedFuselageHollowZoneIndex]);
    }

    private void PopulateHollowZoneFields(HollowZone zone)
    {
        HollowStartXTextBox.Text = FormatDimension(zone.XStartMm);
        HollowEndXTextBox.Text = FormatDimension(zone.XEndMm);
        HollowWallThicknessTextBox.Text = FormatDimension(zone.WallThicknessMm);
        HollowMinInnerRadiusTextBox.Text = FormatDimension(zone.MinInnerRadiusMm);
        HollowFrontBulkheadCheckBox.IsChecked = zone.HasFrontBulkhead;
        HollowRearBulkheadCheckBox.IsChecked = zone.HasRearBulkhead;
    }

    private void FuselageHollowZoneComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        var idx = FuselageHollowZoneComboBox.SelectedIndex;
        if (idx < 0 || idx >= fuselage.HollowZones.Count)
        {
            return;
        }

        _selectedFuselageHollowZoneIndex = idx;
        _isUpdatingDimensionEditor = true;
        try
        {
            PopulateHollowZoneFields(fuselage.HollowZones[idx]);
        }
        finally
        {
            _isUpdatingDimensionEditor = false;
        }
    }

    private void AddHollowZoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage)
        {
            return;
        }

        try
        {
            _selectedFuselageHollowZoneIndex = _viewModel.AddFuselageHollowZone(fuselage.Id);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の追加に失敗しました:\n{ex.Message}", "中抜き編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveHollowZoneButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage || fuselage.HollowZones.Count == 0)
        {
            return;
        }

        try
        {
            _viewModel.RemoveFuselageHollowZone(fuselage.Id, _selectedFuselageHollowZoneIndex);
            _selectedFuselageHollowZoneIndex = Math.Max(0, _selectedFuselageHollowZoneIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の削除に失敗しました:\n{ex.Message}", "中抜き編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HollowDimensionTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyFuselageHollowZone();
            e.Handled = true;
        }
    }

    private void HollowBulkheadCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_isUpdatingDimensionEditor)
        {
            ApplyFuselageHollowZone();
        }
    }

    private void ApplyHollowZoneButton_Click(object sender, RoutedEventArgs e) =>
        ApplyFuselageHollowZone();

    private void ApplyFuselageHollowZone()
    {
        if (_viewModel.SelectedPart is not FuselagePart fuselage || fuselage.HollowZones.Count == 0)
        {
            return;
        }

        if (!TryParseDimension(HollowStartXTextBox, "開始X", out var startX, out var err) ||
            !TryParseDimension(HollowEndXTextBox, "終了X", out var endX, out err) ||
            !TryParseDimension(HollowWallThicknessTextBox, "肉厚", out var wallThickness, out err) ||
            !TryParseDimension(HollowMinInnerRadiusTextBox, "内壁R", out var minInnerRadius, out err))
        {
            MessageBox.Show(this, err, "中抜き入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var idx = Math.Clamp(_selectedFuselageHollowZoneIndex, 0, fuselage.HollowZones.Count - 1);
        var current = fuselage.HollowZones[idx];
        var updatedZone = current with
        {
            XStartMm = startX,
            XEndMm = endX,
            WallThicknessMm = wallThickness,
            MinInnerRadiusMm = minInnerRadius,
            HasFrontBulkhead = HollowFrontBulkheadCheckBox.IsChecked == true,
            HasRearBulkhead = HollowRearBulkheadCheckBox.IsChecked == true
        };

        try
        {
            _selectedFuselageHollowZoneIndex = _viewModel.UpdateFuselageHollowZone(fuselage.Id, idx, updatedZone);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"中抜き区間の適用に失敗しました:\n{ex.Message}", "中抜き入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddWingSectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        try
        {
            _selectedWingSectionIndex = _viewModel.AddWingSection(wing.Id, _selectedWingSectionIndex);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"セクションの追加に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void RemoveWingSectionButton_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        try
        {
            _viewModel.RemoveWingSection(wing.Id, _selectedWingSectionIndex);
            _selectedWingSectionIndex = Math.Max(0, _selectedWingSectionIndex - 1);
            UpdatePartDimensionEditor();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"セクションの削除に失敗しました:\n{ex.Message}", "寸法編集エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddPartWithDefaultName(PartKind kind)
    {
        var baseLabel = MainWindowViewModel.GetDefaultPartName(kind);
        var count = _viewModel.Project.Parts.Count(p => p.Kind == kind);
        var name = count == 0 ? baseLabel : $"{baseLabel} {count + 1}";

        try
        {
            _viewModel.AddPart(kind, name);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"パーツの追加に失敗しました:\n{ex.Message}",
                "パーツ追加エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void AddFuselageMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Fuselage);
    private void AddNacelleMenu_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.AddSymmetricNacelleOrBoom();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"ナセル/ブームの追加に失敗しました:\n{ex.Message}",
                "パーツ追加エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }
    private void AddMainWingMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.MainWing);
    private void AddHTailMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.HTail);
    private void AddVTailMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.VTail);
    private void AddTwinVTailMenu_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _viewModel.AddTwinVTail();
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"双尾翼の追加に失敗しました:\n{ex.Message}",
                "パーツ追加エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void PartSymmetryCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not { } part)
        {
            return;
        }

        try
        {
            _viewModel.SetPartSymmetry(part.Id, PartSymmetryCheckBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"左右対称の切替に失敗しました:\n{ex.Message}",
                "寸法編集エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            UpdatePartDimensionEditor();
        }
    }
    private void AddVTailAngledMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.VTailAngled);
    private void AddCanardMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Canard);
    private void AddCustomMenu_Click(object sender, RoutedEventArgs e) => AddPartWithDefaultName(PartKind.Custom);

    private void DeleteSelectedPart_Click(object sender, RoutedEventArgs e) =>
        _viewModel.DeleteSelectedPart();

    private void UpdateWingPlateThicknessControlState(bool isFlatPlate)
    {
        WingPlateThicknessLabel.IsEnabled = isFlatPlate;
        WingPlateThicknessComboBox.IsEnabled = isFlatPlate;
    }

    private void UpdateWingFilletControlState(bool enabled)
    {
        WingFilletRadiusLabel.IsEnabled = enabled;
        WingFilletRadiusTextBox.IsEnabled = enabled;
        WingFilletBlockCountLabel.IsEnabled = enabled;
        WingFilletBlockCountTextBox.IsEnabled = enabled;
    }

    private void WingFilletEnabledCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_isUpdatingDimensionEditor)
        {
            UpdateWingFilletControlState(WingFilletEnabledCheckBox.IsChecked == true);
        }
    }

    private void WingAirfoilComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        if (WingAirfoilComboBox.SelectedItem is not WingAirfoilOption option)
        {
            return;
        }

        UpdateWingPlateThicknessControlState(option.AirfoilId is null);

        double? plateThickness = null;
        if (option.AirfoilId is null &&
            double.TryParse(WingPlateThicknessComboBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            double.IsFinite(parsed) &&
            parsed > 0.0)
        {
            plateThickness = parsed;
        }

        try
        {
            _viewModel.SetWingAirfoilAndPlateThickness(wing.Id, option.AirfoilId, plateThickness);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"翼型設定の適用に失敗しました:\n{ex.Message}", "翼型設定エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void WingPlateThicknessComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingDimensionEditor || _viewModel.SelectedPart is not WingPart wing)
        {
            return;
        }

        if (WingAirfoilComboBox.SelectedItem is WingAirfoilOption { AirfoilId: not null })
        {
            return;
        }

        if (WingPlateThicknessComboBox.SelectedItem is not string raw ||
            !double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var thicknessMm) ||
            !double.IsFinite(thicknessMm) ||
            thicknessMm <= 0.0)
        {
            return;
        }

        try
        {
            _viewModel.SetWingAirfoilAndPlateThickness(wing.Id, null, thicknessMm);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
        {
            MessageBox.Show(this, $"板厚の適用に失敗しました:\n{ex.Message}", "板厚設定エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportAirfoilButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "翼型ファイルを開く (XGAG / Selig / Lednicer / CSV)",
            Filter = "翼型ファイル (*.dat;*.csv;*.txt)|*.dat;*.csv;*.txt|すべてのファイル (*.*)|*.*"
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var result = _viewModel.ImportAndAssignAirfoil(dialog.FileName);
            if (result.Warnings.Count > 0)
            {
                var warningsText = string.Join("\n・", result.Warnings);
                MessageBox.Show(
                    this,
                    $"翼型「{result.Airfoil.Name}」を読み込みました（注意点あり）:\n・{warningsText}",
                    "翼型読み込み完了",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"翼型ファイルの読み込みに失敗しました:\n{ex.Message}",
                "翼型読み込みエラー",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void GenerateNaca4Button_Click(object sender, RoutedEventArgs e)
    {
        var code = NacaCodeTextBox.Text.Trim();
        try
        {
            _viewModel.GenerateAndAssignNaca4(code);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                $"NACA 4桁翼型の生成に失敗しました:\n{ex.Message}",
                "NACA 生成エラー",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }
}
