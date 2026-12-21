using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using PlaneDesign.Core.Models;
using PlaneDesign.Core.Weight;

namespace PlaneDesign.App.Dialogs;

public partial class WeightItemsDialog : Window
{
    private readonly List<WeightItem> _items;
    private readonly double _foamDensityGPerCm3;
    private readonly bool _isAutonomous;
    private readonly PropulsionLayout _initialLayout;
    private readonly bool _initialIsMultiEngine;
    private bool _isUpdatingUi;

    public WeightSettings? ResultWeightSettings { get; private set; }

    public WeightItemsDialog(WeightSettings initialSettings)
    {
        ArgumentNullException.ThrowIfNull(initialSettings);

        _foamDensityGPerCm3 = initialSettings.FoamDensityGPerCm3;
        _isAutonomous = initialSettings.IsAutonomous;
        _initialLayout = initialSettings.PropulsionLayout;
        _initialIsMultiEngine = initialSettings.IsMultiEngine;
        _items = initialSettings.CustomItems?.ToList() ?? [];

        InitializeComponent();

        _isUpdatingUi = true;
        SelectLayoutComboBox(initialSettings.PropulsionLayout);
        _isUpdatingUi = false;

        UpdateTemplateInputVisibility();
        RefreshListBox(selectIndex: _items.Count > 0 ? 0 : -1);
    }

    private PropulsionLayout GetSelectedLayout()
    {
        var tag = (LayoutComboBox.SelectedItem as ComboBoxItem)?.Tag as string;
        return Enum.TryParse<PropulsionLayout>(tag, out var layout)
            ? layout
            : PropulsionLayout.Single;
    }

