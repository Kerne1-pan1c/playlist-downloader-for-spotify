using System.Diagnostics;
using System.Windows;
using PlaylistDownloader.Engine;
using Forms = System.Windows.Forms;

namespace PlaylistDownloader;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _cfg;
    private readonly MainWindow _main;
    private bool _loading = true;

    public SettingsWindow(AppSettings cfg, MainWindow main)
    {
        InitializeComponent();
        Glass.Apply(this);
        _cfg = cfg;
        _main = main;

        WorkersBox.ItemsSource = Enumerable.Range(1, 8).ToList();
        YtBox.ItemsSource = new[] { "None", "Firefox", "cookies.txt file" };
        CoverBox.ItemsSource = new[] { "Spotify", "Cover Art Archive" };
        CoverSizeBox.ItemsSource = new[] { "250", "500", "1200", "full" };
        PlaylistArtBox.ItemsSource = new[] { "Playlist image", "Album mosaic", "None" };
        FmtBox.ItemsSource = new[] { "mp3", "aac", "opus", "ogg", "flac", "alac", "wav" };
        BitrateBox.ItemsSource = new[] { "96", "128", "160", "192", "256", "320" };
        RateBox.ItemsSource = new[] { "keep", "44100", "48000" };

        SaveBox.Text = _cfg.@out;
        WorkersBox.SelectedItem = _cfg.workers;
        YtBox.SelectedItem = _cfg.yt_browser;
        AutoTagBox.IsChecked = _cfg.auto_tag;
        CoverBox.SelectedItem = _cfg.cover;
        CoverSizeBox.SelectedItem = _cfg.cover_size;
        PlaylistArtBox.SelectedItem = _cfg.playlist_art;
        GenresBox.IsChecked = _cfg.genres;
        KeepBox.IsChecked = _cfg.keep;
        M3uBox.IsChecked = _cfg.m3u;
        FmtBox.SelectedItem = _cfg.format;
        BitrateBox.SelectedItem = _cfg.bitrate;
        RateBox.SelectedItem = _cfg.samplerate;
        NormBox.IsChecked = _cfg.normalize;
        EmbedCoverBox.IsChecked = _cfg.embed_cover;
        ConvOutBox.Text = _cfg.conv_out;

        _loading = false;
        UpdateStates();
    }

    private void UpdateStates()
    {
        CoverSizeBox.IsEnabled = CoverBox.SelectedItem as string == "Cover Art Archive";
        var fmt = FmtBox.SelectedItem as string ?? "mp3";
        BitrateBox.IsEnabled = fmt is not ("flac" or "alac" or "wav");
    }

    private bool SaveToConfig()
    {
        _cfg.@out = SaveBox.Text.Trim();
        _cfg.workers = WorkersBox.SelectedItem is int w ? w : 3;
        _cfg.yt_browser = YtBox.SelectedItem as string ?? "None";
        _cfg.auto_tag = AutoTagBox.IsChecked == true;
        _cfg.cover = CoverBox.SelectedItem as string ?? "Spotify";
        _cfg.cover_size = CoverSizeBox.SelectedItem as string ?? "1200";
        _cfg.playlist_art = PlaylistArtBox.SelectedItem as string ?? "Playlist image";
        _cfg.genres = GenresBox.IsChecked == true;
        _cfg.keep = KeepBox.IsChecked == true;
        _cfg.m3u = M3uBox.IsChecked == true;
        _cfg.format = FmtBox.SelectedItem as string ?? "mp3";
        _cfg.bitrate = BitrateBox.SelectedItem as string ?? "192";
        _cfg.samplerate = RateBox.SelectedItem as string ?? "keep";
        _cfg.normalize = NormBox.IsChecked == true;
        _cfg.embed_cover = EmbedCoverBox.IsChecked == true;
        _cfg.conv_out = ConvOutBox.Text.Trim();
        if (_cfg.Save()) return true;
        System.Windows.MessageBox.Show(this, "Could not save settings. Check that the app can write to your user profile.",
            "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
        return false;
    }

    private void BrowseSave_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { InitialDirectory = SaveBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK) SaveBox.Text = dlg.SelectedPath;
    }

    private void BrowseConvOut_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { InitialDirectory = ConvOutBox.Text };
        if (dlg.ShowDialog() == Forms.DialogResult.OK) ConvOutBox.Text = dlg.SelectedPath;
    }

    private void CoverBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateStates();
    }

    private void FmtBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateStates();
    }

    private void YtBox_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (YtBox.SelectedItem as string == "cookies.txt file")
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Filter = "cookies.txt|*.txt|All files|*.*" };
            if (dlg.ShowDialog(this) == true) _cfg.yt_cookies = dlg.FileName;
            else { YtBox.SelectedItem = "None"; _cfg.yt_cookies = ""; }
        }
    }

    private void YtSignIn_Click(object sender, RoutedEventArgs e)
    {
        if (YtBox.SelectedItem as string != "Firefox") YtBox.SelectedItem = "Firefox";
        try
        {
            Process.Start(new ProcessStartInfo("firefox.exe",
                "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F")
            { UseShellExecute = true });
            System.Windows.MessageBox.Show(this, "Sign in with an 18+ account in Firefox, then click Check.\nA spare account is safest.",
                "Sign in to YouTube", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show(this, $"Could not open Firefox: {ex.Message}", "YouTube", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void YtCheck_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveToConfig()) return;
        YtStatus.Text = "Checking YouTube sign-in…";
        var (_, msg) = await Downloader.CheckSignIn(_cfg.ToSignIn(), CancellationToken.None);
        YtStatus.Text = msg;
    }

    private async void ListOnly_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveToConfig()) return;
        Close();
        await _main.RunListOnlyAsync();
    }

    private async void Convert_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveToConfig()) return;
        Close();
        await _main.RunConvertOnlyAsync(redo: false);
    }

    private async void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveToConfig()) return;
        Close();
        await _main.RunConvertOnlyAsync(redo: true);
    }

    private void Done_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveToConfig()) return;
        Close();
    }
}
