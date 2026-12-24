using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace BaiduBatchTransfer.App.Features.Exclusions;

public partial class FileExclusionView : UserControl
{
    private FileExclusionViewModel Model => (FileExclusionViewModel)DataContext;
    public FileExclusionView(FileExclusionViewModel model)
    {
        InitializeComponent();
        DataContext = model;
    }

    private void Run(Action operation)
    {
        try { operation(); }
        catch (Exception e)
        {
            var text = e is ArgumentException ? e.Message : "无法读取或保存，请检查规则文件及目录权限。";
            MessageBox.Show(Window.GetWindow(this), text, "文件排除", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Save(object sender, RoutedEventArgs e) => Run(Model.Save);
    private void Restore(object sender, RoutedEventArgs e) => Run(Model.Load);
    private void UseTemplate(object sender, RoutedEventArgs e) => Run(Model.ApplyTemplate);
    private void SavePreset(object sender, RoutedEventArgs e) => Run(() =>
    {
        Model.SaveAs(PresetName.Text);
        PresetName.Clear();
    });
    private void DeletePreset(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(Window.GetWindow(this), $"删除模板「{Model.Template}」？", "文件排除",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) == MessageBoxResult.Yes)
            Run(Model.DeleteTemplate);
    }
    private void ImportRules(object sender, RoutedEventArgs e) => Run(() =>
    {
        var dialog = new OpenFileDialog { Title = "导入规则或追加关键词", Filter = "排除规则或 UTF-8 关键词|*.json;*.txt" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Model.Import(dialog.FileName);
    });
    private void ExportRules(object sender, RoutedEventArgs e) => Run(() =>
    {
        var dialog = new SaveFileDialog { Title = "导出文件排除规则", FileName = "文件排除规则.json", Filter = "规则文件|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) Model.Export(dialog.FileName);
    });
}
