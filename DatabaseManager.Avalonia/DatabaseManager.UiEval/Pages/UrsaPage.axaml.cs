using System;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Ursa.Controls;

namespace DatabaseManager.UiEval.Pages;

public partial class UrsaPage : UserControl
{
    public UrsaPage()
    {
        InitializeComponent();

        DatePicker.SelectedDate = new DateTime(2026, 12, 4);
        TimePicker.SelectedTime = new TimeSpan(15, 30, 0);
        DateTimePicker.SelectedDate = new DateTime(2026, 12, 4, 15, 30, 0);
    }

    private async void BtnInfo_Click(object? sender, RoutedEventArgs e)
        => await ShowMessageAsync("连接已建立。", "提示", MessageBoxIcon.Information, MessageBoxButton.OK);

    private async void BtnWarning_Click(object? sender, RoutedEventArgs e)
        => await ShowMessageAsync("即将执行更新语句，影响 128 行。是否继续？", "确认执行", MessageBoxIcon.Warning, MessageBoxButton.OKCancel);

    private async void BtnDanger_Click(object? sender, RoutedEventArgs e)
        => await ShowMessageAsync("将永久删除该表，此操作不可撤销。", "危险操作", MessageBoxIcon.Error, MessageBoxButton.YesNo);

    /// <summary>自检模式复用同一路径：显示一个警告确认框。</summary>
    public Task<MessageBoxResult> ShowDemoMessageAsync()
        => ShowMessageAsync("即将执行更新语句，影响 128 行。是否继续？", "确认执行", MessageBoxIcon.Warning, MessageBoxButton.OKCancel);

    private async Task<MessageBoxResult> ShowMessageAsync(string message, string title, MessageBoxIcon icon, MessageBoxButton button)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        var result = owner is null
            ? await MessageBox.ShowAsync(message, title, icon, button)
            : await MessageBox.ShowAsync(owner, message, title, icon, button);

        TxtMessageResult.Text = $"上次返回：{result}";
        return result;
    }
}
