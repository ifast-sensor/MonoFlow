using System.Text.Json;
namespace MonoFlow.Application;

public sealed record ExcelSheetInfo(string Name,string UsedRange,int LastRow,bool Hidden,string Limitation);
public sealed record ExcelCellInfo(string Address,string Type,string Value,string CachedValue,int Style,string NumberFormat,bool Truncated,string Limitation);
public sealed record ExcelInspection(IReadOnlyList<ExcelSheetInfo> Sheets,bool Date1904,string Sheet,string Range,IReadOnlyList<ExcelCellInfo> Cells,string Limitation,IReadOnlyList<string> SupportedFunctions);
// 从起始单元格写入矩形，空值清空内容；不插入整行，不改变其他引用的位置。
public sealed record ExcelEdit(string Operation,string Sheet,string StartCell,JsonElement[][] Rows);
public interface IExcelEditor
{
 Task<ExcelInspection> InspectAsync(byte[] source,string sheet,string range,CancellationToken token);
 Task<OfficeEditResult> EditAsync(byte[] source,IReadOnlyList<ExcelEdit> edits,CancellationToken token);
}
