using System.IO;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class AnnotationEditor
{
    private string? _lastExportDirectory;

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_loading || _dataset is not AnnotationDataset dataset)
            return;
        var dialog = new ExportAnnotations(dataset.Options.Task,
            _lastExportDirectory ?? Path.GetDirectoryName(dataset.Labels) ?? dataset.Labels) { Owner = Window.GetWindow(this) };
        var states = dataset.Images.CountBy(item => item.State).ToDictionary();
        dialog.Scope.Text = $"共 {dataset.Images.Length} 张 · 已标注 {states.GetValueOrDefault(AnnotationImageState.Labeled)}" +
            $" · 负样本 {states.GetValueOrDefault(AnnotationImageState.Negative)} · 未标注 {states.GetValueOrDefault(AnnotationImageState.Unlabeled)}" +
            $" · 待检查 {states.GetValueOrDefault(AnnotationImageState.Unchecked)} · 异常 {states.GetValueOrDefault(AnnotationImageState.Error)}" +
            $"\n当前图像 {_shapes.Length} 个对象 · 待审候选不参与导出";
        if (dialog.ShowDialog() != true || dialog.Options is not ExportOptions options)
            return;
        _lastExportDirectory = options.Directory;
        if (options.CurrentOnly && BatchReviewIncomplete && Dirty)
        {
            ShowNote("请完成当前图像的候选复核后再导出。");
            return;
        }

        // 批量复核中尚未确认的编辑不进入导出快照。
        ExportFrame? current = CanEdit && ((Dirty && !BatchReviewIncomplete) || _snapshot?.Text != null)
            ? new(dataset.Images[_imageIndex], ImageSize, AnnotationExporter.ColorDepth(_image!.Photo!.Format),
                BatchReviewIncomplete ? _saved : _shapes)
            : null;
        if (options.CurrentOnly && current == null)
        {
            ShowNote("当前图像没有可导出的标注记录。可先保存空标签。", true);
            return;
        }

        var result = await RunDatasetOperation("导出", (progress, cancellation) =>
            AnnotationExporter.ExportWithProgress(dataset, current, options, progress, cancellation));
        if (result != null)
        {
            OpenExport.Tag = result.Directory;
            OpenExport.IsEnabled = true;
            WorkspaceHistory.Current.Record($"导出 {options.Format} · {result.Images} 张 · {result.Directory}");
            ShowNote($"已导出 {result.Images} 张图像的标签和 {result.Objects} 个对象 · {result.Directory}");
        }
    }

    private void OpenExport_Click(object sender, RoutedEventArgs e)
    {
        if (OpenExport.Tag is not string path || !Directory.Exists(path)) { ShowNote("导出目录已移动。", true); return; }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception ex) { ShowNote(ex.Message, true); }
    }
}
