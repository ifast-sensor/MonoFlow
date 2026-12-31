using MonoFlow.Domain;
namespace MonoFlow.Application;

// 位置标识只在同一份原件哈希内有效；模型负责选择，服务负责精确匹配。
public sealed record PdfBounds(float Left,float Bottom,float Right,float Top);
public sealed record PdfTextBlock(int ObjectId,string Text,PdfBounds Bounds,float FontSize,bool Editable);
public sealed record PdfInspection(int Page,int TotalPages,float Width,float Height,int Offset,int TotalBlocks,IReadOnlyList<PdfTextBlock> Blocks,IReadOnlyList<string> Capabilities,string Limitation);
public sealed record PdfTextEdit(int Page,int[] ObjectIds,string ExpectedText,string Text);
public sealed record PdfEditPlan(IReadOnlyList<PdfTextEdit> Edits,int[]? Pages=null);
public sealed record PdfEditResult(byte[] Data,int PageCount);
public interface IPdfEditor
{
 Task<PdfInspection> InspectAsync(byte[] source,int page,int offset,CancellationToken token);
 Task<PdfEditResult> EditAsync(byte[] source,PdfEditPlan plan,CancellationToken token);
}
public sealed record PdfEditPreview(string Name,string SourceName,string SourceHash,string Sha256,long Size,int PageCount,IReadOnlyList<PdfTextEdit> Edits,int[]? Pages);
