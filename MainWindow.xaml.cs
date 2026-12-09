using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using StorageViewer.Core;

namespace StorageViewer;

public sealed class Row
{
    public required BreakdownEntry Entry { get; init; }
    public string Name => Entry.Name;
    public string Detail => Entry.Detail;
    public string Source => Entry.Source;
    public required string SizeText { get; init; }
    public required string PercentText { get; init; }
    public double BarWidth { get; init; }
    public required Brush KindBrush { get; init; }
    public double RowOpacity => Entry.Kind == ItemKind.Unlocated ? 0.75 : 1;
    public Visibility OpenVisibility => Entry.FolderPath != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility UninstallVisibility => Entry.Item?.Uninstall != null ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeleteVisibility => Entry.CanDelete ? Visibility.Visible : Visibility.Collapsed;
    public bool IsRecycleBin => Entry.FolderPath?.EndsWith("$Recycle.Bin", StringComparison.OrdinalIgnoreCase) == true;
    public Visibility EmptyBinVisibility => IsRecycleBin && Entry.Bytes > 0 ? Visibility.Visible : Visibility.Collapsed;
    public string OpenTip => Entry.IsExactFolder
        ? "Open File Explorer with this folder highlighted, so you can delete or move it yourself"
        : "Open this folder in File Explorer";
}

public partial class MainWindow : Window
{
    private static readonly (ItemKind Kind, string Label, Color Color)[] Kinds =
    {
        (ItemKind.Game, "Games", Color.FromRgb(0x34, 0xC7, 0x59)),
        (ItemKind.App, "Apps", Color.FromRgb(0x0A, 0x84, 0xFF)),
        (ItemKind.System, "Windows & system", Color.FromRgb(0xBF, 0x5A, 0xF2)),
        (ItemKind.UserFiles, "Your files", Color.FromRgb(0xFF, 0x9F, 0x0A)),
        (ItemKind.Other, "Other folders", Color.FromRgb(0x64, 0xD2, 0xFF)),
        (ItemKind.Unaccounted, "Unreadable & overhead", Color.FromRgb(0x7C, 0x7F, 0x88)),
        (ItemKind.Unlocated, "Apps without a folder", Color.FromRgb(0x5A, 0x5D, 0x66)),
    };
    private const double BarMax = 174;

    private readonly Dictionary<ItemKind, SolidColorBrush> _brushes = new();
    private readonly Dictionary<string, Breakdown> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<RadioButton, string> _filterLabels = new();
    private readonly DispatcherTimer _progressTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private readonly bool _elevated = Native.IsElevated();

    private List<Row> _rows = new();
    private ICollectionView? _view;
    private string _filter = "All";
    private string _drive = "";
    private CancellationTokenSource? _scanCts;
    private ScanProgress? _progress;
    private long _progressTarget;
    private string? _notice;

    public MainWindow()
    {
        InitializeComponent();
        foreach (var k in Kinds)
        {
            var b = new SolidColorBrush(k.Color);
            b.Freeze();
            _brushes[k.Kind] = b;
        }
        foreach (var rb in FilterPanel.Children.OfType<RadioButton>()) _filterLabels[rb] = (string)rb.Content;

        if (_elevated)
        {
            AdminButton.Visibility = Visibility.Collapsed;
            Native.TryEnableBackupPrivilege();
        }

        _progressTimer.Tick += (_, _) => UpdateProgress();
        SourceInitialized += (_, _) => Native.UseDarkTitleBar(new WindowInteropHelper(this).Handle);
        Loaded += (_, _) =>
        {
            BuildDriveChips();
            var system = Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\";
            SelectDrive(system);
        };
    }

    // ------------------------------------------------------------ drives