    private void SelectLayoutComboBox(PropulsionLayout layout)
    {
        var tag = layout.ToString();
        foreach (var obj in LayoutComboBox.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Tag as string, tag, StringComparison.Ordinal))
            {
                LayoutComboBox.SelectedItem = item;
                return;
            }
        }

        LayoutComboBox.SelectedIndex = 0;
    }

    private void LayoutComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        UpdateTemplateInputVisibility();
    }

    private void UpdateTemplateInputVisibility()
    {
        var layout = GetSelectedLayout();
        switch (layout)
        {
            case PropulsionLayout.Single:
                PrimaryXLabel.Text = "モーター X:";
                PrimaryYPanel.Visibility = Visibility.Collapsed;
                SecondaryPanel.Visibility = Visibility.Collapsed;
                CoaxialPanel.Visibility = Visibility.Collapsed;
                break;
            case PropulsionLayout.TwinWingMounted:
                PrimaryXLabel.Text = "モーター X:";
                PrimaryYPanel.Visibility = Visibility.Visible;
                SecondaryPanel.Visibility = Visibility.Collapsed;
                CoaxialPanel.Visibility = Visibility.Collapsed;
                break;
            case PropulsionLayout.TwinPushPull:
                PrimaryXLabel.Text = "前 X:";
                PrimaryYPanel.Visibility = Visibility.Collapsed;
                SecondaryPanel.Visibility = Visibility.Visible;
                CoaxialPanel.Visibility = Visibility.Collapsed;
                break;
            case PropulsionLayout.TwinCoaxial:
                PrimaryXLabel.Text = "同軸 X:";
                PrimaryYPanel.Visibility = Visibility.Collapsed;
                SecondaryPanel.Visibility = Visibility.Collapsed;
                CoaxialPanel.Visibility = Visibility.Visible;
                break;
        }
    }

    private void LoadTemplateButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var layout = GetSelectedLayout();
            var primaryX = ParseFinite(PrimaryXTextBox.Text, "モーター X");
            var primaryY = layout == PropulsionLayout.TwinWingMounted
                ? ParseFinite(PrimaryYTextBox.Text, "モーター Y")
                : 0.0;
            var primaryZ = ParseFinite(PrimaryZTextBox.Text, "モーター Z");
            var commonX = ParseFinite(CommonXTextBox.Text, "共通メカ X");
            var commonZ = ParseFinite(CommonZTextBox.Text, "共通メカ Z");

            var primary = new Point3D(primaryX, primaryY, primaryZ);
            var common = new Point3D(commonX, 0.0, commonZ);

            IReadOnlyList<WeightItem> templateItems;
            if (layout == PropulsionLayout.Single)
            {
                templateItems = WeightAndInertiaCalculator.CreateSingleEngineElectronicsTemplate(primary, common);
            }
            else if (layout == PropulsionLayout.TwinPushPull)
            {
                var secondaryX = ParseFinite(SecondaryXTextBox.Text, "後モーター X");
                var secondaryZ = ParseFinite(SecondaryZTextBox.Text, "後モーター Z");
                templateItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
                    layout,
                    primary,
                    secondaryMotorCgMm: new Point3D(secondaryX, 0.0, secondaryZ),
                    commonCgMm: common);
            }
            else if (layout == PropulsionLayout.TwinCoaxial)
            {
                var offsetX = ParseFinite(CoaxialOffsetXTextBox.Text, "軸方向オフセット ΔX");
                templateItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
                    layout,
                    primary,
                    coaxialOffsetXMm: offsetX,
                    commonCgMm: common);
            }
            else
            {
                templateItems = WeightAndInertiaCalculator.CreateTwinEngineElectronicsTemplate(
                    layout,
                    primary,
                    commonCgMm: common);
            }

            _items.RemoveAll(static item => WeightAndInertiaCalculator.IsElectronicsCategory(item.Category));
            _items.AddRange(templateItems);
            RefreshListBox(selectIndex: _items.Count > 0 ? 0 : -1);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"テンプレートの読込に失敗しました:\n{ex.Message}", "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AddItemButton_Click(object sender, RoutedEventArgs e)
    {
        var item = new WeightItem(
            Id: Guid.NewGuid(),
            Name: $"Item {_items.Count + 1}",
            Category: "Electronics",
            MassGrams: 10.0,
            Quantity: 1,
            CenterOfGravityMm: Point3D.Zero);
        _items.Add(item);
        RefreshListBox(selectIndex: _items.Count - 1);
    }

    private void RemoveItemButton_Click(object sender, RoutedEventArgs e)
    {
        var index = ItemsListBox.SelectedIndex;
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        _items.RemoveAt(index);
        var nextIndex = _items.Count == 0 ? -1 : Math.Min(index, _items.Count - 1);
        RefreshListBox(selectIndex: nextIndex);
    }

    private void ClearItemsButton_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0)
        {
            return;
        }

        var confirm = MessageBox.Show(this, "すべての重量項目をクリアしますか？", "確認", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _items.Clear();
        RefreshListBox(selectIndex: -1);
    }

    private void ItemsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi)
        {
            return;
        }

        LoadSelectedItemIntoEditor();
    }

    private void LoadSelectedItemIntoEditor()
    {
        _isUpdatingUi = true;
        try
        {
            var index = ItemsListBox.SelectedIndex;
            if (index < 0 || index >= _items.Count)
            {
                EditorGrid.IsEnabled = false;
                NameTextBox.Text = string.Empty;
                CategoryComboBox.Text = string.Empty;
                MassTextBox.Text = string.Empty;
                QuantityTextBox.Text = string.Empty;
                CgXTextBox.Text = string.Empty;
                CgYTextBox.Text = string.Empty;
                CgZTextBox.Text = string.Empty;
                return;
            }

            EditorGrid.IsEnabled = true;
            var item = _items[index];
            NameTextBox.Text = item.Name;
            CategoryComboBox.Text = item.Category;
            MassTextBox.Text = item.MassGrams.ToString("0.###", CultureInfo.InvariantCulture);
            QuantityTextBox.Text = item.Quantity.ToString(CultureInfo.InvariantCulture);
            CgXTextBox.Text = item.CenterOfGravityMm.X.ToString("0.##", CultureInfo.InvariantCulture);
            CgYTextBox.Text = item.CenterOfGravityMm.Y.ToString("0.##", CultureInfo.InvariantCulture);
            CgZTextBox.Text = item.CenterOfGravityMm.Z.ToString("0.##", CultureInfo.InvariantCulture);
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void EditorField_Changed(object sender, EventArgs e)
    {
        if (_isUpdatingUi)
        {
            return;
        }

        var index = ItemsListBox.SelectedIndex;
        if (index < 0 || index >= _items.Count)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(NameTextBox.Text) ||
            string.IsNullOrWhiteSpace(CategoryComboBox.Text) ||
            !TryParseNonNegative(MassTextBox.Text, out var mass) ||
            !int.TryParse(QuantityTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var qty) || qty < 0 ||
            !TryParseFinite(CgXTextBox.Text, out var cgX) ||
            !TryParseFinite(CgYTextBox.Text, out var cgY) ||
            !TryParseFinite(CgZTextBox.Text, out var cgZ))
        {
            return;
        }

        var old = _items[index];
        var massChanged = Math.Abs(old.MassGrams - mass) > 1e-9;
        var updated = old with
        {
            Name = NameTextBox.Text.Trim(),
            Category = CategoryComboBox.Text.Trim(),
            MassGrams = mass,
            Quantity = qty,
            CenterOfGravityMm = new Point3D(cgX, cgY, cgZ),
            MinMassGrams = massChanged ? null : old.MinMassGrams,
            MaxMassGrams = massChanged ? null : old.MaxMassGrams
        };

        _items[index] = updated;
        _isUpdatingUi = true;
        try
        {
            ItemsListBox.Items[index] = FormatItemRow(updated);
        }
        finally
        {
            _isUpdatingUi = false;
        }

        UpdateSummary();
    }

    private void RefreshListBox(int selectIndex)
    {
        _isUpdatingUi = true;
        try
        {
            ItemsListBox.Items.Clear();
            foreach (var item in _items)
            {
                ItemsListBox.Items.Add(FormatItemRow(item));
            }

            if (selectIndex >= 0 && selectIndex < _items.Count)
            {
                ItemsListBox.SelectedIndex = selectIndex;
            }
            else
            {
                ItemsListBox.SelectedIndex = -1;
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }

        LoadSelectedItemIntoEditor();
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        var totalMass = 0.0;
        var mx = 0.0;
        var my = 0.0;
        var mz = 0.0;

        foreach (var item in _items)
        {
            var sub = item.MassGrams * item.Quantity;
            totalMass += sub;
            mx += sub * item.CenterOfGravityMm.X;
            my += sub * item.CenterOfGravityMm.Y;
            mz += sub * item.CenterOfGravityMm.Z;
        }

        var cgX = totalMass > 1e-9 ? mx / totalMass : 0.0;
        var cgY = totalMass > 1e-9 ? my / totalMass : 0.0;
        var cgZ = totalMass > 1e-9 ? mz / totalMass : 0.0;

        SummaryTextBlock.Text = string.Create(
            CultureInfo.InvariantCulture,
            $"項目数: {_items.Count} | 合計: {totalMass:F1} g | CG: ({cgX:F1}, {cgY:F1}, {cgZ:F1}) mm");
    }

    private static string FormatItemRow(WeightItem item) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"{item.Name,-20} [{item.Category}] {item.MassGrams:F1}g×{item.Quantity} @({item.CenterOfGravityMm.X:0.#},{item.CenterOfGravityMm.Y:0.#},{item.CenterOfGravityMm.Z:0.#})");

    private bool TryValidateAndCommitSelectedEditor(out string? errorMessage)
    {
        errorMessage = null;
        var index = ItemsListBox.SelectedIndex;
        if (index < 0 || index >= _items.Count)
        {
            return true;
        }

        var name = NameTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            errorMessage = "選択中項目の名称を入力してください。";
            return false;
        }

        var category = CategoryComboBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(category))
        {
            errorMessage = "選択中項目のカテゴリを入力してください。";
            return false;
        }

        if (!TryParseNonNegative(MassTextBox.Text, out var mass))
        {
            errorMessage = "選択中項目の単重 (g) は 0 以上の有効な数値である必要があります。";
            return false;
        }

        if (!int.TryParse(QuantityTextBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var qty) || qty < 0)
        {
            errorMessage = "選択中項目の数量は 0 以上の整数である必要があります。";
            return false;
        }

        if (!TryParseFinite(CgXTextBox.Text, out var cgX))
        {
            errorMessage = "選択中項目の重心 X (mm) は有効な数値である必要があります。";
            return false;
        }

        if (!TryParseFinite(CgYTextBox.Text, out var cgY))
        {
            errorMessage = "選択中項目の重心 Y (mm) は有効な数値である必要があります。";
            return false;
        }

        if (!TryParseFinite(CgZTextBox.Text, out var cgZ))
        {
            errorMessage = "選択中項目の重心 Z (mm) は有効な数値である必要があります。";
            return false;
        }

        var old = _items[index];
        var massChanged = Math.Abs(old.MassGrams - mass) > 1e-9;
        var updated = old with
        {
            Name = name,
            Category = category,
            MassGrams = mass,
            Quantity = qty,
            CenterOfGravityMm = new Point3D(cgX, cgY, cgZ),
            MinMassGrams = massChanged ? null : old.MinMassGrams,
            MaxMassGrams = massChanged ? null : old.MaxMassGrams
        };

        _items[index] = updated;
        _isUpdatingUi = true;
        try
        {
            ItemsListBox.Items[index] = FormatItemRow(updated);
        }
        finally
        {
            _isUpdatingUi = false;
        }

        UpdateSummary();
        return true;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (!TryValidateAndCommitSelectedEditor(out var editorError))
            {
                MessageBox.Show(this, editorError, "入力エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            var layout = GetSelectedLayout();
            var isMultiEngine = layout == _initialLayout
                ? _initialIsMultiEngine
                : layout != PropulsionLayout.Single;
            var settings = new WeightSettings(
                FoamDensityGPerCm3: _foamDensityGPerCm3,
                IsMultiEngine: isMultiEngine,
                IsAutonomous: _isAutonomous,
                CustomItems: _items.Count == 0 ? null : _items.ToArray(),
                PropulsionLayout: layout);
            settings.Validate();

            ResultWeightSettings = settings;
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"重量設定の検証に失敗しました:\n{ex.Message}", "検証エラー", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static double ParseFinite(string text, string fieldName)
    {
        if (!TryParseFinite(text, out var value))
        {
            throw new FormatException($"{fieldName} は有効な数値である必要があります: '{text}'");
        }

        return value;
    }

    private static bool TryParseFinite(string text, out double value) =>
        double.TryParse(text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
        double.IsFinite(value);

    private static bool TryParseNonNegative(string text, out double value) =>
        TryParseFinite(text, out value) && value >= 0.0;
}
