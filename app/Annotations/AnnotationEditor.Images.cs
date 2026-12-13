using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media.Imaging;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private AnnotationDataset? _inspectedDataset;
    private CancellationTokenSource? _imageInspection;
    private int _navigationIndex = -1;
    private sealed record PhotoPrefetch(AnnotationDataset Dataset, int Index, CancellationTokenSource Cancellation,
                                       Task<PrefetchedPhoto?> Work);
    private sealed record PrefetchedPhoto(BitmapSource Photo, BatchImageStamp Stamp, BitmapSource? Overview);
    private PhotoPrefetch? _prefetch;
    private readonly SemaphoreSlim _prefetchGate = new(1);
    internal (AnnotationOptions Options, string Labels)? ActiveDataset =>
        _dataset is AnnotationDataset dataset ? (dataset.Options, dataset.Labels) : null;
    internal string CurrentClasses => _dataset != null && File.Exists(_dataset.ClassPath) ? _dataset.ClassPath : "";
    internal event Action? ActiveDatasetChanged;

    internal static BitmapSource DecodePhoto(string path)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void CancelPhotoPrefetch()
    {
        if (_prefetch is not PhotoPrefetch pending)
            return;
        _prefetch = null;
        pending.Cancellation.Cancel();
        pending.Cancellation.Dispose();
    }

    private void PrefetchAdjacent(int direction) => ScheduleAdjacent(direction, -1, null);

    private void ScheduleAdjacent(int direction, int previousIndex, ImageLoad? previous)
    {
        CancelPhotoPrefetch();
        if (_dataset is not AnnotationDataset dataset || _closed)
            return;
        int index = FindAdjacentImage(direction);
        if (index < 0)
            index = FindAdjacentImage(-direction);
        if (index < 0)
            return;
        string path = dataset.Images[index].Path;
        var cancellation = new CancellationTokenSource();
        var token = cancellation.Token;
        // 到达列表边缘或只剩两张筛选结果时，可以复用刚离开的照片。进入时仍检查版本并重新读取 TXT。
        if (index == previousIndex && previous?.Photo is { } last && previous.Stamp is { } lastStamp)
        {
            long pixels = (long)last.PixelWidth * last.PixelHeight;
            long bytes = pixels * Math.Max(4, (last.Format.BitsPerPixel + 7) / 8);
            if (previous.Overview is { } small) bytes += (long)small.PixelWidth * small.PixelHeight * 4;
            if (bytes <= 64L << 20 && (previous.Overview != null || Math.Max(last.PixelWidth, last.PixelHeight) <= 2560))
            {
                var cached = new PrefetchedPhoto(last, lastStamp, previous.Overview);
                _prefetch = new(dataset, index, cancellation, Task.FromResult<PrefetchedPhoto?>(cached));
                return;
            }
        }
        var work = Task.Run(async () =>
        {
            bool entered = false;
            try
            {
                // 已失效的 WIC 解码可能尚未返回。等待它释放资源，始终只后台解码一张。
                await Task.Delay(25, token).ConfigureAwait(false);
                await _prefetchGate.WaitAsync(token).ConfigureAwait(false);
                entered = true;
                var stamp = BatchImageStamp.Read(path);
                long pixelBudget;
                using (var stream = File.OpenRead(path))
                {
                    var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation,
                        BitmapCacheOption.None).Frames[0];
                    long bytesPerPixel = Math.Max(4, (frame.Format.BitsPerPixel + 7) / 8);
                    pixelBudget = (64L << 20) - (long)frame.PixelWidth * frame.PixelHeight * bytesPerPixel;
                    if (pixelBudget < 0) return null;
                }
                if (token.IsCancellationRequested)
                    return null;
                var photo = DecodePhoto(path);
                // 预读时一并缓存适应窗口的显示图。几何、推理和放大始终使用原始分辨率。
                BitmapSource? overview = null;
                if (!token.IsCancellationRequested && pixelBudget >= 12L << 20 &&
                    Math.Max(photo.PixelWidth, photo.PixelHeight) > 2560 && photo.Format.BitsPerPixel <= 32)
                {
                    using var input = File.OpenRead(path);
                    var small = new BitmapImage();
                    small.BeginInit();
                    small.CacheOption = BitmapCacheOption.OnLoad;
                    small.StreamSource = input;
                    if (photo.PixelWidth >= photo.PixelHeight) small.DecodePixelWidth = 1664;
                    else small.DecodePixelHeight = 1664;
                    small.EndInit();
                    small.Freeze();
                    overview = small;
                }
                return !token.IsCancellationRequested && stamp == BatchImageStamp.Read(path)
                    ? new PrefetchedPhoto(photo, stamp, overview) : null;
            }
            catch (Exception)
            {
                // 预读属于优化。正常加载路径负责报告文件错误，并读取最新标签。
                return null;
            }
            finally
            {
                if (entered)
                    _prefetchGate.Release();
            }
        });
        _prefetch = new(dataset, index, cancellation, work);
    }

    private static AnnotationImageState GetImageState(YoloAnnotationFile? labels, bool failed) =>
        failed ? AnnotationImageState.Error :
        labels?.Snapshot.Text == null ? AnnotationImageState.Unlabeled :
        labels.Shapes.Length == 0 ? AnnotationImageState.Negative : AnnotationImageState.Labeled;

    private bool MatchesImage(object item)
    {
        var image = (AnnotationImage)item;
        if (!image.Name.Contains(ImageSearch.Text.Trim(), StringComparison.OrdinalIgnoreCase))
            return false;
        return ImageFilter.SelectedIndex switch
        {
            1 => image.State == AnnotationImageState.Unlabeled,
            2 => image.State == AnnotationImageState.Labeled,
            3 => image.State == AnnotationImageState.Negative,
            4 => image.State == AnnotationImageState.Error,
            5 => image.BatchReview?.State == BatchReviewState.Pending,
            6 => image.BatchReview?.State == BatchReviewState.Failed,
            _ => true
        };
    }

    private int FindAdjacentImage(int direction)
    {
        if (_dataset == null)
            return -1;
        int cursor = _navigationIndex >= 0 ? _navigationIndex : _imageIndex;
        if (ImageFilter.SelectedIndex <= 0 && string.IsNullOrWhiteSpace(ImageSearch.Text))
        {
            int adjacent = cursor + direction;
            return adjacent >= 0 && adjacent < _dataset.Images.Length ? adjacent : -1;
        }
        // 筛选视图保持原始图像顺序。当前图被过滤时也可从原始编号定位邻居。
        var rows = ImageList.Items;
        int first = 0, end = rows.Count;
        int target = direction > 0 ? cursor + 1 : cursor;
        while (first < end)
        {
            int middle = first + (end - first) / 2;
            if (((AnnotationImage)rows[middle]).Index < target)
                first = middle + 1;
            else
                end = middle;
        }
        int adjacentRow = direction > 0 ? first : first - 1;
        return adjacentRow >= 0 && adjacentRow < rows.Count ? ((AnnotationImage)rows[adjacentRow]).Index : -1;
    }

    private void RefreshImageFilter(bool updateButtons = true, bool refreshExisting = true)
    {
        if (_dataset == null || ImageList.ItemsSource == null)
            return;
        var view = CollectionViewSource.GetDefaultView(ImageList.ItemsSource);
        bool filtered = ImageFilter.SelectedIndex > 0 || !string.IsNullOrWhiteSpace(ImageSearch.Text);
        _synchronizing = true;
        try
        {
            if (filtered && view.Filter == null)
                view.Filter = MatchesImage;
            else if (!filtered && view.Filter != null)
                view.Filter = null;
            else if (filtered && refreshExisting)
                view.Refresh();
            SyncImageSelection();
        }
        finally { _synchronizing = false; }
        if (updateButtons)
            UpdateButtons();
    }

    private readonly System.Windows.Threading.DispatcherTimer _searchTimer = new() { Interval = TimeSpan.FromMilliseconds(150) };
    private void ImageSearch_Changed(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        if (_dataset?.Images.Length is not > 1000 || ImageSearch.Text.Length == 0) { RefreshImageFilter(); return; }
        _searchTimer.Tick -= ApplySearch;
        _searchTimer.Tick += ApplySearch;
        _searchTimer.Start();
    }
    private void ApplySearch(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        if (!_closed) RefreshImageFilter();
    }

    private void ImageFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        RefreshImageFilter();
        StartImageInspection();
    }

    private async void StartImageInspection()
    {
        if (_dataset is not AnnotationDataset dataset || ImageFilter.SelectedIndex is <= 0 or > 4 ||
            ReferenceEquals(_inspectedDataset, dataset))
            return;
        _imageInspection?.Cancel();
        using var inspection = new CancellationTokenSource();
        _imageInspection = inspection;
        _inspectedDataset = dataset;
        var images = dataset.Images.Select(image => (Image: image, Revision: image.Revision)).ToArray();
        UpdateButtons();
        try
        {
            var states = await Task.Run(() =>
            {
                var results = new AnnotationImageState[images.Length];
                for (int i = 0; i < images.Length; i++)
                {
                    inspection.Token.ThrowIfCancellationRequested();
                    var image = images[i].Image;
                    try
                    {
                        using var stream = File.OpenRead(image.Path);
                        var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation,
                            BitmapCacheOption.None).Frames[0];
                        var label = YoloAnnotationFile.Read(image.Label, new Size(frame.PixelWidth, frame.PixelHeight), dataset.Options, inspection.Token);
                        results[i] = GetImageState(label, false);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                        or InvalidDataException or ArgumentException or FormatException or System.Runtime.InteropServices.COMException)
                    {
                        results[i] = AnnotationImageState.Error;
                    }
                }
                return results;
            }, inspection.Token);
            if (_closed || !ReferenceEquals(_dataset, dataset))
                return;
            for (int i = 0; i < images.Length; i++)
            {
                if (i % 256 == 255) await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Background);
                if (_closed || inspection.IsCancellationRequested) return;
                var (image, revision) = images[i];
                if (image.Revision == revision && image.Index != _imageIndex)
                    image.SetState(states[i]);
            }
        }
        catch (OperationCanceledException) when (inspection.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_imageInspection, inspection))
            {
                _imageInspection = null;
                if (!_closed)
                    RefreshImageFilter();
            }
        }
    }
}
