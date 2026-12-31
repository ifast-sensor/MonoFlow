namespace MonoFlow.Domain;
public sealed record AgentOperationStep(string Key,string Tool,string[] DependsOn,AgentProposal Proposal,Guid ResultId,long ResultVersion)
{
 // 保存每一步当时的输出；接续和重复提交不读取后来变化的状态。
 public string? OutputJson { get; init; }
}
public sealed record AgentOperationsPlan(IReadOnlyList<AgentOperationStep> Steps);
// Read-only precheck: steps before the first conflict are replayed in a rollback-only preview.
public sealed record AgentOperationsPrecheckStep(string Key,string Tool,string Status,string? Code=null,string? Message=null,IReadOnlyList<string>? Differences=null);
public sealed record AgentOperationsPrecheck(bool Ready,string? Code,string? Message,IReadOnlyList<AgentOperationsPrecheckStep> Steps){public bool BusinessSaved=>false;}
public sealed record AgentFileAttachmentInput(Guid FileId,string Kind,Guid Id,long Version,string Category,string Description,bool ContainsPrices){
 public Guid AttachmentId{get;init;}=Guid.NewGuid();
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
 public bool FromAttachment{get;init;}
}
public sealed record AgentFileAttachmentPreview(Guid FileId,string Filename,string Sha256,long Size,string Kind,Guid Id,long Version,string Number,Guid? VersionId,string Category,string Description,bool ContainsPrices)
{
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public string? SourceNumber{get;init;}
}
