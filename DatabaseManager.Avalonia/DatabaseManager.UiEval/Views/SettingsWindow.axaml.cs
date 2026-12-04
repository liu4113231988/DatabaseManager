using System;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DatabaseManager.AppCore.Services;

namespace DatabaseManager.UiEval.Views;

/// <summary>
/// 从主应用迁移的设置窗口样例：仅把 atom: 控件换成标准控件，业务逻辑保持不变。
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly IAppSettingsService _settingsService = null!;

    public SettingsWindow()
    {
        InitializeComponent();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close();
                e.Handled = true;
            }
        };
    }

    public SettingsWindow(IAppSettingsService settingsService)
        : this()
    {
        _settingsService = settingsService;
        LoadValues(settingsService.Settings);
    }

    public bool Saved { get; private set; }

    private void LoadValues(AppSettings settings)
    {
        if (!SelectByTag(CmbTheme, settings.ThemeMode) && CmbTheme.ItemCount > 0)
            CmbTheme.SelectedIndex = 0;
        SelectFontScale(settings.FontScale);
        ChkDeleteConfirm.IsChecked = settings.RequireDeleteNameConfirmation;
        ChkAutoSaveSession.IsChecked = settings.AutoSaveSession;
        ChkDangerousConfirm.IsChecked = settings.ConfirmDangerousSql;
        TxtMaxRows.Text = settings.QueryResultMaxRows.ToString(CultureInfo.InvariantCulture);
        TxtCommandTimeout.Text = settings.QueryCommandTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
    }

    private void SelectFontScale(double scale)
    {
        for (int i = CmbFontScale.ItemCount - 1; i >= 0; i--)
        {
            if (CmbFontScale.Items[i] is ComboBoxItem { Name: "custom-font-scale" })
                CmbFontScale.Items.RemoveAt(i);
        }

        string tag = scale.ToString(CultureInfo.InvariantCulture);
        if (SelectByTag(CmbFontScale, tag))
            return;

        var custom = new ComboBoxItem
        {
            Name = "custom-font-scale",
            Content = $"自定义 ({scale * 100:0.#}%)",
            Tag = tag,
        };
        CmbFontScale.Items.Add(custom);
        CmbFontScale.SelectedItem = custom;
    }

    private void BtnSave_Click(object? sender, RoutedEventArgs e)
    {
        var settings = _settingsService.Settings;

        settings.ThemeMode = ReadTag(CmbTheme) ?? ThemeModes.System;
        settings.FontScale = ReadNumber(CmbFontScale, settings.FontScale);
        settings.RequireDeleteNameConfirmation = ChkDeleteConfirm.IsChecked == true;
        settings.AutoSaveSession = ChkAutoSaveSession.IsChecked == true;
        settings.ConfirmDangerousSql = ChkDangerousConfirm.IsChecked == true;
        settings.QueryResultMaxRows = (int)ParseNumber(TxtMaxRows.Text, settings.QueryResultMaxRows, 1000, 1_000_000);
        settings.QueryCommandTimeoutSeconds = (int)ParseNumber(TxtCommandTimeout.Text, settings.QueryCommandTimeoutSeconds, 0, 3600);
        settings.Normalize();

        _settingsService.Save();
        Saved = true;
        Close();
    }

    private void BtnReset_Click(object? sender, RoutedEventArgs e)
    {
        LoadValues(new AppSettings());
    }

    private void BtnCancel_Click(object? sender, RoutedEventArgs e) => Close();

    private static bool SelectByTag(ComboBox comboBox, string tag)
    {
        for (int i = 0; i < comboBox.ItemCount; i++)
        {
            if (comboBox.Items[i] is ComboBoxItem item
                && string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                comboBox.SelectedIndex = i;
                return true;
            }
        }
        return false;
    }

    private static string? ReadTag(ComboBox comboBox)
        => (comboBox.SelectedItem as ComboBoxItem)?.Tag?.ToString();

    private static double ReadNumber(ComboBox comboBox, double fallback)
        => double.TryParse(ReadTag(comboBox), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? value
            : fallback;

    private static double ParseNumber(string? text, double fallback, double min, double max)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            ? Math.Clamp(value, min, max)
            : fallback;
}
