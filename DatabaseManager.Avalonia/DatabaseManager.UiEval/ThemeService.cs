using Avalonia;
using Avalonia.Platform;
using Avalonia.Styling;
using Semi.Avalonia;

namespace DatabaseManager.UiEval;

internal sealed record ThemeOption(string DisplayName, string Key, ThemeVariant Variant, bool IsSystem, bool IsHighContrast);

/// <summary>
/// Semi 主题清单与切换：Light / Dark + 四套高对比预设（Aquatic / Desert / Dusk / NightSky）。
/// 高对比预设里 Aquatic/Dusk/NightSky 继承 Dark，Desert 继承 Light。
/// </summary>
internal static class ThemeService
{
    public static readonly ThemeOption System = new("跟随系统", "System", ThemeVariant.Default, true, false);

    public static readonly ThemeOption[] Options =
    {
        System,
        new("浅色 Light", "Light", ThemeVariant.Light, false, false),
        new("深色 Dark", "Dark", ThemeVariant.Dark, false, false),
        new("高对比 Aquatic", "Aquatic", SemiTheme.Aquatic, false, true),
        new("高对比 Desert", "Desert", SemiTheme.Desert, false, true),
        new("高对比 Dusk", "Dusk", SemiTheme.Dusk, false, true),
        new("高对比 NightSky", "NightSky", SemiTheme.NightSky, false, true),
    };

    /// <summary>自检/截图覆盖的 6 个具体主题（不含跟随系统）。</summary>
    public static readonly ThemeOption[] ConcreteOptions = Options[1..];

    public static void Apply(ThemeOption option)
    {
        if (Application.Current is null)
            return;

        Application.Current.RequestedThemeVariant = Resolve(option);
    }

    /// <summary>解析「跟随系统」：系统开启高对比时映射到 Semi 高对比预设。</summary>
    public static ThemeVariant Resolve(ThemeOption option)
    {
        if (!option.IsSystem)
            return option.Variant;

        var colors = Application.Current?.PlatformSettings?.GetColorValues();
        bool dark = colors?.ThemeVariant == PlatformThemeVariant.Dark;

        if (colors?.ContrastPreference == ColorContrastPreference.High)
            return dark ? SemiTheme.NightSky : SemiTheme.Desert;

        return dark ? ThemeVariant.Dark : ThemeVariant.Light;
    }
}
