using DataEnhance.Annotations;
using System.Windows.Controls;
using System.IO;
using System.Windows;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private readonly List<string> _previewFiles = new();
    private int _previewIndex;
    private Dictionary<string,int>? _previewStems;
    private bool _checkingNative;

    private sealed record PreviewClassRow(int Id, string Name);
    private Dictionary<int, string> _previewClasses = new();
    private string _previewClassSource = "请先加载数据";

    /// <summary>优先使用指定的类别 JSON。自动发现多个文件时逐项比较映射，冲突时先显示原始 ID。</summary>
    private void LoadPreviewClasses(Dictionary<string, string> a)
    {
        _previewClasses.Clear();
        _previewClassSource = "未找到 class_info.json；仅显示当前图像的类别 ID。";
        try
        {
            if (!string.IsNullOrWhiteSpace(a["classes"]))
            {
                string path = DatasetFiles.RequireFile(a["classes"]);
                _previewClasses = Path.GetExtension(path).Equals(".txt", StringComparison.OrdinalIgnoreCase)
                    ? AnnotationDataset.ReadTextClasses(AnnotationFileSnapshot.Read(path).Text ?? "")
                    : DatasetFiles.ReadClassInfo(path);
                _previewClassSource = $"已加载 {Path.GetFileName(a["classes"])}";
                return;
            }
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Probe(string? dir)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                    return;
                string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
                string local = Path.Combine(full, "class_info.json");
                if (File.Exists(local))
                    candidates.Add(local);
                string? parent = Directory.GetParent(full)?.FullName;
                if (parent != null)
                {
                    string upper = Path.Combine(parent, "class_info.json");
                    if (File.Exists(upper))
                        candidates.Add(upper);
                }
            }
            Probe(a["labels"]);
            if (!string.IsNullOrWhiteSpace(a["single"]))
                Probe(Path.GetDirectoryName(Path.GetFullPath(a["single"])));
            else
                Probe(a["images"]);
            if (candidates.Count == 0)
                return;
            var maps = candidates.Select(path => (Path: path, Classes: DatasetFiles.ReadClassInfo(path))).ToList();
            var first = maps[0].Classes;
            if (maps.Any(map => map.Classes.Count != first.Count ||
                                first.Any(entry => !map.Classes.TryGetValue(entry.Key, out string? name) || name != entry.Value)))
            {
                _previewClassSource = "发现多份不一致的 class_info.json，请手动选择类别文件；暂仅显示 ID。";
                return;
            }
            _previewClasses = first;
            _previewClassSource = $"自动加载 class_info.json（{first.Count} 个类别）";
        }
        catch (Exception ex)
        {
            _previewClassSource = "类别信息无效：请检查或手动选择 JSON；暂仅显示 ID。";
            Append("类别信息读取失败：" + ex.Message, true);
        }
    }

    private void ShowPreviewClasses(IEnumerable<int> currentIds)
    {
        var rows = _previewClasses.Select(kv => new PreviewClassRow(kv.Key, kv.Value)).ToList();
        foreach (int id in currentIds.Distinct().Order())
            if (!_previewClasses.ContainsKey(id))
                rows.Add(new PreviewClassRow(id, "（未提供类名）"));
        _classGrid.ItemsSource = rows;
        if (_previewFilter is int idFilter)
            _classGrid.SelectedItem = rows.FirstOrDefault(row => row.Id == idFilter);
        _classInfoStatus.Text = _previewClassSource;
    }

    // 预览期间锁定本页字段和任务类型，避免文件、类别表与当前任务串用。
    private void SetPreviewBusy(bool busy)
    {
        _previewBusy = busy;
        UpdateInteractionState();
    }

    private async Task LoadPreview()
    {
        if (!CanPreview)
            return;
        SetPreviewBusy(true);
        try
        {
            var a = Collect(_pages["preview"]);
            DatasetFiles.RequireDirectory(a["labels"]);
            var files = string.IsNullOrWhiteSpace(a["single"])
                ? await Task.Run(() => DatasetFiles.ListImages(DatasetFiles.RequireDirectory(a["images"]), a["recursive"] == "1")
                    .Where(file => !DatasetFiles.IsWorkerTemporaryImage(file)).ToList())
                : new List<string> { DatasetFiles.RequireFile(a["single"]) };
            _previewFiles.Clear();
            _previewFiles.AddRange(files);
            _previewStems = a["recursive"] == "1" && a["single"].Length == 0 ? CountImageStems(files) : null;
            if (_previewFiles.Count == 0)
                throw new IOException("没有可浏览图像");
            _previewIndex = 0;
            _previewFilter = null;
            LoadPreviewClasses(a);
            ShowPreviewClasses(Array.Empty<int>());
            await ShowPreviewCore();
        }
        catch (Exception ex)
        {
            ClearPreview(ex.Message);
            Append(ex.Message, true);
        }
        finally
        {
            SetPreviewBusy(false);
        }
    }

    private AnnotationShape[] _previewShapes = [];
    private AnnotationOptions? _previewOptions;
    private int? _previewFilter;

    private async Task MovePreview(int delta)
    {
        if (_checkingNative || !CanBrowseDuringBatch || _previewFiles.Count == 0) return;
        int next = Math.Clamp(_previewIndex + delta, 0, _previewFiles.Count-1);
        if (next == _previewIndex) return;
        _previewIndex = next;
        if (!_previewBusy) await ShowPreview();
    }

    private async Task ShowPreview()
    {
        if (!CanPreview || _previewFiles.Count == 0) return;
        SetPreviewBusy(true);
        try { await ShowPreviewCore(); }
        finally { SetPreviewBusy(false); }
    }

    private async Task ShowPreviewCore()
    {
        var a = Collect(_pages["preview"]);
        var options = new AnnotationOptions(a["single"].Length == 0 ? a["images"] : a["single"],
            a["labels"], a["classes"], Enum.Parse<AnnotationTask>(a["task"]), a["recursive"]=="1", a["degrees"]=="1",false);
        while (_previewFiles.Count > 0)
        {
            int index = _previewIndex;
            var file = _previewFiles[index];
            _previewOptions = options;
            try
            {
                var label = PreviewLabel(options, file);
                _previewInfo.Text = $"读取中 · {Path.GetFileName(file)}";
                var result = await Task.Run(() =>
                {
                    DatasetFiles.RequirePlainPath(file);
                    DatasetFiles.RequirePlainPath(label);
                    bool ambiguous = CheckAnnotationType(label,a["task"]);
                    var bitmap = AnnotationEditor.DecodePhoto(file);
                    var labels = YoloAnnotationFile.Read(label,new Size(bitmap.PixelWidth,bitmap.PixelHeight),options);
                    return (bitmap,labels,ambiguous);
                });
                if (index != _previewIndex) continue;
                _previewShapes = result.labels.Shapes;
                _image.SetPhoto(result.bitmap,options.Task,false);
                _image.SetTool(AnnotationTool.Pan);
                ShowPreviewClasses(_previewShapes.Select(x=>x.ClassId));
                FilterPreview();
                _jumpIndex.Text = (index+1).ToString();
                _paths.IsExpanded = false;
                _previewInfo.Text = $"{index+1}/{_previewFiles.Count}  {Path.GetFileName(file)}  | 对象：{_previewShapes.Length} | " +
                    (result.labels.Snapshot.Text == null ? "未找到标签" : _previewShapes.Length == 0 ? "空标签 · 负样本" : "已找到标注") + (result.ambiguous ? " | "+FourPointNotice : "");
            }
            catch (Exception ex)
            {
                if (index != _previewIndex) continue;
                _previewShapes = [];
                ShowPreviewClasses([]);
                _image.SetPhoto(null, options.Task, false);
                FilterPreview();
                _previewInfo.Text = $"{Path.GetFileName(file)} · {ex.Message}";
                Append(ex.Message,true);
            }
            break;
        }
    }

    private string PreviewLabel(AnnotationOptions options, string file) =>
        DatasetFiles.ResolveLabel(Directory.Exists(options.Source) ? options.Source : Path.GetDirectoryName(file)!,
            options.Labels, file, _previewStems);

    private async void NativePreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPreview || _previewOptions is not { } options || _previewFiles.Count == 0) return;
        var file = _previewFiles[_previewIndex];
        _checkingNative = true;
        SetPreviewBusy(true);
        try
        {
            var result = await PreviewRenderer.Render(file, PreviewLabel(options, file), options.Task.ToString(), options.Degrees);
            new Window
            {
                Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Title = $"原生核验 · 全部类别 · {result.Objects} 个对象 · {Path.GetFileName(file)}",
                Width = Math.Min(1100, ActualWidth), Height = Math.Min(740, ActualHeight),
                Background = System.Windows.Media.Brushes.Black, Content = new Image { Source = result.Image }
            }.ShowDialog();
        }
        catch (Exception ex) { _previewInfo.Text = ex.Message; }
        finally { _checkingNative = false; SetPreviewBusy(false); }
    }

    private void FilterPreview()
    {
        _classInfoStatus.Text = _previewClassSource + (_previewFilter is int current ? $" · 仅显示 ID {current}" : "");
        _image.SetOverlay(_previewFilter is int id ? _previewShapes.Where(s => s.ClassId == id).ToArray() : _previewShapes,
            -1, _previewClasses, 0);
    }
    private void ClassFilter_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_classGrid.SelectedItem is PreviewClassRow row) { _previewFilter = row.Id; FilterPreview(); }
    }
    private void ShowAll_Click(object sender, RoutedEventArgs e) { _classGrid.UnselectAll(); _previewFilter=null; FilterPreview(); }
    private void PreviewFit_Click(object sender, RoutedEventArgs e) => _image.Fit();
    private void PreviewActual_Click(object sender, RoutedEventArgs e) => _image.ZoomActualSize();
    private async void PreviewEdit_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation || _previewOptions == null || _previewFiles.Count == 0) return;
        _tabs.SelectedItem = _annotationTab;
        await _annotationEditor.OpenSource(_previewOptions, _previewFiles[_previewIndex]);
    }

    private void ClearPreview(string message)
    {
        _previewFiles.Clear();
        _previewOptions = null;
        _previewStems = null;
        _previewFilter = null;
        _image.SetPhoto(null, AnnotationTask.Det, false);
        _previewShapes = [];
        _image.SetOverlay([], -1, _previewClasses, 0);
        _previewInfo.Text = message;
        _previewClasses.Clear();
        _previewClassSource = "请先加载数据";
        _classGrid.ItemsSource = null;
        _classInfoStatus.Text = _previewClassSource;
    }

    private async void LoadPreview_Click(object sender, RoutedEventArgs e) => await LoadPreview();
    private async void PrevPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(-1);
    private async void NextPreview_Click(object sender, RoutedEventArgs e) => await MovePreview(1);
    private async void JumpPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CanPreview)
            return;
        if (int.TryParse(_jumpIndex.Text, out int n) && n >= 1 && n <= _previewFiles.Count)
        {
            _previewIndex = n - 1;
            await ShowPreview();
        }
    }
}
