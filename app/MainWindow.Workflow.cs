using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DataEnhance.Annotations;

namespace DataEnhance;

public sealed partial class MainWindow
{
    private string SelectedOperation => (string)((TabItem)_tabs.SelectedItem).Tag;

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation) return;
        var op = SelectedOperation;
        var page = _pages[op];
        string key = op + "/" + page.TaskName;
        var history = WorkspaceHistory.Current;
        try
        {
            if (((Button)sender).Tag is "savePreset")
            {
                history.Presets[key] = Collect(page).Where(pair => page.Defaults.ContainsKey(pair.Key)).ToDictionary();
                history.Save();
                _status.Text = $"已保存 {page.TaskName} 参数预设";
                return;
            }
            var settings = ((Button)sender).Tag is "reset" ? page.Defaults : history.Presets.GetValueOrDefault(key);
            if (settings == null) { _status.Text = "此任务尚未保存参数预设"; return; }
            foreach (var (field,value) in settings)
            {
                if (page.Rules.ContainsKey(field)) page.Fields[field].Text = value;
                if (page.Checks.TryGetValue(field,out var check)) check.IsChecked = value == "1";
            }
            _status.Text = "参数已更新";
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async void TrialFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation) return;
        var op = SelectedOperation;
        var page = _pages[op];
        var choose = new Microsoft.Win32.OpenFileDialog { InitialDirectory=page.Fields["images"].Text,
            Multiselect=true, Filter="图像|*.png;*.jpg;*.jpeg;*.bmp;*.tif;*.tiff", Title="从当前输入选择 1～3 张图像" };
        if (choose.ShowDialog(this)==true)
            await RunBatch(page,op,BatchMode.Trial,selected:choose.FileNames);
    }

    private async void GridPreview_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation) return;
        try
        {
            var a = Collect(_pages["tile"]);
            int w=int.Parse(a["width"]), h=int.Parse(a["height"]);
            int dx=w-int.Parse(a["overlapX"]), dy=h-int.Parse(a["overlapY"]);
            if (dx<=0 || dy<=0) throw new ArgumentException("重叠必须小于对应尺寸。");
            var bitmap = await Task.Run(() =>
            {
                var file = DatasetFiles.ListImages(DatasetFiles.RequireDirectory(a["images"]),a["recursive"]=="1")
                    .FirstOrDefault(f=>!DatasetFiles.IsWorkerTemporaryImage(f)) ?? throw new IOException("没有可用图像");
                return AnnotationEditor.DecodePhoto(file);
            });
            int width = bitmap.PixelWidth, height=bitmap.PixelHeight;
            long nx=1+(Math.Max(0,width-w)+(long)dx-1)/dx, ny=1+(Math.Max(0,height-h)+(long)dy-1)/dy;
            var drawing = new DrawingGroup();
            using (var dc = drawing.Open())
            {
                dc.DrawRectangle(Brushes.Black,null,new Rect(0,0,Math.Max(w,width),Math.Max(h,height)));
                dc.DrawImage(bitmap,new Rect(0,0,width,height));
                var pen = new Pen(Brushes.Cyan,Math.Max(1,width/700.0));
                if (nx*ny<=5000)
                    for(int y=0;y<ny;y++) for(int x=0;x<nx;x++)
                        dc.DrawRectangle(null,pen,new Rect(Math.Min(x*dx,Math.Max(0,width-w)),Math.Min(y*dy,Math.Max(0,height-h)),w,h));
            }
            new Window { Title=$"首图 {width}×{height} · 步长 {dx}×{dy} · 过滤前 {nx*ny} 块 · 右/下补边 {Math.Max(0,w-width)}/{Math.Max(0,h-height)} px" +
                (nx*ny>5000?" · 网格过密，省略绘制":""), Width=Math.Min(880, ActualWidth), Height=Math.Min(650,ActualHeight), Owner=this,
                WindowStartupLocation=WindowStartupLocation.CenterOwner,Background=Brushes.Black, Content=new Image{Source=new DrawingImage(drawing)} }.ShowDialog();
        }
        catch (Exception ex) { _status.Text=ex.Message; }
    }

    private async void UseResult_Click(object sender, RoutedEventArgs e)
    {
        if (!CanStartOperation) return;
        var page = _pages[SelectedOperation];
        if (!page.Reports.TryGetValue(page.TaskName,out var report) || !Directory.Exists(report.OutImages))
        { _status.Text="请先完成处理。"; return; }
        if ((report.Failures.Count > 0 || report.Summary.Contains("已停止")) && MessageBox.Show("此批存在失败或部分输出，仍继续使用？","确认结果",MessageBoxButton.YesNo)!=MessageBoxResult.Yes) return;
        var options = new AnnotationOptions(report.OutImages,report.OutLabels,report.Classes,Enum.Parse<AnnotationTask>(report.Task),
            true,report.Degrees,report.AngleOutput);
        if (((Button)sender).Tag is "splitResult")
        {
            _splitPage.Add(options);
            _tabs.SelectedItem = _splitTab;
            return;
        }
        var preview = _pages["preview"];
        _tabs.SelectedItem = _tabs.Items.Cast<TabItem>().First(item=>Equals(item.Tag,"preview"));
        preview.TaskSettings.SetOptions(options);
        preview.Fields["single"].Text="";
        preview.Fields["images"].Text=options.Source;
        preview.Fields["labels"].Text=options.Labels;
        preview.Fields["classes"].Text=options.Classes;
        preview.Checks["recursive"].IsChecked=true;
        await LoadPreview();
    }
}
