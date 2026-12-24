using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using DatabaseManager.AppCore.ViewModels;
using System.ComponentModel;
using System.IO;
using SkiaSharp;

namespace DatabaseManager.Avalonia.Views;

/// <summary>
/// 图像查看器窗口。对应原 WinForms frmImageViewer。
/// </summary>
public partial class ImageViewerWindow : Window
{
    private readonly ImageViewerViewModel? _vm;
    private bool _closed;

    public ImageViewerWindow()
    {
        InitializeComponent();
    }

    public ImageViewerWindow(ImageViewerViewModel vm) : this()
    {
        DataContext = vm;
        _vm = vm;
        if (_vm is not null)
            _vm.PropertyChanged += Vm_PropertyChanged;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        if (_vm is not null)
            _vm.PropertyChanged -= Vm_PropertyChanged;
        ReplaceBitmap(null);
        base.OnClosed(e);
    }

    private void Vm_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ImageViewerViewModel.ImageBytes))
            UpdateImage();
    }

    private void ReplaceBitmap(Bitmap? bitmap)
    {
        var previous = PreviewImage.Source as IDisposable;
        PreviewImage.Source = bitmap;
        previous?.Dispose();
        PreviewPlaceholder.IsVisible = bitmap is null;
    }

    private async void UpdateImage()
    {
        ReplaceBitmap(null);
        var bytes = _vm?.ImageBytes;
        if (_closed || bytes is null || bytes.Length == 0) return;

        try
        {
            var bitmap = await Task.Run(() =>
            {
                using var infoStream = new MemoryStream(bytes, writable: false);
                using var codec = SKCodec.Create(infoStream);
                if (codec is null) throw new InvalidDataException("当前构建无法解码此图片格式或图片内容不完整。");
                if ((long)codec.Info.Width * codec.Info.Height > 32_000_000)
                    throw new InvalidDataException("图片像素超过 3200 万，无法安全预览。");
                using var ms = new MemoryStream(bytes, writable: false);
                return new Bitmap(ms);
            });
            if (_closed || !ReferenceEquals(bytes, _vm?.ImageBytes))
            {
                bitmap.Dispose();
                return;
            }
            ReplaceBitmap(bitmap);
            _vm!.StatusMessage = $"预览成功：{bitmap.PixelSize.Width} × {bitmap.PixelSize.Height} 像素";
        }
        catch (Exception ex)
        {
            if (!_closed && ReferenceEquals(bytes, _vm?.ImageBytes))
                _vm!.StatusMessage = $"预览失败：{ex.Message}";
        }
    }

    private void BtnClose_Click(object? sender, RoutedEventArgs e) => Close();
}
