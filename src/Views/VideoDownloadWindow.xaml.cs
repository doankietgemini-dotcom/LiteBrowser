using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiteBrowser.Services;

namespace LiteBrowser.Views;

public partial class VideoDownloadWindow : Window
{
    private readonly VideoDownloaderService _videoService;
    private readonly Action<string, VideoQualityPreset> _onStartYtDlp;
    private readonly Action<string> _onStartDirect;

    public VideoDownloadWindow(
        string currentUrl,
        List<DetectedPageMedia> directMedia,
        VideoDownloaderService videoService,
        Action<string, VideoQualityPreset> onStartYtDlp,
        Action<string> onStartDirect)
    {
        InitializeComponent();
        _videoService = videoService;
        _onStartYtDlp = onStartYtDlp;
        _onStartDirect = onStartDirect;

        UrlBox.Text = currentUrl;
        DirectMediaList.ItemsSource = directMedia;
        if (directMedia.Count == 0)
        {
            DirectHeader.Text = "Không có link .mp4 trực tiếp trên trang (hãy dùng 4 nút yt-dlp phía trên cho YouTube/TikTok/FB):";
        }

        RefreshToolsStatus();
    }

    private void RefreshToolsStatus()
    {
        if (_videoService.AreVideoToolsReady)
        {
            ToolsStatusTitle.Text = "✅ Bộ công cụ yt-dlp + ffmpeg đã sẵn sàng trên ổ D";
            ToolsStatusTitle.Foreground = new SolidColorBrush(Color.FromRgb(52, 211, 153));
            ToolsStatusDetail.Text = "Lưu tại D:\\03_Du-An\\LiteBrowser\\Data\\Tools (chỉ chạy đúng lúc bấm tải).";
            InstallToolsBtn.Content = "🔄 Cập nhật";
        }
        else if (_videoService.IsYtDlpReady)
        {
            ToolsStatusTitle.Text = "⚠ Đã có yt-dlp, thiếu ffmpeg (cần để ghép 1080p/4K & tách MP3)";
            ToolsStatusTitle.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            ToolsStatusDetail.Text = "Bấm nút bên phải để tải tự động vào Data\\Tools.";
            InstallToolsBtn.Content = "⬇ Cài đủ bộ";
        }
        else
        {
            ToolsStatusTitle.Text = "⚠ Chưa cài bộ công cụ yt-dlp + ffmpeg (chỉ cần bấm cài 1 lần)";
            ToolsStatusTitle.Foreground = new SolidColorBrush(Color.FromRgb(251, 191, 36));
            ToolsStatusDetail.Text = "Bấm nút bên phải để tự tải bản chính chủ vào ổ D (không rác ổ C).";
            InstallToolsBtn.Content = "⬇ Cài tự động";
        }
    }

    private async void InstallToolsBtn_Click(object sender, RoutedEventArgs e)
    {
        InstallToolsBtn.IsEnabled = false;
        var progress = new Progress<string>(msg => ToolsStatusDetail.Text = msg);
        try
        {
            await _videoService.InstallOrUpdateToolsAsync(progress);
            RefreshToolsStatus();
        }
        catch (Exception ex)
        {
            ToolsStatusDetail.Text = $"Lỗi tải công cụ: {ex.Message}";
        }
        finally
        {
            InstallToolsBtn.IsEnabled = true;
        }
    }

    private void StartPreset(VideoQualityPreset preset)
    {
        var url = UrlBox.Text.Trim();
        if (string.IsNullOrEmpty(url)) return;

        if (!_videoService.IsYtDlpReady)
        {
            ToolsStatusDetail.Text = "⚠ Hãy bấm nút '⬇ Cài tự động' ở trên trước khi tải bằng yt-dlp!";
            return;
        }

        _onStartYtDlp(url, preset);
        Close();
    }

    private void BestMp4_Click(object sender, RoutedEventArgs e) => StartPreset(VideoQualityPreset.BestMp4);
    private void Mp4_1080_Click(object sender, RoutedEventArgs e) => StartPreset(VideoQualityPreset.Mp4_1080p);
    private void Mp4_720_Click(object sender, RoutedEventArgs e) => StartPreset(VideoQualityPreset.Mp4_720p);
    private void AudioMp3_Click(object sender, RoutedEventArgs e) => StartPreset(VideoQualityPreset.AudioMp3);

    private void DirectDownload_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string mediaUrl } && !string.IsNullOrWhiteSpace(mediaUrl))
        {
            _onStartDirect(mediaUrl);
            Close();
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
