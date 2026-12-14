using System.IO;
using System.Windows;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace PlaylistDownloader;

public partial class WizardWindow : Window
{
    private readonly AppSettings _cfg;
    private int _step;

    public WizardWindow(AppSettings cfg)
    {
        InitializeComponent();
        Glass.Apply(this);
        _cfg = cfg;
        SaveBox.Text = _cfg.@out;
        WorkersBox.ItemsSource = Enumerable.Range(1, 8).ToList();
        WorkersBox.SelectedItem = _cfg.workers;
        AutoTagBox.IsChecked = _cfg.auto_tag;
        CoverBox.ItemsSource = new[] { "Spotify", "Cover Art Archive" };
        CoverBox.SelectedItem = _cfg.cover;
        PlaylistArtBox.ItemsSource = new[] { "Playlist image", "Album mosaic", "None" };
        PlaylistArtBox.SelectedItem = _cfg.playlist_art;
        GenresBox.IsChecked = _cfg.genres;
        M3uBox.IsChecked = _cfg.m3u;
        KeepM4aRadio.IsChecked = !_cfg.after_dl;
        ConvertRadio.IsChecked = _cfg.after_dl;
        FmtBox.ItemsSource = new[] { "mp3", "aac", "opus", "ogg", "flac", "alac", "wav" };
        FmtBox.SelectedItem = _cfg.format;
        BitrateBox.ItemsSource = new[] { "96", "128", "160", "192", "256", "320" };
        BitrateBox.SelectedItem = _cfg.bitrate;
        ShowStep();
    }

    private void ShowStep()
    {
        var pages = new[] { P1, P2, P3, P4 };
        var labels = new[] { S1, S2, S3, S4 };
        var accent = (System.Windows.Media.Brush)FindResource("AccentBrush");
        var muted = (System.Windows.Media.Brush)FindResource("MutedBrush");
        for (var i = 0; i < 4; i++)
        {
            pages[i].Visibility = i == _step ? Visibility.Visible : Visibility.Collapsed;
            labels[i].Foreground = i == _step ? accent : muted;
            labels[i].FontWeight = i == _step ? FontWeights.SemiBold : FontWeights.Normal;
        }
        BackBtn.IsEnabled = _step > 0;
        NextBtn.Content = _step == 3 ? "Start download" : "Next ›";
        if (_step == 0)
            LocHint.Text = $"Songs go in a subfolder named after the playlist: {Path.Combine(SaveBox.Text.Trim(), "<playlist name>")}";
        if (_step == 3)
        {
            var fmt = FmtBox.SelectedItem as string ?? "mp3";
            var conv = ConvertRadio.IsChecked == true ? $"Then convert to {fmt.ToUpperInvariant()}" : "Keep as M4A (no conversion)";
            SummaryText.Text =
                $"Playlist:  {_cfg.url}\n" +
                $"Save to:  {Path.Combine(SaveBox.Text.Trim(), "<playlist name>")}\n" +
                $"Parallel:  {WorkersBox.SelectedItem}\n" +
                $"Format:  {conv}";
        }
    }

    private void BrowseSave_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { InitialDirectory = SaveBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK)
        {
            SaveBox.Text = dlg.SelectedPath;
            LocHint.Text = $"Songs go in a subfolder named after the playlist: {Path.Combine(SaveBox.Text.Trim(), "<playlist name>")}";
        }
    }

    private void FormatRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        var on = ConvertRadio.IsChecked == true;
        FmtBox.IsEnabled = on;
        BitrateBox.IsEnabled = on;
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_step > 0) { _step--; ShowStep(); }
    }

    private void Next_Click(object sender, RoutedEventArgs e)
    {
        if (_step < 3) { _step++; ShowStep(); return; }
        _cfg.@out = SaveBox.Text.Trim();
        _cfg.workers = WorkersBox.SelectedItem is int w ? w : 3;
        _cfg.auto_tag = AutoTagBox.IsChecked == true;
        _cfg.cover = CoverBox.SelectedItem as string ?? "Spotify";
        _cfg.playlist_art = PlaylistArtBox.SelectedItem as string ?? "Playlist image";
        _cfg.genres = GenresBox.IsChecked == true;
        _cfg.m3u = M3uBox.IsChecked == true;
        _cfg.after_dl = ConvertRadio.IsChecked == true;
        _cfg.format = FmtBox.SelectedItem as string ?? "mp3";
        _cfg.bitrate = BitrateBox.SelectedItem as string ?? "192";
        _cfg.setup_done = true;
        if (!_cfg.Save())
        {
            System.Windows.MessageBox.Show(this, "Could not save settings. Check that the app can write to your user profile.",
                "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        DialogResult = true;
    }
}
