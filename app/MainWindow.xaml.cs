using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PlaylistDownloader.Engine;
using Forms = System.Windows.Forms;

namespace PlaylistDownloader;

public partial class MainWindow : Window, IReporter
{
    private readonly AppSettings _cfg;
    private CancellationTokenSource? _cts;
    private string? _folder;

    public MainWindow()
    {
        InitializeComponent();
        Glass.Apply(this);
        _cfg = AppSettings.Load();
        LoadIcon();
        SyncUiFromSettings();
        Closing += MainWindow_Closing;
    }

    private void LoadIcon()
    {
        try
        {
            // a frame keeps every size in the .ico, so Windows picks the right one for the taskbar
            var decoder = BitmapDecoder.Create(new Uri("pack://application:,,,/assets/icon.ico"),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            Icon = decoder.Frames[0];
            HeaderIcon.Source = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            RenderOptions.SetBitmapScalingMode(HeaderIcon, BitmapScalingMode.HighQuality);
        }
        catch { }
    }

    public void SyncUiFromSettings()
    {
        UrlBox.Text = _cfg.url;
        SaveToText.Text = _cfg.@out;
        ConvertCheck.IsChecked = _cfg.after_dl;
        var fmt = _cfg.format == "mp3" ? ".MP3" : _cfg.format.ToUpperInvariant();
        ConvertCheck.Content = $"Convert to {fmt} (default is .M4A)";
    }

    private void SaveFromUi()
    {
        _cfg.url = UrlBox.Text.Trim();
        _cfg.after_dl = ConvertCheck.IsChecked == true;
        SaveSettings();
    }

    private void SaveSettings()
    {
        if (!_cfg.Save())
            System.Windows.MessageBox.Show(this, "Could not save settings. Check that the app can write to your user profile.",
                "Settings", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Clipboard.ContainsText())
            UrlBox.Text = System.Windows.Clipboard.GetText().Trim();
    }

    private void ChangeSave_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new Forms.FolderBrowserDialog { InitialDirectory = _cfg.@out };
        if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
        if (File.Exists(Path.Combine(dlg.SelectedPath, "_tracks.json")))
        {
            SetFolder(dlg.SelectedPath);
            _cfg.@out = Path.GetDirectoryName(dlg.SelectedPath) ?? dlg.SelectedPath;
        }
        else
        {
            _cfg.@out = dlg.SelectedPath;
        }
        SaveToText.Text = _cfg.@out;
        SaveSettings();
    }

