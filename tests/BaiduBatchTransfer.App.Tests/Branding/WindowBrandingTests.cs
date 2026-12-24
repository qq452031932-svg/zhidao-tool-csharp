using System.Runtime.CompilerServices;
using System.Windows.Media.Imaging;
using System.Xml.Linq;

namespace BaiduBatchTransfer.App.Tests.Branding;

public sealed class WindowBrandingTests
{
    private const string ProductIconResource = "{DynamicResource ProductWindowIcon}";
    private const string ProductIconPackUri = "/知道综合工具;component/Assets/Branding/知道综合工具.ico";
    private static readonly XNamespace Presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
    private static readonly XNamespace Xaml = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Fact]
    public void AppDefinesOneFrozenCanonicalWindowIcon()
    {
        var appProject = AppProjectDirectory();
        var definitions = Directory
            .EnumerateFiles(appProject, "*.xaml", SearchOption.AllDirectories)
            .Select(XDocument.Load)
            .SelectMany(document => document.Descendants())
            .Where(element => (string?)element.Attribute(Xaml + "Key") == "ProductWindowIcon")
            .ToArray();

        var resource = Assert.Single(definitions);
        Assert.Equal("WindowIconExtension", resource.Name.LocalName);
        Assert.Equal(ProductIconPackUri, (string?)resource.Attribute("Source"));
        var app = XDocument.Load(Path.Combine(appProject, "App.xaml"));
        Assert.Contains(app.Descendants(Presentation + "ResourceDictionary"),
            entry => (string?)entry.Attribute("Source") == "Styles/ProductBranding.xaml");
        var shell = XDocument.Load(Path.Combine(appProject, "MainWindow.xaml"));
        Assert.Contains(shell.Descendants(Presentation + "Image"),
            entry => (string?)entry.Attribute("Source") == "{DynamicResource ProductAvatar}");
    }

    [Fact]
    public async Task WindowUsesSmallEmbeddedIconAndSidebarKeepsItsHighResolutionAvatar()
    {
        await RunStaAsync(() =>
        {
            var resources = new System.Windows.ResourceDictionary
            {
                Source = new Uri("/知道综合工具;component/Styles/ProductBranding.xaml", UriKind.Relative)
            };
            var icon = Assert.IsAssignableFrom<BitmapFrame>(resources["ProductWindowIcon"]);
            Assert.True(icon.IsFrozen);
            Assert.IsType<PngBitmapDecoder>(icon.Decoder);
            Assert.Equal(icon.PixelHeight, icon.PixelWidth);
            Assert.Contains(icon.PixelWidth, new[] { 16, 24, 32, 48, 64, 128, 256 });
            var avatar = Assert.IsType<BitmapImage>(resources["ProductAvatar"]);
            Assert.True(avatar.IsFrozen);
            Assert.Equal(640, avatar.PixelWidth);
            Assert.Equal(640, avatar.PixelHeight);
        });
    }

    [Theory]
    [InlineData(16, 16)]
    [InlineData(24, 24)]
    [InlineData(32, 32)]
    [InlineData(40, 48)]
    [InlineData(48, 48)]
    [InlineData(64, 64)]
    [InlineData(80, 128)]
    [InlineData(256, 256)]
    public void SelectsTheNearestLargerFrameForWindowsScaling(int requested, int expected)
    {
        using var stream = File.OpenRead(Path.Combine(AppProjectDirectory(), "Assets", "Branding", "知道综合工具.ico"));
        var frame = Styles.WindowIconExtension.ReadFrame(stream, requested);
        Assert.Equal(expected, frame.PixelWidth);
        Assert.Equal(expected, frame.PixelHeight);
        Assert.True(frame.IsFrozen);
    }

    [Fact]
    public void EveryProductionWindowUsesTheSharedProductIcon()
    {
        var windows = ProductionWindows();

        Assert.True(windows.Count >= 12, $"Expected at least the current 12 production windows, but found {windows.Count}.");
        foreach (var window in windows)
        {
            Assert.Equal(ProductIconResource, (string?)window.Document.Root!.Attribute("Icon"));
            Assert.DoesNotContain("Assets/Branding/", window.Text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Assets\\Branding\\", window.Text, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void MainWindowUsesTheExactProductTitleAndNoWindowUsesTheStaleProductTitle()
    {
        var windows = ProductionWindows();
        var mainWindow = Assert.Single(windows, window =>
            Path.GetFileName(window.Path).Equals("MainWindow.xaml", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("知道综合工具", (string?)mainWindow.Document.Root!.Attribute("Title"));
        foreach (var window in windows)
            Assert.DoesNotContain("百度批量转存", window.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CanonicalProductPngLoadsThroughTheWpfResourcePack()
    {
        await RunStaAsync(() =>
        {
            var assemblyName = typeof(App).Assembly.GetName().Name;
            var resourceUri = new Uri(
                $"/{assemblyName};component/Assets/Branding/知道综合工具.png",
                UriKind.Relative);
            var resource = System.Windows.Application.GetResourceStream(resourceUri);
            Assert.NotNull(resource);
            using var stream = resource.Stream;
            var image = BitmapFrame.Create(
                stream,
                BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad);
            image.Freeze();

            Assert.True(image.IsFrozen);
            Assert.True(image.PixelWidth > 0);
            Assert.True(image.PixelHeight > 0);
        });
    }

    private static IReadOnlyList<WindowXaml> ProductionWindows() => Directory
        .EnumerateFiles(AppProjectDirectory(), "*.xaml", SearchOption.AllDirectories)
        .Select(path => new WindowXaml(path, File.ReadAllText(path), XDocument.Load(path)))
        .Where(file => file.Document.Root?.Name == Presentation + "Window")
        .OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    private static Task RunStaAsync(Action action)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                action();
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
            }
        })
        {
            IsBackground = true,
            Name = "WindowBrandingTests WPF resource loader",
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return completion.Task;
    }

    private static string AppProjectDirectory() => Path.Combine(
        RepositoryRoot(), "src", "BaiduBatchTransfer.App");

    private static string RepositoryRoot([CallerFilePath] string sourceFilePath = "")
    {
        var current = new DirectoryInfo(Path.GetDirectoryName(sourceFilePath)!);
        while (current is not null)
        {
            if (File.Exists(Path.Combine(current.FullName, "BaiduBatchTransfer.sln"))) return current.FullName;
            current = current.Parent;
        }

        throw new DirectoryNotFoundException("Repository root was not found.");
    }

    private sealed record WindowXaml(string Path, string Text, XDocument Document);
}
