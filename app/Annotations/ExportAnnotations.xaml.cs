using System.IO;
using System.Windows;

namespace DataEnhance.Annotations;

public partial class ExportAnnotations : Window
{
    internal ExportOptions? Options { get; private set; }

    internal ExportAnnotations(AnnotationTask task, string defaultDirectory)
    {
        InitializeComponent();
        FormatList.SelectionChanged += (_, _) =>
        {
            if (FormatList.SelectedItem is AnnotationExporter.FormatChoice format)
                Loss.Text = format.Value switch
                {
                    ExportFormat.Voc => "仅 Det · XML 像素坐标，整数边界可能产生舍入误差。",
                    ExportFormat.Dota => "仅 Obb · 四点像素坐标和类别名，不保留角度参数。",
                    ExportFormat.LabelMe => "按图像保存 JSON · Obb 以多边形表示，角度需由顶点还原。",
                    ExportFormat.Coco => "汇总 JSON · 边界框为轴对齐外接框，旋转信息请读取四边形轮廓。",
                    _ => $"YOLO {task} · 归一化坐标，类别名由配套的类别文件提供。"
                };
        };
        FormatList.ItemsSource = AnnotationExporter.Choices(task);
        FormatList.SelectedIndex = 0;
        Destination.Editor.Text = defaultDirectory;
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        string directory = Destination.Editor.Text.Trim();
        if (!Directory.Exists(directory))
        {
            ErrorText.Text = "请选择有效的导出目录。";
            return;
        }
        var format = (AnnotationExporter.FormatChoice)FormatList.SelectedItem;
        Options = new(format.Value, directory, CurrentImageOnly.IsChecked == true, CopyImages.IsChecked == true);
        DialogResult = true;
    }
}
