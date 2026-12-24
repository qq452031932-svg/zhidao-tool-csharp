using System.IO;
using BaiduBatchTransfer.App.Features.Exclusions;
using BaiduBatchTransfer.Core.Domain;

namespace BaiduBatchTransfer.App.Tests.Features;

public sealed class FileExclusionTests
{
    [Theory]
    [InlineData("广告宣传.png", 5000, true)]
    [InlineData("解压密码-广告.txt", 1, false)]
    [InlineData("report.PdF", 1024, false)]
    [InlineData("report.pdf", 1023, true)]
    [InlineData("report.pdf.url", 2000, true)]
    [InlineData("REPORT.PDF.tmp", 2000, true)]
    [InlineData("report.pdfx", 3000, true)]
    [InlineData("群资料", null, true)]
    [InlineData("文件夹.pdf", null, false)]
    public void FileExclusion_UsesWhiteListAndExactSuffix(string name, int? bytes, bool skip)
    {
        var rules = new FileExclusionRules("广告，扫码", "*.URL；.lnk", "群资料", "pdf, png", "解压密码", 1024);
        Assert.Equal(skip, rules.Compile().Match(name, bytes).Skip);
    }

    [Fact]
    public void InvalidRulesCannotStart()
    {
        Assert.Throws<ArgumentException>(() => new FileExclusionRules().Compile());
        Assert.Throws<ArgumentException>(() => new FileExclusionRules(Only:".JPG", Extensions:"jpg").Compile());
        Assert.Throws<ArgumentException>(() => new FileExclusionRules(Extensions:"*").Compile());
    }

    [Fact]
    public void FileExclusion_SettingsAndImportRoundTrip()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var path = Path.Combine(dir.FullName, "settings.json");
            var vm = new FileExclusionViewModel(path);
            Assert.False(vm.Enabled);
            foreach (var name in vm.Templates)
            {
                vm.Template = name;
                vm.ApplyTemplate();
                Assert.NotEmpty(vm.VisibleRows);
            }
            vm.Enabled = true;
            vm.Recursive = false;
            vm.Minimum = "0.5";
            vm.Unit = "MB";
            vm.SaveAs("测试规则");
            var copy = new FileExclusionViewModel(path);
            Assert.True(copy.Enabled);
            Assert.Equal(vm.Snapshot(), copy.Snapshot());
            Assert.Equal(524288, copy.Snapshot().MinimumBytes);
            Assert.False(copy.Recursive);
            Assert.Contains("测试规则", copy.Templates);
            var json = Path.Combine(dir.FullName, "export.json");
            vm.Export(json);
            copy.Names = "other";
            copy.Import(json);
            Assert.Equal(vm.Snapshot(), copy.Snapshot());
            var txt = Path.Combine(dir.FullName, "keywords.txt");
            File.WriteAllText(txt, "附加关键词\n更多资源");
            copy.Import(txt);
            Assert.True(copy.Snapshot().Compile().Match("更多资源.txt", 1000000).Skip);
            copy.Sample = "文档.pdf";
            Assert.Contains("补填大小", copy.Error);
            Assert.Empty(copy.VisibleRows);
            copy.Sample = "文档.pdf | 0 B";
            Assert.Empty(copy.Error);
            Assert.True(Assert.Single(copy.VisibleRows).Skip);
            copy.Sample = "广告推广/讲义.pdf | 100 MB\n资料/更多资源.txt | 100 MB";
            Assert.True(copy.VisibleRows.First().Skip);
            Assert.False(copy.VisibleRows.Last().Skip);
        }
        finally { dir.Delete(true); }
    }
}
