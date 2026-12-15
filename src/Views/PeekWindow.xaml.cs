using System;
using System.Windows;
using System.Windows.Input;
using LiteBrowser.Services;

namespace LiteBrowser.Views;

public partial class PeekWindow : Window
{
    private readonly WebViewEnvironmentService _envService;
    private readonly string _initialUrl;
    private readonly Action<string> _promoteToTabAction;
    private string _currentUrl;

    public PeekWindow(string url, WebViewEnvironmentService envService, Action<string> promoteToTabAction)
    {
        InitializeComponent();
        _initialUrl = url;
        _currentUrl = url;
        _envService = envService;
        _promoteToTabAction = promoteToTabAction;
        UrlLabel.Text = url;

        Loaded += PeekWindow_Loaded;
        Closed += PeekWindow_Closed;
    }

    private async void PeekWindow_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await _envService.InitializeWebViewAsync(PeekWebView, isIncognito: false);
            PeekWebView.CoreWebView2.DocumentTitleChanged += (_, _) =>
            {
                TitleLabel.Text = PeekWebView.CoreWebView2.DocumentTitle;
            };
            PeekWebView.CoreWebView2.SourceChanged += (_, _) =>
            {
                _currentUrl = PeekWebView.CoreWebView2.Source;
                UrlLabel.Text = _currentUrl;
            };
            PeekWebView.CoreWebView2.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                PeekWebView.CoreWebView2.Navigate(args.Uri);
            };
            PeekWebView.CoreWebView2.Navigate(_initialUrl);
        }
        catch (Exception ex)
        {
            TitleLabel.Text = "Lỗi tải xem trước: " + ex.Message;
        }
    }

    private void CopyClean_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(UrlHelper.CleanTrackingUrl(_currentUrl));
    }

    private void PromoteToTab_Click(object sender, RoutedEventArgs e)
    {
        var target = _currentUrl;
        Close();
        _promoteToTabAction(target);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
    }

    private void PeekWindow_Closed(object? sender, EventArgs e)
    {
        try
        {
            PeekWebView.Dispose();
        }
        catch { }
    }
}
