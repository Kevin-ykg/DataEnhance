using System.Windows;
using System.Windows.Controls.Primitives;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private double? _logHeight;

    private void UpdateWorkspaceLayout()
    {
        bool annotating = ReferenceEquals(_tabs.SelectedItem, _annotationTab);
        bool splitting = ReferenceEquals(_tabs.SelectedItem, _splitTab);
        // 划分页有自己的进度区。切到划分页浏览时，正在运行的裁切或增强仍可从底栏停止。
        bool previewing = _tabs.SelectedItem is System.Windows.Controls.TabItem { Tag: "preview" };
        _processingPanel.Visibility = !annotating && (_busy || (!splitting && (!previewing || _currentLog != null)))
            ? Visibility.Visible : Visibility.Collapsed;
    }

    // 布局值使用 WPF 逻辑像素。拖动结果随窗口高度重新限制，以保持操作区可见。
    private void ApplyResponsiveLayout()
    {
        if (ActualHeight <= 0)
            return;
        _log.Height = _logHeight.HasValue
            ? Math.Clamp(_logHeight.Value, 48, Math.Max(48, ActualHeight * .42))
            : Math.Clamp(ActualHeight * .14, 52, 150);
        _tabs.Tag = ActualWidth < 1020 ? "compact" : "full";
    }

    private void ResizeLog_DragDelta(object sender, DragDeltaEventArgs e)
    {
        _logHeight = _log.Height - e.VerticalChange;
        ApplyResponsiveLayout();
        _logHeight = _log.Height;
    }

}
