using MonoFlow.Domain;
namespace MonoFlow.Application;

// 通用原件引用：会话附件、资料版本或单据附件；各处理工具按来源重新鉴权。
public sealed record FileEditSource(string Kind,Guid Id);

// Office 局部编辑共用差异预览；结果直接生成会话文件，不再有待确认副本。
public sealed record OfficeEditChange(string Operation,string Location,string Before,string After);
public sealed record OfficeEditResult(byte[] Data,IReadOnlyList<OfficeEditChange> Changes);
public sealed record OfficeEditPreview(string Name,string SourceName,IReadOnlyList<OfficeEditChange> Changes);
