using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Features.Promotions;

public partial class DrivePicker : Window
{
    private readonly IPromotionDrive drive;
    private readonly bool folders;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Stack<PromotionItem> path = new();
    public PromotionItem[] Items { get; private set; } = [];
    public DrivePicker(IPromotionDrive drive, bool folders, string account)
    {
        this.drive = drive;
        this.folders = folders;
        InitializeComponent();
        Title = (folders ? "选择网盘目标目录" : "添加网盘素材") + " · " + account;
        Choose.Content = folders ? "选择目录" : "添加文件";
        Loaded += async (_, _) => await LoadDirectory(null);
        Closed += (_, _) => { lifetime.Cancel(); lifetime.Dispose(); };
    }

    private async Task LoadDirectory(PromotionItem? next, bool up = false)
    {
        var directory = next?.Path ?? "/";
        Listing.IsEnabled = Choose.IsEnabled = Up.IsEnabled = false;
        Hint.Text = "正在读取目录…";
        var token = lifetime.Token;
        try
        {
            var items = await drive.ListAsync(directory, token);
            if (token.IsCancellationRequested) return;
            if (up) path.Pop();
            else if (next is not null) path.Push(next);
            Listing.ItemsSource = items.Where(i => !folders || i.Folder).OrderByDescending(i => i.Folder).ToArray();
            Listing.UnselectAll();
            Folder.Text = directory;
            Folder.ToolTip = directory;
            Hint.Text = folders ? "双击进入目录，按 Ctrl 多选。不选时使用当前目录，根目录除外。" :
                "双击进入目录，按 Ctrl 或 Shift 可多选文件。";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            if (!token.IsCancellationRequested) Hint.Text = "目录读取失败，请检查账号和网络后重试。";
        }
        finally
        {
            if (!token.IsCancellationRequested)
            {
                Up.IsEnabled = path.Count > 0;
                Listing.IsEnabled = Choose.IsEnabled = Listing.ItemsSource is not null;
            }
        }
    }
    private async void GoUp(object sender, RoutedEventArgs e) => await LoadDirectory(path.Skip(1).FirstOrDefault(), true);
    private async void EnterFolder(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject clicked && ItemsControl.ContainerFromElement(Listing, clicked)
            is DataGridRow { Item: PromotionItem { Folder: true } dir }) await LoadDirectory(dir);
    }
    private async void Navigate(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || Listing.SelectedItem is not PromotionItem { Folder: true } dir) return;
        e.Handled = true;
        await LoadDirectory(dir);
    }
    private void Accept(object sender, RoutedEventArgs e)
    {
        var chosen = Listing.SelectedItems.Cast<PromotionItem>().ToArray();
        if (folders && chosen.Length == 0 && path.TryPeek(out var current)) chosen = [current];
        if (chosen.Length == 0 || chosen.Any(i => i.Folder != folders))
        {
            Hint.Text = folders ? "请选中子目录，不能对整个网盘操作。" : "请只选文件，双击文件夹可进入。";
            return;
        }
        Items = chosen;
        DialogResult = true;
    }
}
