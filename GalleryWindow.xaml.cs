using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SaraviWindows.Models;

namespace SaraviWindows;

public partial class GalleryWindow : Window
{
    private readonly List<MediaGalleryItem> _items = new();
    private readonly DispatcherTimer _seekTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private int _index;
    private bool _isPlaying;
    private bool _updatingSlider;

    public GalleryWindow()
    {
        InitializeComponent();
        _seekTimer.Tick += (_, _) =>
        {
            if (_isPlaying && StageVideo.NaturalDuration.HasTimeSpan)
            {
                _updatingSlider = true;
                VideoSeek.Value = StageVideo.Position.TotalSeconds;
                _updatingSlider = false;
            }
        };
        Closing += (_, _) =>
        {
            _seekTimer.Stop();
            try { StageVideo.Stop(); } catch { }
        };
        ReloadMedia();
    }

    public static List<MediaGalleryItem> LoadAllSaraviMedia()
    {
        var list = new List<MediaGalleryItem>();
        string picDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Saravi");
        string vidDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Saravi");

        ScanFolder(picDir, isVideo: false, list);
        ScanFolder(vidDir, isVideo: true, list);
        return list.OrderByDescending(i => i.LastWriteTime).ToList();
    }

    private static void ScanFolder(string dir, bool isVideo, List<MediaGalleryItem> outList)
    {
        if (!Directory.Exists(dir)) return;
        string[] exts = isVideo ? new[] { ".mp4", ".mkv", ".mov", ".avi" } : new[] { ".png", ".jpg", ".jpeg" };
        foreach (string path in Directory.EnumerateFiles(dir))
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length <= 0) continue;
            if (exts.Contains(fi.Extension, StringComparer.OrdinalIgnoreCase))
            {
                outList.Add(new MediaGalleryItem(fi.FullName, fi.Name, isVideo, fi.LastWriteTime, fi.Length));
            }
        }
    }

    private void ReloadMedia()
    {
        _items.Clear();
        _items.AddRange(LoadAllSaraviMedia());
        if (_index >= _items.Count) _index = Math.Max(0, _items.Count - 1);
        DisplayCurrent();
    }

    private void DisplayCurrent()
    {
        _seekTimer.Stop();
        _isPlaying = false;
        try { StageVideo.Stop(); StageVideo.Source = null; } catch { }

        if (_items.Count == 0)
        {
            StageImage.Visibility = Visibility.Collapsed;
            StageVideo.Visibility = Visibility.Collapsed;
            BtnPlayPause.Visibility = Visibility.Collapsed;
            VideoSeek.Visibility = Visibility.Collapsed;
            EmptyText.Visibility = Visibility.Visible;
            InfoText.Text = "Saravi Gallery";
            CounterText.Text = "0 / 0";
            return;
        }

        EmptyText.Visibility = Visibility.Collapsed;
        var item = _items[_index];
        InfoText.Text = $"{item.TypeBadge} • {item.FileName} • {item.SizeLabel} • {item.LastWriteTime:yyyy-MM-dd HH:mm}";
        CounterText.Text = $"{_index + 1} / {_items.Count}";

        if (item.IsVideo)
        {
            StageImage.Visibility = Visibility.Collapsed;
            StageVideo.Visibility = Visibility.Visible;
            BtnPlayPause.Visibility = Visibility.Visible;
            VideoSeek.Visibility = Visibility.Visible;
            BtnPlayPause.Content = "PAUSE";
            StageVideo.Source = new Uri(item.FilePath);
            StageVideo.Play();
            _isPlaying = true;
            _seekTimer.Start();
        }
        else
        {
            StageVideo.Visibility = Visibility.Collapsed;
            BtnPlayPause.Visibility = Visibility.Collapsed;
            VideoSeek.Visibility = Visibility.Collapsed;
            StageImage.Visibility = Visibility.Visible;
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(item.FilePath);
                bi.EndInit();
                StageImage.Source = bi;
            }
            catch (Exception ex)
            {
                InfoText.Text = $"Cannot open image: {ex.Message}";
            }
        }
    }

    private void StageVideo_MediaOpened(object sender, RoutedEventArgs e)
    {
        if (StageVideo.NaturalDuration.HasTimeSpan)
        {
            VideoSeek.Maximum = Math.Max(1.0, StageVideo.NaturalDuration.TimeSpan.TotalSeconds);
        }
    }

    private void StageVideo_MediaEnded(object sender, RoutedEventArgs e)
    {
        StageVideo.Position = TimeSpan.Zero;
        StageVideo.Play();
    }

    private void VideoSeek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingSlider || StageVideo == null || !StageVideo.NaturalDuration.HasTimeSpan) return;
        StageVideo.Position = TimeSpan.FromSeconds(e.NewValue);
    }

    private void BtnPlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (_isPlaying)
        {
            StageVideo.Pause();
            _isPlaying = false;
            BtnPlayPause.Content = "PLAY";
        }
        else
        {
            StageVideo.Play();
            _isPlaying = true;
            BtnPlayPause.Content = "PAUSE";
        }
    }

    private void BtnPrev_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        _index = (_index - 1 + _items.Count) % _items.Count;
        DisplayCurrent();
    }

    private void BtnNext_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        _index = (_index + 1) % _items.Count;
        DisplayCurrent();
    }

    private void BtnOpenFolder_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var item = _items[_index];
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (_items.Count == 0) return;
        var item = _items[_index];
        var res = MessageBox.Show($"Delete {item.FileName}?", "Saravi Gallery", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (res != MessageBoxResult.Yes) return;
        try
        {
            StageVideo.Stop();
            StageVideo.Source = null;
            StageImage.Source = null;
            File.Delete(item.FilePath);
            _items.RemoveAt(_index);
            if (_index >= _items.Count) _index = Math.Max(0, _items.Count - 1);
            DisplayCurrent();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Delete failed: {ex.Message}", "Saravi Gallery", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();
}
