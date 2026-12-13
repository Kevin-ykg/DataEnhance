using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

public partial class DatasetAuditWindow : Window
{
    private sealed record FilterChoice(string Caption, Predicate<object>? Includes)
    {
        public override string ToString() => Caption;
    }

    private bool _closed;

    internal DatasetAuditWindow(DatasetAuditReport report)
    {
        InitializeComponent();
        _report = report;
        Statistics.Text = report.Statistics;
        int problems = report.Records.Count(record => record.IsProblem);
        Summary.Text = $"{report.Images} 张图像 · 非空标签 {report.NonEmpty}（正常 {report.Clean}）" +
                       $" · 空标签 {report.Empty} · 缺失标签 {report.Missing} · {problems} 条问题";
        Scope.Text = $"任务 {report.Task} · 图像 {report.ImageSource}\n标签 {report.LabelRoot}\n" +
                     (report.ClassesChecked ? $"类别 {report.ClassPath}" : "类别 ID 未核对，请检查类别文件。");
        ImageFormats.Text = report.PixelFormats.Count == 0 ? "无可读取的图像格式" :
            string.Join("   ", report.PixelFormats.Select(entry => $"{entry.Key} × {entry.Value}"));
        Issues.ItemsSource = report.Records;
        Filter.ItemsSource = new[]
        {
            new FilterChoice($"全部记录（{report.Records.Count}）", null),
            new FilterChoice($"仅问题（{problems}）", item => item is DatasetAuditRecord { IsProblem: true })
        }.Concat(report.Records.GroupBy(record => record.Kind).OrderBy(group => group.Key)
            .Select(group => new FilterChoice($"{group.Key}（{group.Count()}）",
                item => item is DatasetAuditRecord record && record.Kind == group.Key))).ToArray();
        Filter.SelectedIndex = 0;
        Closed += (_, _) => _closed = true;
    }

    private readonly DatasetAuditReport _report;
    internal DatasetAuditRecord? Requested { get; private set; }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (Issues.SelectedItem is not DatasetAuditRecord { Image: not null } item) return;
        Requested = item;
        DialogResult = true;
    }

    private void Csv_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "CSV|*.csv", FileName = "数据质检.csv" };
        if (dialog.ShowDialog(this) != true) return;
        static string Quote(string? field)
        {
            var text = field ?? "";
            if ("=+-@".Contains(text.TrimStart().FirstOrDefault())) text = "'" + text;
            return "\"" + text.Replace("\"","\"\"") + "\"";
        }
        try
        {
            using var writer = new StreamWriter(dialog.FileName, false, new System.Text.UTF8Encoding(true));
            writer.WriteLine("类型,图像,路径,行号,说明,原文");
            foreach (var row in _report.Records)
                writer.WriteLine(string.Join(",", new[] {row.Kind,row.ImageName,row.File,row.Line?.ToString(),row.Detail,row.LineText}.Select(Quote)));
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message); }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Issues.ItemsSource == null || Filter.SelectedItem is not FilterChoice choice)
            return;
        CollectionViewSource.GetDefaultView(Issues.ItemsSource).Filter = choice.Includes;
        Issues.SelectedIndex = Issues.Items.Count > 0 ? 0 : -1;
        ShowSelection();
    }

    private void Issue_Changed(object sender, SelectionChangedEventArgs e) => ShowSelection();

    private void ShowSelection()
    {
        if (Photo == null)
            return;
        var issue = Issues.SelectedItem as DatasetAuditRecord;
        Photo.Source = null;
        PreviewStatus.Text = "";
        Location.Text = issue == null ? "当前没有记录。" : issue.Line is int line
            ? $"{issue.File} · 第 {line} 行\n{issue.Detail}" : $"{issue.File ?? issue.ImageName}\n{issue.Detail}";
        LineText.Text = issue?.LineText ?? "";
        LineText.Visibility = issue?.LineText != null ? Visibility.Visible : Visibility.Collapsed;
        PreviewButton.IsEnabled = ImageButton.IsEnabled = issue?.Image != null;
        FileButton.IsEnabled = issue?.File != null;
    }

    private async void Preview_Click(object sender, RoutedEventArgs e)
    {
        if (Issues.SelectedItem is not DatasetAuditRecord { Image: string path } issue)
            return;
        PreviewButton.IsEnabled = false;
        PreviewStatus.Text = "正在读取原图…";
        try
        {
            var bitmap = await Task.Run(() =>
            {
                DatasetFiles.RequirePlainPath(path);
                using var stream = File.OpenRead(path);
                var preview = new BitmapImage();
                preview.BeginInit();
                preview.CacheOption = BitmapCacheOption.OnLoad;
                preview.DecodePixelWidth = 1100;
                preview.StreamSource = stream;
                preview.EndInit();
                preview.Freeze();
                return preview;
            });
            if (!_closed && ReferenceEquals(Issues.SelectedItem, issue))
            {
                Photo.Source = bitmap;
                PreviewStatus.Text = "磁盘原图";
            }
        }
        catch (Exception ex)
        {
            if (!_closed && ReferenceEquals(Issues.SelectedItem, issue))
                PreviewStatus.Text = ex.Message;
        }
        finally
        {
            if (!_closed && ReferenceEquals(Issues.SelectedItem, issue))
                PreviewButton.IsEnabled = true;
        }
    }

    private void Image_Click(object sender, RoutedEventArgs e) => Locate((Issues.SelectedItem as DatasetAuditRecord)?.Image);
    private void File_Click(object sender, RoutedEventArgs e) => Locate((Issues.SelectedItem as DatasetAuditRecord)?.File);

    private void Locate(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;
        try
        {
            if (File.Exists(path))
            {
                var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
                start.ArgumentList.Add("/select,");
                start.ArgumentList.Add(path);
                Process.Start(start);
            }
            else
            {
                string? directory = Path.GetDirectoryName(path);
                while (!string.IsNullOrEmpty(directory) && !Directory.Exists(directory))
                    directory = Path.GetDirectoryName(directory);
                if (directory != null)
                    Process.Start(new ProcessStartInfo(directory) { UseShellExecute = true });
            }
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "定位文件"); }
    }
}
