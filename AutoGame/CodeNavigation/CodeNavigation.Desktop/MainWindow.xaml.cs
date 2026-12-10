using Microsoft.Win32;
using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using System.Windows;

namespace CodeNavigation.Desktop;

public partial class MainWindow : Window
{
    private readonly Uri _applicationUri;
    private readonly Queue<string> _pendingMessages = new();
    private bool _pageLoaded;

    public MainWindow(Uri applicationUri)
    {
        InitializeComponent();
        _applicationUri = applicationUri;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await Browser.EnsureCoreWebView2Async();
            Browser.CoreWebView2.NavigationStarting += (_, _) => _pageLoaded = false;
            Browser.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            Browser.Source = _applicationUri;
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"Blazor画面を表示できませんでした。\n\n{exception.Message}",
                "CodeNavigation",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Close();
        }
    }

    private async void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess)
        {
            MessageBox.Show(
                $"Blazor画面を読み込めませんでした。\n\n{e.WebErrorStatus}",
                "CodeNavigation",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            return;
        }

        _pageLoaded = true;
        while (_pendingMessages.TryDequeue(out var pendingMessage))
        {
            await ExecuteMessageAsync(pendingMessage);
        }
    }

    private async void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "解析するフォルダーを選択",
            Multiselect = false
        };

        if (dialog.ShowDialog(this) == true)
        {
            await SendToPageAsync(new { type = "folder-selected", path = dialog.FolderName });
        }
    }

    private void OnWindowPreviewDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnWindowPreviewDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)
            || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            await SendStatusAsync("エクスプローラーからフォルダーをドロップしてください。");
            return;
        }

        if (paths.Length != 1 || !Directory.Exists(paths[0]))
        {
            await SendStatusAsync("解析するフォルダーを1つドロップしてください。");
            return;
        }

        await SendToPageAsync(new { type = "folder-selected", path = paths[0] });
    }

    private Task SendStatusAsync(string message)
    {
        return SendToPageAsync(new { type = "status", message });
    }

    private async Task SendToPageAsync(object message)
    {
        var json = JsonSerializer.Serialize(message);
        if (Browser.CoreWebView2 is null || !_pageLoaded)
        {
            _pendingMessages.Enqueue(json);
            return;
        }

        await ExecuteMessageAsync(json);
    }

    private Task<string> ExecuteMessageAsync(string json)
    {
        return Browser.CoreWebView2.ExecuteScriptAsync($"window.codeNavigation.receiveMessage({json});");
    }
}
