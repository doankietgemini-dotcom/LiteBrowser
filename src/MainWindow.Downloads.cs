using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using LiteBrowser.Helpers;
using LiteBrowser.Models;
using LiteBrowser.Services;
using LiteBrowser.Views;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Wpf.Ui.Controls;

namespace LiteBrowser;

public partial class MainWindow
{
    // --- Downloads Drawer, Top Progress Ring & Folder Picker ---
    private bool _hasUnseenCompletedDownload;

    private void UpdateDownloadsTopIndicator(bool justCompleted = false)
    {
        if (DownloadsRingTrack == null || DownloadsRingArc == null || DownloadsDoneDot == null) return;

        if (justCompleted && (_activeDrawerMode != "downloads" || RightDrawerBorder.Visibility != Visibility.Visible))
        {
            _hasUnseenCompletedDownload = true;
        }

        var active = _downloads.Where(d => d.CanCancel).ToList();
        if (active.Count > 0)
        {
            double avgPct = Math.Clamp(active.Average(d => d.ProgressPercent), 4, 99.5);
            DownloadsRingTrack.Visibility = Visibility.Visible;
            DownloadsRingArc.Visibility = Visibility.Visible;
            DownloadsRingArc.Data = BuildCircularProgressGeometry(15, 15, 13.5, avgPct);
            DownloadsDoneDot.Visibility = Visibility.Collapsed;
            DownloadsTopBtn.ToolTip = $"Đang tải {active.Count} tệp ({avgPct:F0}%) — Bấm để xem (Ctrl+J)";
        }
        else
        {
            DownloadsRingTrack.Visibility = Visibility.Collapsed;
            DownloadsRingArc.Visibility = Visibility.Collapsed;
            DownloadsDoneDot.Visibility = _hasUnseenCompletedDownload ? Visibility.Visible : Visibility.Collapsed;
            DownloadsTopBtn.ToolTip = _hasUnseenCompletedDownload
                ? "Có tệp vừa tải xong! Bấm để mở Quản lý Tải xuống (Ctrl+J)"
                : "Quản lý Tải xuống (Ctrl+J)";
        }
    }

    private void ClearDownloadsCompletionDot()
    {
        _hasUnseenCompletedDownload = false;
        if (DownloadsDoneDot != null) DownloadsDoneDot.Visibility = Visibility.Collapsed;
        UpdateDownloadsTopIndicator();
    }

    private static Geometry BuildCircularProgressGeometry(double cx, double cy, double radius, double percent)
    {
        double angle = Math.Clamp(percent, 1, 99.9) * 3.6;
        double startRad = -Math.PI / 2.0;
        double endRad = startRad + angle * Math.PI / 180.0;

        var startPt = new Point(cx + radius * Math.Cos(startRad), cy + radius * Math.Sin(startRad));
        var endPt = new Point(cx + radius * Math.Cos(endRad), cy + radius * Math.Sin(endRad));
        bool isLargeArc = angle > 180.0;

        var fig = new PathFigure { StartPoint = startPt, IsClosed = false };
        fig.Segments.Add(new ArcSegment(endPt, new Size(radius, radius), 0, isLargeArc, SweepDirection.Clockwise, true));
        return new PathGeometry(new[] { fig });
    }

    private void OpenDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dir = string.IsNullOrWhiteSpace(_storage.Settings.DownloadsDirectory)
            ? PortablePaths.DefaultDownloadsDir
            : _storage.Settings.DownloadsDirectory;
        Directory.CreateDirectory(dir);
        OpenFileOrFolderWithExplorer(dir);
    }

    private void BrowseDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Chọn thư mục lưu tệp tải xuống (Downloads)",
            InitialDirectory = Directory.Exists(_storage.Settings.DownloadsDirectory)
                ? _storage.Settings.DownloadsDirectory
                : PortablePaths.DefaultDownloadsDir
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            _storage.Settings.DownloadsDirectory = dlg.FolderName;
            _storage.SaveSettings();
            if (SettingDownloadsPathText != null) SettingDownloadsPathText.Text = dlg.FolderName;
            ShowToast($"📁 Đã đổi thư mục tải xuống sang: {dlg.FolderName}");
        }
    }

    private void ResetDownloadsFolder_Click(object sender, RoutedEventArgs e)
    {
        _storage.Settings.DownloadsDirectory = PortablePaths.DefaultDownloadsDir;
        _storage.SaveSettings();
        if (SettingDownloadsPathText != null) SettingDownloadsPathText.Text = PortablePaths.DefaultDownloadsDir;
        ShowToast($"↺ Đã đặt lại thư mục tải xuống về mặc định: {PortablePaths.DefaultDownloadsDir}");
    }

    private void ClearFinishedDownloads_Click(object sender, RoutedEventArgs e)
    {
        var done = _downloads.Where(d => !d.CanCancel).ToList();
        foreach (var d in done) _downloads.Remove(d);
        ClearDownloadsCompletionDot();
    }

    private void DownloadItemOpen_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTaskItem item })
        {
            if (!string.IsNullOrEmpty(item.TargetPath) && File.Exists(item.TargetPath))
                OpenFileOrFolderWithExplorer(item.TargetPath);
            else
                OpenDownloadsFolder_Click(sender, e);
        }
    }

    private void DownloadItemRevealFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTaskItem item })
        {
            if (!string.IsNullOrEmpty(item.TargetPath) && File.Exists(item.TargetPath))
            {
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"/select,\"{item.TargetPath}\"",
                        UseShellExecute = true
                    });
                    return;
                }
                catch { }
            }
            OpenDownloadsFolder_Click(sender, e);
        }
    }

    private void DownloadItemCancel_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DownloadTaskItem item })
        {
            item.CancelAction?.Invoke();
            UpdateDownloadsTopIndicator();
        }
    }

}
