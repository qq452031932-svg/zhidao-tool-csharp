using System.Data;
using System.Globalization;
using System.IO;
using BaiduBatchTransfer.Infrastructure.Excel;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace BaiduBatchTransfer.App.Features.Statistics;

public static class StatisticsWorkbook
{
    public static string Write(string directory, StatisticsReport report, IReadOnlyList<StatisticsSection> tables, bool detailsOnly = false)
    {
        var title = detailsOnly ? StatisticsSection.ShareDetails : "数据统计";
        var path = Path.Combine(directory, $"{title}_{(report.Historical ? "历史累计" : $"{report.From:yyyyMMdd}-{report.To:yyyyMMdd}")}_{Guid.NewGuid():N}.xlsx");
        using var stream = new FileStream(path,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None);
        try
        {
            using var document = SpreadsheetDocument.Create(stream,SpreadsheetDocumentType.Workbook);
            var book = document.AddWorkbookPart();
            var sheets = new Sheets();
            book.Workbook = new Workbook(sheets);
            var summary = new DataTable("总览");
            summary.Columns.Add("指标");
            summary.Columns.Add("统计值",typeof(long));
            summary.Columns.Add("说明");
            foreach (var c in report.Cards) summary.Rows.Add(c.Label,c.Value,c.Tip);
            summary.Rows.Add("流量有数据的天数",report.TrafficDays, report.Historical ? "当前分享取最近一次累计值，快照不跨天相加" : "缺失的数值留空，仅汇总有记录的天数");
            summary.Rows.Add("未关联关键词的分享成功次数",report.Unattributed,"包括未从采集页送入的任务");
            if (report.Missed) summary.Rows.Add("提醒",null,"部分本机统计未能写入或读取");
            var first = new StatisticsSection(summary,"仅统计本机保留记录，日期按北京时间。当前失效取最新监控快照。");
            uint number = 1;
            foreach (var section in detailsOnly ? tables : tables.Prepend(first))
            {
                var data = section.Table;
                if (data.Rows.Count > 1048574) throw new InvalidDataException("请缩小日期范围后重试。");
                var part = book.AddNewPart<WorksheetPart>();
                sheets.Append(new Sheet { Id = book.GetIdOfPart(part), SheetId = number++, Name = section.Title });
                using var writer = OpenXmlWriter.Create(part);
                writer.WriteStartElement(new Worksheet());
                writer.WriteElement(new SheetViews(new SheetView(new Pane
                {
                    VerticalSplit = 2, TopLeftCell = "A3", ActivePane = PaneValues.BottomLeft,
                    State = PaneStateValues.Frozen
                }) { WorkbookViewId = 0 }));
                var widths = new Columns();
                for (uint i = 1; i <= data.Columns.Count; i++)
                    widths.Append(new Column { Min = i, Max = i, Width = i == 1 ? 32 :
                        data.Columns[(int)i-1].DataType == typeof(string) ? 38 : 16, CustomWidth = true });
                writer.WriteElement(widths);
                writer.WriteStartElement(new SheetData());
                void AddRow(IEnumerable<object?> cells)
                {
                    writer.WriteStartElement(new Row());
                    foreach (var cell in cells)
                    {
                        if (cell is long n) writer.WriteElement(new Cell { DataType = CellValues.Number,
                            CellValue = new CellValue(n.ToString(CultureInfo.InvariantCulture)) });
                        else if (cell is null or DBNull) writer.WriteElement(new Cell());
                        else writer.WriteElement(new Cell(new InlineString(new Text(ExcelTextSanitizer.Sanitize(cell.ToString()))))
                            { DataType = CellValues.InlineString });
                    }
                    writer.WriteEndElement();
                }
                AddRow([$"{report.Scope}   {section.Caption}"]);
                AddRow(data.Columns.Cast<DataColumn>().Select(c => c.ColumnName));
                foreach (DataRow row in data.Rows) AddRow(row.ItemArray);
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            return path;
        }
        catch
        {
            stream.Dispose();
            try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
