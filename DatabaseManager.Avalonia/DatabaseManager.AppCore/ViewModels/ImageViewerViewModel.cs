using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DatabaseManager.AppCore.Common;
using System.Text;
using System.IO;

namespace DatabaseManager.AppCore.ViewModels;

/// <summary>
/// 图像查看器 ViewModel（工具菜单）。
/// 对应原 WinForms frmImageViewer：输入十六进制内容，识别格式并预览图片。
/// </summary>
public partial class ImageViewerViewModel : ViewModelBase
{
    [ObservableProperty]
    private string _hexText = string.Empty;

    [ObservableProperty]
    private string _statusMessage = string.Empty;

    [ObservableProperty]
    private string _detectedExtension = string.Empty;

    /// <summary>解码后的图片字节（供视图层生成 Bitmap）。</summary>
    [ObservableProperty]
    private byte[]? _imageBytes;

    private static readonly (byte[] magic, string extension)[] ImageFormats =
    [
        (new byte[] { 0xFF, 0xD8 }, "jpg"),
        (new byte[] { 0x42, 0x4D }, "bmp"),
        (new byte[] { 0x47, 0x49, 0x46 }, "gif"),
        (new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, "png"),
        (new byte[] { 0x49, 0x49, 0x2A, 0x00 }, "tif"),
        (new byte[] { 0x4D, 0x4D, 0x00, 0x2A }, "tif"),
    ];

    private const int MaxImageBytes = 8 * 1024 * 1024;
    private int _revision;

    partial void OnHexTextChanged(string value)
    {
        _revision++;
        ImageBytes = null;
        DetectedExtension = string.Empty;
        StatusMessage = string.IsNullOrWhiteSpace(value) ? "请输入十六进制内容。" : "内容已更改，请重新预览。";
    }

    [RelayCommand]
    private async Task ViewImageAsync()
    {
        ImageBytes = null;
        DetectedExtension = string.Empty;
        if (string.IsNullOrWhiteSpace(HexText))
        {
            StatusMessage = "请输入十六进制内容。";
            return;
        }
        string input = HexText;
        int revision = _revision;
        StatusMessage = "正在解析图片内容…";
        try
        {
            var bytes = await Task.Run(() =>
            {
                if (input.Length > MaxImageBytes * 4 + 2)
                    throw new ArgumentException("输入内容过长（最多 8 MiB 图片数据）。");
                var normalized = new StringBuilder(Math.Min(input.Length, MaxImageBytes * 2 + 2));
                foreach (char c in input)
                {
                    if (char.IsWhiteSpace(c)) continue;
                    if (normalized.Length >= MaxImageBytes * 2 + 2)
                        throw new ArgumentException("图片数据超过 8 MiB。");
                    normalized.Append(c);
                }
                string text = normalized.ToString();
                bool hasPrefix = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                if (hasPrefix) text = text[2..];
                if (text.Length == 0 || text.Length > MaxImageBytes * 2)
                    throw new ArgumentException("图片数据为空或超过 8 MiB。");
                var result = Convert.FromHexString(text);
                // Preserve the original OLE header convention, regardless of optional prefix.
                if (text.StartsWith("15", StringComparison.OrdinalIgnoreCase) && result.Length > 78)
                    result = result[78..];
                return result;
            });
            if (revision != _revision) return;
            DetectedExtension = TryGetExtension(bytes) ?? "未知";
            StatusMessage = $"已识别格式：{DetectedExtension}，正在生成预览…";
            ImageBytes = bytes;
        }
        catch (Exception ex)
        {
            if (revision != _revision) return;
            StatusMessage = $"预览失败：{ex.Message}";
            ImageBytes = null;
            DetectedExtension = string.Empty;
        }
    }

    [RelayCommand]
    private void Clear()
    {
        _revision++;
        HexText = string.Empty;
        ImageBytes = null;
        DetectedExtension = string.Empty;
        StatusMessage = string.Empty;
    }

    private static string? TryGetExtension(byte[] array)
    {
        foreach (var (magic, extension) in ImageFormats)
        {
            if (IsMatch(array, magic))
            {
                // SVG 需要特殊处理：检查 XML 声明后是否含 <svg
                if (extension == "svg") continue;
                return extension;
            }
        }

        // SVG 检测
        var svgSmall = new byte[] { 0x3C, 0x73, 0x76, 0x67 };
        var svgCapital = new byte[] { 0x3C, 0x53, 0x56, 0x47 };
        if (IsMatch(array, svgSmall) || IsMatch(array, svgCapital))
            return "svg";

        // 带 XML 声明的 SVG
        var xmlSmall = new byte[] { 0x3C, 0x3F, 0x78, 0x6D, 0x6C };
        var xmlCapital = new byte[] { 0x3C, 0x3F, 0x58, 0x4D, 0x4C };
        if (IsMatch(array, xmlSmall) || IsMatch(array, xmlCapital))
        {
            int max = Math.Min(1024, array.Length);
            for (int i = 5; i < max; i++)
            {
                if (IsMatch(array, svgSmall, i) || IsMatch(array, svgCapital, i))
                    return "svg";
            }
        }

        return null;
    }

    private static bool IsMatch(byte[] array, byte[] magic, int offset = 0)
    {
        if (offset + magic.Length > array.Length) return false;
        for (int i = 0; i < magic.Length; i++)
            if (array[offset + i] != magic[i]) return false;
        return true;
    }
}
