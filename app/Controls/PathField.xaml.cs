using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace DataEnhance.Controls;

/// <summary>公用路径输入控件，分别处理提示文本、值修改和用户重新选择同一路径。</summary>
public partial class PathField : UserControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(PathField), new PropertyMetadata(""));
    public static readonly DependencyProperty PlaceholderProperty =
        DependencyProperty.Register(nameof(Placeholder), typeof(string), typeof(PathField), new PropertyMetadata(""));
    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }
    public string Placeholder
    {
        get => (string)GetValue(PlaceholderProperty);
        set => SetValue(PlaceholderProperty, value);
    }
    public string Kind { get; set; } = "dir";
    public TextBox Editor => Input;
    public event EventHandler? PathReloaded;

    public PathField()
    {
        InitializeComponent();
        UpdateWatermark();
        Input.AllowDrop = true;
        Input.PreviewDragOver += (_,e) =>
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        };
        Input.PreviewDrop += (_,e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is string[] { Length: 1 } paths)
                Input.Text = paths[0];
            e.Handled = true;
        };
        Input.ContextMenu = new ContextMenu();
        var copy = new MenuItem {Header="复制完整路径"};
        copy.Click += (_,_) => { Input.SelectAll(); Input.Copy(); };
        Input.ContextMenu.Items.Add(copy);
        Input.ContextMenu.Items.Add(new MenuItem {Header="粘贴",Command=System.Windows.Input.ApplicationCommands.Paste, CommandTarget=Input});
    }

    private void UpdateWatermark()
    {
        if (Watermark != null && Input != null)
            Watermark.Visibility = string.IsNullOrWhiteSpace(Input.Text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Input_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateWatermark();
        Input.ToolTip = Input.Text;
        PathReloaded?.Invoke(this, EventArgs.Empty);
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? selected = null;
            if (Kind == "dir")
            {
                var dialog = new OpenFolderDialog { Title = Title };
                if (Directory.Exists(Input.Text))
                    dialog.InitialDirectory = Input.Text;
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FolderName;
            }
            else if (Kind == "save")
            {
                var dialog = new SaveFileDialog { Filter = "HALCON 字典 (*.hdict)|*.hdict", DefaultExt = ".hdict",
                                                  OverwritePrompt = true };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FileName;
            }
            else
            {
                var dialog = new OpenFileDialog { Filter = Kind switch {
                    "hdict" => "HALCON 字典 (*.hdict)|*.hdict", "json" => "类别信息 (*.json)|*.json",
                    "classes" => "类别信息 (*.json;*.txt)|*.json;*.txt",
                    _ => "图像|*.jpg;*.jpeg;*.png;*.bmp;*.tif;*.tiff|所有文件|*.*"
                } };
                if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    selected = dialog.FileName;
            }
            if (selected != null)
            {
                // 同一路径也可能已有新数据，手动重选时仍通知页面刷新。
                bool same = string.Equals(Input.Text, selected, StringComparison.Ordinal);
                Input.Text = selected;
                if (same)
                    PathReloaded?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "路径选择错误");
        }
    }
}
