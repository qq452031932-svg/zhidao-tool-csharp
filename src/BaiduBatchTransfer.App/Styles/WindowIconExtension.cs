using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Markup;
using System.Windows.Media.Imaging;

namespace BaiduBatchTransfer.App.Styles;

/// <summary>当前 ICO 的每一帧都是独立 PNG，WPF 不能直接解码整个文件。</summary>
[MarkupExtensionReturnType(typeof(BitmapSource))]
public sealed class WindowIconExtension : MarkupExtension
{
    private const int SystemIconWidth = 11; // SM_CXICON
    public string Source { get; set; } = "";

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        using var stream = System.Windows.Application.GetResourceStream(new Uri(Source, UriKind.Relative)).Stream;
        var pixels = GetSystemMetrics(SystemIconWidth);
        return ReadFrame(stream, pixels > 0 ? pixels : 32);
    }

    internal static BitmapFrame ReadFrame(Stream stream, int pixels)
    {
        using var reader = new BinaryReader(stream, System.Text.Encoding.UTF8, leaveOpen: true);
        if (reader.ReadUInt16() != 0 || reader.ReadUInt16() != 1)
            throw new InvalidDataException("窗口图标文件头无效。");
        var count = reader.ReadUInt16();
        var frames = new List<(int Width, int Length, int Offset)>(count);
        for (var i = 0; i < count; i++)
        {
            var width = reader.ReadByte();
            stream.Seek(7, SeekOrigin.Current);
            frames.Add((width == 0 ? 256 : width, reader.ReadInt32(), reader.ReadInt32()));
        }

        // 系统需要 40 像素等非标准尺寸时，优先缩小更大一档的图片。
        var frame = frames.OrderBy(f => f.Width < pixels).ThenBy(f => Math.Abs(f.Width - pixels)).First();
        stream.Position = frame.Offset;
        using var png = new MemoryStream(reader.ReadBytes(frame.Length), writable: false);
        var bitmap = BitmapFrame.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        bitmap.Freeze();
        return bitmap;
    }
}