    private void ConvertCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _cfg.after_dl = ConvertCheck.IsChecked == true;
        SaveSettings();
    }

    public void SetFolder(string folder)
    {
        _folder = folder;
        FolderLabel.Text = $"Playlist folder: {folder}";
    }

    private void SetRunning(bool running, string title = "")
    {
        DownloadBtn.IsEnabled = !running;
        PasteBtn.IsEnabled = !running;
        ChangeSaveBtn.IsEnabled = !running;
        ConvertCheck.IsEnabled = !running;
        SettingsButton.IsEnabled = !running;
        StopBtn.IsEnabled = running;
        if (running)
        {
            ProgressPanel.Visibility = Visibility.Visible;
            ProgressTitle.Text = title;
            ProgressDetail.Text = "";
            Bar.Value = 0;
            Bar.Maximum = 1;
        }
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (_cts != null) return;
        var pid = Spotify.PlaylistId(UrlBox.Text);
        if (pid == null)
        {
            System.Windows.MessageBox.Show(this, "Paste a Spotify playlist link first (open.spotify.com/playlist/…).",
                "Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveFromUi();
        if (!_cfg.setup_done)
        {
            var wiz = new WizardWindow(_cfg) { Owner = this };
            if (wiz.ShowDialog() != true) return;
            SyncUiFromSettings();
        }
        await RunDownloadAsync(pid, listOnly: false);
    }

    public async Task RunListOnlyAsync()
    {
        if (_cts != null) return;
        var pid = Spotify.PlaylistId(UrlBox.Text);
        if (pid == null)
        {
            System.Windows.MessageBox.Show(this, "Paste a Spotify playlist link first.", "Playlist", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        SaveFromUi();
        await RunDownloadAsync(pid, listOnly: true);
    }

    public async Task RunConvertOnlyAsync(bool redo)
    {
        if (_cts != null) return;
        var folder = _folder;
        if (string.IsNullOrEmpty(folder) || !File.Exists(Path.Combine(folder, "_tracks.json")))
        {
            using var dlg = new Forms.FolderBrowserDialog { Description = "Pick a playlist folder", InitialDirectory = _cfg.@out };
            if (dlg.ShowDialog() != Forms.DialogResult.OK) return;
            if (!File.Exists(Path.Combine(dlg.SelectedPath, "_tracks.json")))
            {
                System.Windows.MessageBox.Show(this, "That folder has no _tracks.json, so it wasn't made by the downloader.",
                    "Playlist folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            folder = dlg.SelectedPath;
            SetFolder(folder);
        }
        if (redo)
        {
            var target = string.IsNullOrWhiteSpace(_cfg.conv_out) ? Path.Combine(folder, _cfg.format.ToUpperInvariant()) : _cfg.conv_out;
            if (System.Windows.MessageBox.Show(this, $"Replace matching audio, cover art and playlists in {target}?\nThis cannot be undone.",
                    "Replace converted files?", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
        }
        _cts = new CancellationTokenSource();
        SetRunning(true, "Converting…");
        var cfg = _cfg.Snapshot();
        try
        {
            await Converter.Run(folder, cfg.ToConvertOptions(redo), this, _cts.Token);
            ProgressTitle.Text = "Done";
            Bar.Value = Bar.Maximum;
        }
        catch (OperationCanceledException) { Log("Stopped. Run it again to carry on where it left off.", Level.Warn); ProgressTitle.Text = "Stopped"; }
        catch (AppError ex) { Log(ex.Message, Level.Bad); ProgressTitle.Text = "Failed"; }
        catch (Exception ex) { Log($"Error: {ex.Message}", Level.Bad); ProgressTitle.Text = "Failed"; }
        finally
        {
            _cts.Dispose(); _cts = null; SetRunning(false);
        }
    }

    private async Task RunDownloadAsync(string pid, bool listOnly)
    {
        _cts = new CancellationTokenSource();
        var stop = _cts.Token;
        var cfg = _cfg.Snapshot();
        SetRunning(true, listOnly ? "Reading playlist…" : "Starting download…");
        IDisposable? folderLock = null;
        try
        {
            var (info, tracks) = await new Spotify(pid, this).Tracks(stop);
            var folder = Path.Combine(cfg.@out, Common.SafeName(info.name ?? pid));
            folderLock = Common.FolderLock(folder);
            Spotify.SaveTrackList(folder, pid, info, tracks);
            SetFolder(folder);
            Log($"Playlist folder: {folder}", Level.Info);
            var hours = tracks.Sum(t => (long)t.ms) / 3600000.0;
            Log($"{info.name}: {tracks.Count} tracks, {hours:0} h");
            if (listOnly)
            {
                Log($"Track list saved to {Path.Combine(folder, "_tracks.json")}", Level.Info);
                ProgressTitle.Text = "Done";
                Bar.Value = Bar.Maximum;
                return;
            }

            var dl = new Downloader(folder, this) { SignIn = cfg.ToSignIn() };
            if (dl.SignIn.Any)
            {
                var (ok, msg) = await Downloader.CheckSignIn(dl.SignIn, stop);
                Log($"YouTube: {msg}", ok ? Level.Ok : Level.Warn);
            }
            var summary = await dl.All(tracks, cfg.workers, stop);
            Log($"Finished. {summary.Saved} saved, {summary.Failed} failed.", summary.Failed > 0 ? Level.Warn : Level.Info);

            if (summary.Failed == 0 && cfg.auto_tag)
            {
                ProgressTitle.Text = "Adding tags and artwork…";
                await Tagger.Run(folder, cfg.ToTagOptions(), this, stop);
            }
            else if (summary.Failed == 0)
            {
                await Library.WritePlaylistFiles(folder, info, tracks, dl.Done, this, stop: stop);
            }

            if (summary.Failed == 0 && cfg.after_dl)
            {
                ProgressTitle.Text = "Converting…";
                await Converter.Run(folder, cfg.ToConvertOptions(), this, stop);
            }
            ProgressTitle.Text = summary.Failed > 0 ? "Finished with errors" : "Done";
            Bar.Value = Bar.Maximum;
        }
        catch (OperationCanceledException)
        {
            Log("Stopped. Run it again to carry on where it left off.", Level.Warn);
            ProgressTitle.Text = "Stopped";
        }
        catch (AppError ex) { Log(ex.Message, Level.Bad); ProgressTitle.Text = "Failed"; }
        catch (Exception ex) { Log($"Error: {ex.Message}", Level.Bad); ProgressTitle.Text = "Failed"; }
        finally
        {
            folderLock?.Dispose();
            _cts.Dispose(); _cts = null; SetRunning(false);
        }
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _cts?.Cancel();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var target = _folder ?? _cfg.@out;
        if (Directory.Exists(target))
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        else
            System.Windows.MessageBox.Show(this, $"{target} doesn't exist yet.", "Open folder", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => LogBox.Document.Blocks.Clear();

    private void SaveLog_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog { DefaultExt = ".txt", Filter = "Text|*.txt" };
        if (dlg.ShowDialog(this) == true)
            File.WriteAllText(dlg.FileName, new TextRange(LogBox.Document.ContentStart, LogBox.Document.ContentEnd).Text);
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        var win = new SettingsWindow(_cfg, this) { Owner = this };
        win.ShowDialog();
        SyncUiFromSettings();
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        System.Windows.MessageBox.Show(this,
            "1. Paste a public Spotify playlist link.\n" +
            "2. Click Download. Songs are saved as .m4a (works natively on iPhone/Apple Music, Windows, and Android).\n" +
            "3. Tick 'Convert to .MP3' only if your player needs MP3.\n" +
            "4. Press Stop any time; rerunning resumes where you left off.",
            "Help", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_cts != null && System.Windows.MessageBox.Show(this, "Something is still running. Stop it and quit?",
                "Quit", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            e.Cancel = true;
            return;
        }
        _cts?.Cancel();
        SaveFromUi();
    }

    public void Log(string line, Level level = Level.Plain)
    {
        Dispatcher.BeginInvoke(() =>
        {
            var brush = level switch
            {
                Level.Ok => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x6A, 0xD0, 0x6A)),
                Level.Warn => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE5, 0xC0, 0x7B)),
                Level.Bad => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x6B, 0x6B)),
                Level.Info => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x61, 0xAF, 0xEF)),
                _ => new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xD4, 0xD4, 0xD4)),
            };
            var p = new Paragraph(new Run(line)) { Margin = new Thickness(0), Foreground = brush };
            LogBox.Document.Blocks.Add(p);
            LogBox.ScrollToEnd();
        });
    }

    public void Progress(string what, int done, int total, string detail = "")
    {
        Dispatcher.BeginInvoke(() =>
        {
            ProgressTitle.Text = $"{what} {done} of {total}";
            Bar.Maximum = Math.Max(1, total);
            Bar.Value = done;
            if (!string.IsNullOrEmpty(detail)) ProgressDetail.Text = detail;
        });
    }
}