    private void BuildDriveChips()
    {
        DrivePanel.Children.Clear();
        foreach (var d in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
        {
            long used = d.TotalSize - d.TotalFreeSpace;
            var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(new TextBlock { Text = d.Name.TrimEnd('\\'), FontWeight = FontWeights.SemiBold, FontSize = 14 });
            content.Children.Add(new TextBlock
            {
                Text = $"  {label}  ·  {Fmt.Bytes(used)} of {Fmt.Bytes(d.TotalSize)}",
                Foreground = (Brush)FindResource("SubText"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            var chip = new RadioButton { Style = (Style)FindResource("Chip"), GroupName = "drive", Tag = d.Name, Content = content };
            chip.Checked += (_, _) => SelectDrive((string)chip.Tag);
            DrivePanel.Children.Add(chip);
        }
    }

    private void SelectDrive(string root)
    {
        if (string.Equals(_drive, root, StringComparison.OrdinalIgnoreCase)) return;
        _drive = root;
        foreach (var chip in DrivePanel.Children.OfType<RadioButton>())
            chip.IsChecked = string.Equals((string)chip.Tag, root, StringComparison.OrdinalIgnoreCase);

        if (_cache.TryGetValue(root, out var cached)) Show(cached);
        else _ = ScanAsync(root);
    }

    // ------------------------------------------------------------ scanning

    private async Task ScanAsync(string root)
    {
        _scanCts?.Cancel();
        var cts = _scanCts = new CancellationTokenSource();
        var progress = _progress = new ScanProgress();
        var drive = new DriveInfo(root);
        _progressTarget = drive.TotalSize - drive.TotalFreeSpace;

        ClearView($"Scanning {root} …");
        ProgressPanel.Visibility = Visibility.Visible;
        _progressTimer.Start();
        UpdateProgress();

        try
        {
            bool elevated = _elevated;
            var result = await Task.Run(() =>
            {
                var sw = Stopwatch.StartNew();
                var items = Discovery.DiscoverAll(out var unlocated);
                var info = new DriveInfo(root);
                bool ntfs = string.Equals(info.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase);
                var tree = DiskScanner.Scan(root, ntfs, progress, cts.Token, out int denied);
                // Re-read free space after the scan so the totals match the moment we finished.
                info = new DriveInfo(root);
                return Analyzer.Build(root, tree, items, unlocated, info.TotalSize, info.TotalFreeSpace, denied, sw.Elapsed, elevated);
            }, cts.Token);

            _cache[root] = result;
            if (string.Equals(_drive, root, StringComparison.OrdinalIgnoreCase)) Show(result);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (_scanCts == cts) { ClearView("The scan failed."); MessageBox.Show(this, ex.Message, "Scan failed", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        finally
        {
            if (_scanCts == cts)
            {
                _progressTimer.Stop();
                ProgressPanel.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void UpdateProgress()
    {
        var p = _progress;
        if (p == null) return;
        long bytes = Interlocked.Read(ref p.Bytes);
        ProgressText.Text = $"Scanning…  {Interlocked.Read(ref p.Files):N0} files · {Fmt.Bytes(bytes)} of ~{Fmt.Bytes(_progressTarget)}   {p.Current}";
        ScanBar.Value = _progressTarget > 0 ? Math.Min(1, (double)bytes / _progressTarget) : 0;
    }

    // ------------------------------------------------------------ display

    private void ClearView(string message)
    {
        _rows = new();
        ItemsList.ItemsSource = null;
        EmptyText.Text = message;
        EmptyText.Visibility = Visibility.Visible;
        FooterText.Text = "";
        var d = new DriveInfo(_drive);
        UsedRun.Text = $"{Fmt.Bytes(d.TotalSize - d.TotalFreeSpace)} used";
        OfRun.Text = $"  of {Fmt.Bytes(d.TotalSize)}  ·  {Fmt.Bytes(d.TotalFreeSpace)} free";
        UsageBar.Children.Clear();
        UsageBar.ColumnDefinitions.Clear();
        Legend.Children.Clear();
    }

    private void Show(Breakdown b)
    {
        EmptyText.Visibility = Visibility.Collapsed;
        UsedRun.Text = $"{Fmt.Bytes(b.UsedBytes)} used";
        OfRun.Text = $"  of {Fmt.Bytes(b.TotalBytes)}  ·  {Fmt.Bytes(b.FreeBytes)} free";

        // Stacked usage bar + legend
        UsageBar.Children.Clear();
        UsageBar.ColumnDefinitions.Clear();
        Legend.Children.Clear();
        var byKind = b.Entries.GroupBy(e => e.Kind).ToDictionary(g => g.Key, g => g.Sum(e => e.Bytes));
        foreach (var (kind, label, _) in Kinds)
        {
            if (kind == ItemKind.Unlocated || !byKind.TryGetValue(kind, out var bytes) || bytes <= 0) continue;
            AddSegment(bytes, _brushes[kind], $"{label}: {Fmt.Bytes(bytes)}");
            AddLegend(_brushes[kind], label, bytes);
        }
        AddSegment(b.FreeBytes, Brushes.Transparent, $"Free: {Fmt.Bytes(b.FreeBytes)}");
        AddLegend((Brush)FindResource("Track"), "Free", b.FreeBytes);

        // Rows
        long max = Math.Max(1, b.Entries.Concat(b.Unlocated).Select(e => e.Bytes).DefaultIfEmpty(1).Max());
        long used = Math.Max(1, b.UsedBytes);
        _rows = b.Entries.Concat(b.Unlocated).Select(e => new Row
        {
            Entry = e,
            SizeText = e.Kind == ItemKind.Unlocated ? (e.Bytes > 0 ? "~" + Fmt.Bytes(e.Bytes) : "—") : Fmt.Bytes(e.Bytes),
            PercentText = e.Kind == ItemKind.Unlocated ? "" : Percent(e.Bytes, used),
            BarWidth = e.Bytes <= 0 ? 0 : Math.Max(3, BarMax * e.Bytes / max),
            KindBrush = _brushes[e.Kind],
        }).ToList();

        _view = CollectionViewSource.GetDefaultView(_rows);
        _view.Filter = o => Matches((Row)o);
        ItemsList.ItemsSource = _view;
        ScrollToTop();
        UpdateFilterCounts();

        // Footer: prove the numbers add up
        long sum = b.Entries.Sum(e => e.Bytes);
        string check = sum == b.UsedBytes
            ? $"✓ {b.Entries.Count:N0} rows add up to {Fmt.Bytes(sum)}, exactly the used space Windows reports for {b.DriveRoot}."
            : $"{b.Entries.Count:N0} rows add up to {Fmt.Bytes(sum)}; Windows reports {Fmt.Bytes(b.UsedBytes)} used (difference {Fmt.Bytes(Math.Abs(b.UsedBytes - sum))}, usually files changing during the scan).";
        string extra = b.Elevated ? "" : $"  {b.DeniedFolders:N0} protected folders were skipped; run as administrator to include them.";
        FooterText.Text = $"{check}  Scanned in {b.Elapsed.TotalSeconds:0.0}s.{extra}";
        if (_notice != null)
        {
            FooterText.Text = _notice + "\n" + FooterText.Text;
            _notice = null;
        }
    }

    private static string Percent(long bytes, long used)
    {
        double p = 100.0 * bytes / used;
        return p >= 10 ? $"{p:0}%" : p >= 0.1 ? $"{p:0.0}%" : bytes > 0 ? "<0.1%" : "0%";
    }

    private void AddSegment(long bytes, Brush brush, string tip)
    {
        if (bytes <= 0) return;
        UsageBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(bytes / 1e6, GridUnitType.Star) });
        var seg = new Border { Background = brush, ToolTip = tip, BorderBrush = (Brush)FindResource("Card"), BorderThickness = new Thickness(0, 0, 1, 0) };
        Grid.SetColumn(seg, UsageBar.ColumnDefinitions.Count - 1);
        UsageBar.Children.Add(seg);
    }

    private void AddLegend(Brush brush, string label, long bytes)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 22, 4) };
        sp.Children.Add(new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(3), Background = brush, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = "  " + label + "  ", Foreground = (Brush)FindResource("SubText") });
        sp.Children.Add(new TextBlock { Text = Fmt.Bytes(bytes), FontWeight = FontWeights.SemiBold });
        Legend.Children.Add(sp);
    }

    private void BarHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UsageBar.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 7, 7);

    // ------------------------------------------------------------ filtering

    private bool MatchesKind(Row r) => _filter switch
    {
        "All" => r.Entry.Kind != ItemKind.Unlocated,
        _ => r.Entry.Kind.ToString() == _filter
             || (_filter == "Other" && r.Entry.Kind == ItemKind.Unaccounted),
    };

    private bool Matches(Row r)
    {
        if (!MatchesKind(r)) return false;
        var q = SearchBox.Text.Trim();
        return q.Length == 0
               || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
               || r.Detail.Contains(q, StringComparison.OrdinalIgnoreCase)
               || r.Source.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateFilterCounts()
    {
        var saved = _filter;
        foreach (var (rb, label) in _filterLabels)
        {
            _filter = (string)rb.Tag;
            int n = _rows.Count(MatchesKind);
            rb.Content = $"{label}   {n:N0}";
        }
        _filter = saved;
    }

    private void Filter_Checked(object sender, RoutedEventArgs e)
    {
        _filter = (string)((RadioButton)sender).Tag;
        _view?.Refresh();
        ScrollToTop();
    }

    private void Search_TextChanged(object sender, TextChangedEventArgs e)
    {
        _view?.Refresh();
        ScrollToTop();
    }

    private void ScrollToTop()
    {
        if (ItemsList == null) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (VisualTreeHelper.GetChildrenCount(ItemsList) > 0 &&
                VisualTreeHelper.GetChild(ItemsList, 0) is Border { Child: ScrollViewer sv })
                sv.ScrollToTop();
        }, DispatcherPriority.Loaded);
    }

    // ------------------------------------------------------------ actions

    private void Rescan_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_drive)) return;
        _cache.Remove(_drive);
        BuildDriveChips();
        foreach (var chip in DrivePanel.Children.OfType<RadioButton>())
            chip.IsChecked = string.Equals((string)chip.Tag, _drive, StringComparison.OrdinalIgnoreCase);
        _ = ScanAsync(_drive);
    }

    private void Admin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch (Win32Exception) { /* user declined the UAC prompt */ }
    }

    private void Open_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is Row { Entry: { FolderPath: { } path } entry })
        {
            try { Uninstaller.ShowInExplorer(path, entry.IsExactFolder); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "Couldn't open folder", MessageBoxButton.OK, MessageBoxImage.Warning); }
        }
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Row { Entry.Item: { Uninstall: { } action } item } row) return;

        var size = row.Entry.Kind == ItemKind.Unlocated ? "" : $" It's using {row.SizeText} on this drive.";
        var answer = MessageBox.Show(this,
            $"Uninstall {item.Name}?{size}\n\n{action.Description}",
            "Uninstall", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (answer != MessageBoxResult.OK) return;

        try
        {
            if (!Uninstaller.Run(action)) return;
            if (action.AfterNote != null)
                MessageBox.Show(this, action.AfterNote, item.Name, MessageBoxButton.OK, MessageBoxImage.Information);
            FooterText.Text = $"Started uninstalling {item.Name}. Once it finishes, click Rescan to update the numbers.";
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Couldn't start the uninstaller:\n{ex.Message}", "Uninstall", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Row { Entry: { CanDelete: true, FolderPath: { } path } entry } row) return;

        var dialog = new DeleteDialog(entry.Name, path, row.SizeText, FileDeleter.WarningFor(path)) { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Choice == DeleteChoice.None) return;
        bool recycle = dialog.Choice == DeleteChoice.RecycleBin;

        DeleteResult result;
        try
        {
            result = FileDeleter.Delete(new WindowInteropHelper(this).Handle, path, recycle);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Couldn't delete", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _notice = result switch
        {
            DeleteResult.Done when recycle => $"Moved {entry.Name} to the Recycle Bin. Empty the Recycle Bin to free the {row.SizeText}.",
            DeleteResult.Done => $"Deleted {entry.Name} and freed about {row.SizeText}.",
            DeleteResult.Cancelled => $"Stopped deleting {entry.Name}; some of it may already be gone.",
            _ => $"Some files in {entry.Name} couldn't be deleted (probably in use; close the app that uses them and try again).",
        };
        Rescan_Click(sender, e); // re-measure so every number stays exact
    }

    private void EmptyBin_Click(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is not Row { IsRecycleBin: true } row) return;
        // Windows asks for confirmation itself.
        if (FileDeleter.EmptyRecycleBin(new WindowInteropHelper(this).Handle, _drive))
        {
            _notice = $"Emptied the Recycle Bin on {_drive} and freed about {row.SizeText}.";
            Rescan_Click(sender, e);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _scanCts?.Cancel();
        base.OnClosed(e);
    }
}
