using System.Security.Cryptography;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class ConversationFile:IStoredFileContent
{
 public Guid CreatedBy{get;set;}
 public long NameVersion{get;set;}
 public string OriginalName{get;set;}="";public DateTimeOffset? RemovedAt{get;set;}
 public string OriginJson{get;set;}="{}";public Guid FileId{get;set;}
 public string? ExtractionJson{get;set;} public string ExtractionError{get;set;}="";
 public Guid Id{get;set;} public Guid ConversationId{get;set;} public long Sequence{get;set;} public string Name{get;set;}=""; public string ContentType{get;set;}=""; public string Sha256{get;set;}=""; public long Size{get;set;} public byte[] Data{get;set;}=[]; public string Author{get;set;}=""; public DateTimeOffset CreatedAt{get;set;}
}
public sealed record ConversationFilePage(IReadOnlyList<ConversationFile> Items,long? NextBeforeSequence)
{
 public const int Size=25;
 internal static ConversationFilePage From(IReadOnlyList<ConversationFile> rows,int size=Size) =>
  rows.Count<=size ? new(rows,null) : new(rows.Take(size).ToArray(),rows[size-1].Sequence);
}
public sealed class ConversationEvent{public long Sequence{get;set;}public string Kind{get;set;}="";public string ActorName{get;set;}="";public string SubjectName{get;set;}="";public DateTimeOffset CreatedAt{get;set;}}
public partial interface IWorkspace
{
 Task<IReadOnlyList<ConversationFile>> ConversationFilesAsync(Actor a,Guid conversation,long? beforeSequence=null,int limit=100);
 Task<ConversationFile?> ConversationFileAsync(Actor a,Guid id);
 Task<ConversationFile?> ConversationFileMetadataAsync(Actor a,Guid id);
 // Metadata only, including tombstones, with current conversation membership and join cutoff.
 Task<ConversationFile?> ConversationFileHistoryAsync(Actor a,Guid id);
 Task<IReadOnlyList<ConversationFile>> ConversationFilesHistoryAsync(Actor a,IReadOnlyList<Guid> ids);
 Task AddTurnFilesAsync(Actor a,Guid conversation,Guid turn,IReadOnlyList<Guid> files);
 Task<IReadOnlyList<AgentMessageFile>> ConversationTurnFilesAsync(Actor a,Guid conversation,IReadOnlyList<Guid>? turnIds=null);
 Task<string?> LockConversationExtractionAsync(Actor a,Guid id);
 Task SaveConversationExtractionAsync(Actor a,Guid id,string json,string error);
 Task AddConversationFileAsync(Actor a,ConversationFile file);
 Task<IReadOnlyList<ConversationEvent>> ConversationEventsAsync(Actor a,Guid conversation);
}
public sealed class ConversationAttachmentService(ICurrentUser current,IUnitOfWork database,IImageOptimizer? images=null)
{
 readonly BusinessExecutor run=new(current,database);
 static async Task<AgentConversation> Read(IWorkspace db,Actor a,Guid id)=>await db.AgentConversationAsync(a,id)??throw new RuleViolation("会话不存在或不可访问。");
 public Task<IReadOnlyList<ConversationFile>> ListAsync(Guid conversation,long? beforeSequence=null,int limit=100)=>run.Read(async(db,a)=>{await Read(db,a,conversation);return await db.ConversationFilesAsync(a,conversation,beforeSequence,Math.Clamp(limit,1,100));});
 public async Task<ConversationFilePage> ListPageAsync(Guid conversation,long? beforeSequence=null)=>
  ConversationFilePage.From(await ListAsync(conversation,beforeSequence,ConversationFilePage.Size+1));
 public Task<IReadOnlyList<ConversationEvent>> EventsAsync(Guid conversation)=>run.Read(async(db,a)=>{await Read(db,a,conversation);return await db.ConversationEventsAsync(a,conversation);});
 public Task<ConversationFile> DownloadAsync(Guid id,bool contents=true)=>run.Read(async(db,a)=>await (contents?db.ConversationFileAsync(a,id):db.ConversationFileMetadataAsync(a,id))??throw new RuleViolation("会话附件不存在或不可访问。"));
 public const int MaximumBytes=FileUploadLimits.MaximumBytes;
 public static async Task<ConversationFile> PrepareUploadAsync(string name,Stream input,CancellationToken token=default,IImageOptimizer? images=null)
 {
  name=Rules.Required(Path.GetFileName(name.Replace('\\','/')),"文件名",180);if(name.Any(char.IsControl))throw new RuleViolation("文件名无效。");
  using var output=new MemoryStream();var buffer=new byte[81920];int read;while((read=await input.ReadAsync(buffer,token))>0){if(output.Length+read>MaximumBytes)throw new RuleViolation("单个附件不能超过 50 MB。");await output.WriteAsync(buffer.AsMemory(0,read),token);}
  var bytes=await ImageUploads.PrepareAsync(name,output.ToArray(),images,token:token);return new(){Name=name,Size=bytes.Length,ContentType=KnowledgeService.Validate(name,bytes),Sha256=Convert.ToHexString(SHA256.HashData(bytes)),Data=bytes};
 }
 public async Task<Guid> UploadAsync(Guid conversation,Guid key,string name,Stream input,CancellationToken token=default)
 {
  await run.Read(async(db,a)=>{AgentService.RequireOpen(await Read(db,a,conversation));return true;});var prepared=await PrepareUploadAsync(name,input,token,images);name=prepared.Name;var hash=prepared.Sha256;
  return await run.Write(async(db,a)=>{AgentService.RequireOpen(await Read(db,a,conversation));return await BusinessExecutor.Once(db,a,"conversation.file",key,new{conversation,name,hash},async()=>{var file=prepared;file.Id=Guid.NewGuid();file.ConversationId=conversation;file.Sequence=await db.NextConversationSequenceAsync(a,conversation);await db.AddConversationFileAsync(a,file);return file.Id;});});
 }
}
