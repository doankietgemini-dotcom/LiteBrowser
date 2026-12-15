using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using LiteBrowser.Models;
using LiteBrowser.Services;
using Microsoft.Win32;

namespace LiteBrowser.Views;

public partial class ProfileEditorDialog : Window
{
    public string ResultName { get; private set; } = "";
    public string ResultSubtitle { get; private set; } = "";
    public string ResultAccentHex { get; private set; } = "#4F46E5";
    public string? SelectedNewAvatarPath { get; private set; }
    public bool ClearExistingAvatar { get; private set; }

    public ProfileEditorDialog(BrowserProfile? editingProfile = null)
    {
        InitializeComponent();

        if (editingProfile != null)
        {
            DialogTitleText.Text = "✏ Chỉnh sửa hồ sơ";
            NameTextBox.Text = editingProfile.Name;
            SubtitleTextBox.Text = editingProfile.Subtitle;
            ResultAccentHex = string.IsNullOrWhiteSpace(editingProfile.AccentHex) ? "#4F46E5" : editingProfile.AccentHex;

            if (editingProfile.AvatarImage != null)
            {
                AvatarImageBrush.ImageSource = editingProfile.AvatarImage;
                AvatarImageCircle.Visibility = Visibility.Visible;
                AvatarLetterText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            DialogTitleText.Text = "＋ Tạo hồ sơ mới";
            NameTextBox.Text = "";
            SubtitleTextBox.Text = "";
        }

        BuildColorSwatches();
        ApplyPreviewColor(ResultAccentHex);
        UpdatePreviewLetter();

        Loaded += (_, _) =>
        {
            NameTextBox.Focus();
            NameTextBox.SelectAll();
        };
    }

    private void BuildColorSwatches()
    {
        ColorSwatchesPanel.Children.Clear();
        foreach (var hex in ProfileManagerService.PresetAccentColors)
        {
            var colorHex = hex;
            var btn = new Button
            {
                Width = 28,
                Height = 28,
                Margin = new Thickness(0, 0, 8, 4),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Content = new Ellipse
                {
                    Width = 24,
                    Height = 24,
                    Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(colorHex)!,
                    Stroke = colorHex.Equals(ResultAccentHex, StringComparison.OrdinalIgnoreCase) ? Brushes.White : Brushes.Transparent,
                    StrokeThickness = 2
                }
            };
            btn.Click += (_, _) =>
            {
                ResultAccentHex = colorHex;
                ApplyPreviewColor(colorHex);
                BuildColorSwatches();
            };
            ColorSwatchesPanel.Children.Add(btn);
        }
    }

    private void ApplyPreviewColor(string hex)
    {
        try
        {
            AvatarCircleFill.Fill = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        }
        catch { }
    }

    private void UpdatePreviewLetter()
    {
        var t = NameTextBox.Text.Trim();
        AvatarLetterText.Text = string.IsNullOrEmpty(t) ? "U" : t[..1].ToUpperInvariant();
    }

    private void NameTextBox_TextChanged(object sender, TextChangedEventArgs e) => UpdatePreviewLetter();

    private void PickAvatar_Click(object sender, RoutedEventArgs e)
    {
        var ofd = new OpenFileDialog
        {
            Title = "Chọn ảnh đại diện cho hồ sơ",
            Filter = "Ảnh (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp|Tất cả (*.*)|*.*"
        };

        if (ofd.ShowDialog(this) == true && File.Exists(ofd.FileName))
        {
            try
            {
                var bytes = File.ReadAllBytes(ofd.FileName);
                using var ms = new MemoryStream(bytes);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = 180;
                bmp.StreamSource = ms;
                bmp.EndInit();
                bmp.Freeze();

                SelectedNewAvatarPath = ofd.FileName;
                ClearExistingAvatar = false;
                AvatarImageBrush.ImageSource = bmp;
                AvatarImageCircle.Visibility = Visibility.Visible;
                AvatarLetterText.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Không đọc được ảnh này: {ex.Message}", "LiteBrowser", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private void ClearAvatar_Click(object sender, RoutedEventArgs e)
    {
        SelectedNewAvatarPath = null;
        ClearExistingAvatar = true;
        AvatarImageCircle.Visibility = Visibility.Collapsed;
        AvatarLetterText.Visibility = Visibility.Visible;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var name = NameTextBox.Text.Trim();
        if (string.IsNullOrEmpty(name))
        {
            NameTextBox.Focus();
            return;
        }

        ResultName = name;
        ResultSubtitle = SubtitleTextBox.Text.Trim();
        DialogResult = true;
        Close();
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel_Click(sender, e);
        }
        else if (e.Key == Key.Enter && !SaveBtn.IsFocused)
        {
            e.Handled = true;
            Save_Click(sender, e);
        }
    }
}
