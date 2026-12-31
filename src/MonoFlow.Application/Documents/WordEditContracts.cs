namespace MonoFlow.Application;

public sealed record WordBlock(string BlockId,string Location,string Text,IReadOnlyList<string> Operations,string Limitation);
public sealed record WordInspection(int Offset,int TotalBlocks,IReadOnlyList<WordBlock> Blocks,string Limitation);
public sealed record WordEdit(string Operation,string BlockId,string ExpectedText,string Text="");
public interface IWordEditor
{
 Task<WordInspection> InspectAsync(byte[] source,string query,int offset,CancellationToken token);
 Task<OfficeEditResult> EditAsync(byte[] source,IReadOnlyList<WordEdit> edits,CancellationToken token);
}
