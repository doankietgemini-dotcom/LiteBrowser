using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using LiteBrowser.Services;

namespace LiteBrowser.Views;

public partial class QuickToolPopupWindow : Window
{
    private readonly string _downloadsDir;

    private QuickToolPopupWindow(string downloadsDir)
    {
        InitializeComponent();
        _downloadsDir = downloadsDir;
    }

    public static QuickToolPopupWindow CreateTranslatePopup(string initialText, string downloadsDir)
    {
        var win = new QuickToolPopupWindow(downloadsDir);
        win.PopupTitle.Text = "🌐 Dịch nhanh tại chỗ (0 MB nền)";
        win.TranslatePanel.Visibility = Visibility.Visible;
        win.SourceTextBox.Text = initialText;
        win.Loaded += async (_, _) =>
        {
            if (!string.IsNullOrWhiteSpace(initialText))
            {
                await win.RunTranslationAsync("vi");
            }
            else
            {
                win.SourceTextBox.Focus();
            }
        };
        return win;
    }

    public static QuickToolPopupWindow CreateQrPopup(string cleanUrl, string downloadsDir)
    {
        var win = new QuickToolPopupWindow(downloadsDir);
        win.PopupTitle.Text = "📱 Quét mã QR mở trên điện thoại";
        win.QrPanel.Visibility = Visibility.Visible;
        win.QrTextInput.Text = cleanUrl;
        win.QrImageView.Source = PageToolsService.GenerateQrCodeImage(cleanUrl);
        return win;
    }

    private async System.Threading.Tasks.Task RunTranslationAsync(string targetLang)
    {
        var src = SourceTextBox.Text.Trim();
        if (string.IsNullOrEmpty(src))
        {
            TranslatedTextBox.Text = "Hãy bôi đen chữ trên trang web hoặc nhập/dán nội dung vào ô phía trên.";
            return;
        }

        TranslatedTextBox.Text = "Đang dịch...";
        var (ok, translated, dir) = await PageToolsService.TranslateTextAsync(src, targetLang);
        TranslatedTextBox.Text = translated;
        if (ok && !string.IsNullOrEmpty(dir))
        {
            LangDirectionLabel.Text = $"Ngôn ngữ: {dir}";
        }
    }

    private async void TranslateToVi_Click(object sender, RoutedEventArgs e) => await RunTranslationAsync("vi");
    private async void TranslateToEn_Click(object sender, RoutedEventArgs e) => await RunTranslationAsync("en");

    private void CopyTranslated_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(TranslatedTextBox.Text))
        {
            Clipboard.SetText(TranslatedTextBox.Text);
            CopyTranslatedBtn.Content = "✅ Đã Copy!";
        }
    }

    private void QrTextInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (QrPanel.Visibility == Visibility.Visible)
        {
            QrImageView.Source = PageToolsService.GenerateQrCodeImage(QrTextInput.Text);
        }
    }

    private void CopyQrText_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(QrTextInput.Text);
    }

    private void SaveQrPng_Click(object sender, RoutedEventArgs e)
    {
        if (QrImageView.Source is BitmapSource bmp)
        {
            Directory.CreateDirectory(_downloadsDir);
            var outPath = Path.Combine(_downloadsDir, $"QR_{DateTime.Now:yyyyMMdd_HHmmss}.png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            using var fs = File.Create(outPath);
            encoder.Save(fs);
            PopupTitle.Text = $"✅ Đã lưu vào Downloads\\{Path.GetFileName(outPath)}";
        }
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
}
