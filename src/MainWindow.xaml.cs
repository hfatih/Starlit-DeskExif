using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace Starlit.DeskExif;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<QueueItem> queue = [];
    private readonly Cleaner cleaner = new(Path.Combine(AppContext.BaseDirectory, "tools"));
    private CancellationTokenSource? operation;
    private string? outputFolder;
    private bool closing;

    public MainWindow()
    {
        InitializeComponent();
        Files.ItemsSource = queue;
        Refresh();
    }

    private async void AddFiles(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "Dosyaları seç", Multiselect = true,
            Filter = "Desteklenen dosyalar|*.jpg;*.jpeg;*.png;*.webp;*.gif;*.pdf" };
        if (picker.ShowDialog(this) == true) await AddPathsAsync(picker.FileNames);
    }

    private async void AddFolder(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Taranacak klasörleri seç", Multiselect = true };
        if (picker.ShowDialog(this) == true) await AddPathsAsync(picker.FolderNames);
    }

    private void ChooseOutput(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Temiz kopyaların kayıt klasörünü seç" };
        if (picker.ShowDialog(this) != true) return;
        outputFolder = picker.FolderName;
        Destination.Text = outputFolder;
        Refresh();
    }

    private void UseSourceFolder(object sender, RoutedEventArgs e)
    {
        outputFolder = null;
        Destination.Text = "Kaynakla aynı klasör";
        Refresh();
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = operation is null && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (operation is null && e.Data.GetData(DataFormats.FileDrop) is string[] paths) await AddPathsAsync(paths);
    }

    private async Task AddPathsAsync(string[] paths)
    {
        if (operation is not null) return;
        using var current = new CancellationTokenSource();
        operation = current;
        Summary.Text = "Dosyalar bulunuyor…";
        Refresh();
        try
        {
            var result = await Task.Run(() => Cleaner.Scan(paths, current.Token), current.Token);
            var seen = queue.Select(item => item.Source).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var added = 0;
            foreach (var file in result.Files)
                if (seen.Add(file)) { queue.Add(new(file)); added++; }
            Summary.Text = $"{added} dosya eklendi" +
                (result.Skipped == 0 ? "." : $" · {result.Skipped} desteklenmeyen veya erişilemeyen öğe");
        }
        catch (OperationCanceledException) { Summary.Text = "Tarama iptal edildi."; }
        finally { EndOperation(); }
    }

    private void RemoveItems(object sender, RoutedEventArgs e)
    {
        foreach (var item in Files.SelectedItems.Cast<QueueItem>().ToArray()) queue.Remove(item);
        Refresh();
    }

    private void ClearQueue(object sender, RoutedEventArgs e)
    {
        queue.Clear();
        Summary.Text = "Dosya ekleyerek başla.";
        Progress.Visibility = Visibility.Collapsed;
        Refresh();
    }

    private async void Start(object sender, RoutedEventArgs e)
    {
        if (operation is not null) return;
        var batch = queue.Where(item => item.Output is null).ToArray();
        if (batch.Length == 0) return;
        using var current = new CancellationTokenSource();
        operation = current;
        var token = current.Token;
        var folder = outputFolder;
        var options = new CleanOptions(KeepOrientation.IsChecked == true, KeepColor.IsChecked == true);
        int completed = 0, failed = 0;
        Progress.Maximum = batch.Length;
        Progress.Value = 0;
        Progress.Visibility = Visibility.Visible;
        Refresh();
        try
        {
            foreach (var item in batch)
            {
                token.ThrowIfCancellationRequested();
                Summary.Text = $"İşleniyor · {completed + failed + 1}/{batch.Length} · {item.Name}";
                item.Update("İşleniyor", "Çıktı doğrulanıyor.", "#F5AAC5");
                RefreshSelection();
                try
                {
                    var result = await cleaner.CleanAsync(item.Source, folder ?? Path.GetDirectoryName(item.Source)!, options, token);
                    item.Output = result.Path;
                    var removed = result.Removed.Length > 0
                        ? "Kaldırılan etiketler\n" + string.Join("\n", result.Removed)
                        : "Kaldırılacak etiket bulunmadı.";
                    var kept = result.Kept.Length > 0 ? "\n\nKorunan etiketler\n" + string.Join("\n", result.Kept) : "";
                    item.Update(result.Removed.Length == 0 ? "Kopyalandı" : "Temizlendi", removed + kept, "#A9E2BF");
                    completed++;
                }
                catch (OperationCanceledException)
                {
                    item.Update("Bekliyor", "İşlem iptal edildi.", "#C5B4C6");
                    throw;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or
                    UnauthorizedAccessException or Win32Exception or System.Text.Json.JsonException or ArgumentException)
                {
                    item.Update("Başarısız", error.Message, "#FFABBE");
                    failed++;
                }
                Progress.Value = completed + failed;
                RefreshSelection();
            }
            Summary.Text = $"{completed} kopya hazır · {failed} başarısız";
        }
        catch (OperationCanceledException) { Summary.Text = $"İptal edildi · {completed} kopya hazır · {failed} başarısız"; }
        finally { EndOperation(); }
    }

    private void Cancel(object sender, RoutedEventArgs e) => operation?.Cancel();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (operation is null) return;
        e.Cancel = true;
        closing = true;
        operation.Cancel();
    }

    private void EndOperation()
    {
        operation = null;
        if (closing) Close();
        else Refresh();
    }

    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => RefreshSelection();

    private void ShowDetails(object sender, RoutedEventArgs e)
    {
        if (Files.SelectedItem is not QueueItem item) return;
        var contents = new TextBox
        {
            Text = item.Detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(16),
            Background = new SolidColorBrush(Color.FromRgb(27, 22, 31)),
            Foreground = new SolidColorBrush(Color.FromRgb(255, 241, 246)),
            BorderThickness = new Thickness(0)
        };
        new Window
        {
            Title = item.Name, Owner = this, Width = 530, Height = 365, MinWidth = 350, MinHeight = 230,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = contents
        }.ShowDialog();
    }

    private void RevealOutput(object sender, RoutedEventArgs e)
    {
        if (Files.SelectedItem is not QueueItem { Output: { } path }) return;
        try
        {
            if (!File.Exists(path)) { Summary.Text = "Çıktı taşınmış veya silinmiş."; return; }
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, $"/select,\"{path}\"") { UseShellExecute = false })?.Dispose();
        }
        catch (Win32Exception) { Summary.Text = "Çıktı klasörü açılamadı."; }
    }

    private void Refresh()
    {
        var ready = operation is null;
        AddFileButton.IsEnabled = AddFolderButton.IsEnabled = ChooseButton.IsEnabled = DefaultButton.IsEnabled = ready;
        KeepColor.IsEnabled = KeepOrientation.IsEnabled = ready;
        StartButton.IsEnabled = ready && queue.Any(item => item.Output is null);
        ResetButton.IsEnabled = ready && queue.Count > 0;
        DefaultButton.Visibility = outputFolder is null ? Visibility.Collapsed : Visibility.Visible;
        Empty.Visibility = queue.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.Visibility = ready ? Visibility.Collapsed : Visibility.Visible;
        Count.Text = $"{queue.Count} dosya";
        RefreshSelection();
    }

    private void RefreshSelection()
    {
        if (Detail is null) return;
        var item = Files.SelectedItem as QueueItem;
        Detail.Text = item?.Status ?? "İşlem ayrıntıları için bir dosya seç.";
        DetailsButton.IsEnabled = item is not null;
        Reveal.IsEnabled = item?.Output is not null;
        RemoveButton.IsEnabled = operation is null && item is not null;
    }

    private sealed class QueueItem(string source) : INotifyPropertyChanged
    {
        public string Source { get; } = source;
        public string Name { get; } = Path.GetFileName(source);
        public string? Output { get; set; }
        public string Status { get; private set; } = "Bekliyor";
        public string Detail { get; private set; } = "İşleme hazır.";
        public Brush Color { get; private set; } = Brushes.LightGray;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(string status, string detail, string color)
        {
            Status = status;
            Detail = detail;
            Color = (Brush)new BrushConverter().ConvertFromString(color)!;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }
}
