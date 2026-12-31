using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentArtifactService(ICurrentUser current,IUnitOfWork database,IArtifactRenderer renderer)
{
 readonly BusinessExecutor run=new(current,database);
 static string Hash(object value)=>AgentJson.Hash(value);
 static async Task<AgentConversation> Read(IWorkspace db,Actor a,Guid id)
 {
  if(!a.Active)throw new RuleViolation("账号已停用，请重新登录。");
  var c=await db.AgentConversationAsync(a,id)??throw new RuleViolation("对话不存在或不可访问。");
  AgentService.RequireOpen(c);return c;
 }
 // Capability switches are deployment policy, the same way formal state actions are gated.
 static async Task Enabled(IWorkspace db,Actor a)
 {
  if(!(await db.AgentPolicyAsync(a.CompanyId)).EnableArtifacts)throw new RuleViolation("当前部署尚未开放小易生成产物文件。");
 }
 // Provenance is declared, never assumed: most artifacts are the model's own knowledge and the
 // conversation it was asked in. Document figures do not travel this way at all, so a citation here
 // only records what was read; the print lane's own checks guard the figures themselves.
 internal static async Task SourcesWithinAsync(IWorkspace db,Actor a,Guid conversation,IReadOnlyList<ArtifactSource> sources)
 {
  foreach(var source in sources)
  {
   if(source.Kind is "file")
   {
    var file=await db.ConversationFileMetadataAsync(a,source.Id)??throw new RuleViolation("产物来源的会话文件不在当前授权范围。","document_access_denied");
    if(file.ConversationId!=conversation)throw new RuleViolation("产物来源的会话文件不属于当前对话。");
    continue;
   }
   // Retrieval fragments were already returned by an audience-filtered knowledge search in this turn.
   if(source.Kind is "chunk")continue;
   if(source.Kind is not("quotation" or "order" or "contract" or "shipment"))throw new RuleViolation("产物来源只支持单据、会话文件或检索片段。");
   var access=source.Kind switch
   {
    "contract"=>(await ContractService.Load(db,a,source.Id,includeAmounts:false)).Access,
    "shipment"=>(await ShipmentService.Load(db,a,source.Id)).Access,
    _=>(await SalesService.Load(db,a,source.Id,source.Kind=="order",includeAmounts:false)).Access
   };
   a.Require(source.Kind+".view",access);
   if(source.Kind!="shipment")a.Require(source.Kind+".amount.read",access);
  }
 }
 static AgentArtifact Map(AgentArtifactDraft draft)
 {
  // The title exists once, inside the content: the row column is projected from it, never entered twice.
  var content=draft.Content with{Title=Rules.Required(draft.Content.Title,"产物标题",180)};
  content.Validate();ArtifactLayouts.Label(draft.Layout);
  var json=JsonSerializer.Serialize(content);
  return new AgentArtifact{Id=draft.ArtifactId,ConversationId=draft.ConversationId,TurnId=draft.TurnId,Title=content.Title,Layout=draft.Layout,ContentJson=json,ContentHash=Hash(json)};
 }
 static List<ArtifactSource> Sources(AgentArtifact artifact)=>JsonSerializer.Deserialize<List<ArtifactSource>>(artifact.SourceJson)??[];
 internal static async Task<AgentArtifactPreview> PreviewWithinAsync(IWorkspace db,Actor a,AgentArtifactDraft draft)
 {
  await Enabled(db,a);await Read(db,a,draft.ConversationId);
  if(draft.Sources.Count>20)throw new RuleViolation("产物来源不能超过 20 项。");
  await SourcesWithinAsync(db,a,draft.ConversationId,draft.Sources);
  var artifact=Map(draft);
  // Resolving here is also the authorization step: Source() demands template.use plus the document's
  // print and amount-read grants for whichever member is checking this draft.
  var snapshot=await AgentArtifactData.ResolveAsync(db,a,artifact.Content);
  return new(artifact.Id,artifact.Title,artifact.Layout,artifact.ContentHash,[..artifact.Content.Blocks],[..snapshot.Documents],draft.Sources,"产物不写入单据、不占用业务版本，也不产生凭证效力；单据数字由系统读取，未声明来源的文字来自模型通用知识与本对话上下文。");
 }
 internal static async Task ReadableWithinAsync(IWorkspace db,Actor a,Guid id,string format)
 {
  var artifact=await db.ArtifactAsync(a.CompanyId,id)??throw new RuleViolation("产物不存在或不可访问。");
  await Read(db,a,artifact.ConversationId);await SourcesWithinAsync(db,a,artifact.ConversationId,Sources(artifact));
  await AgentArtifactData.ResolveAsync(db,a,artifact.Content);
  if(format.Length>0&&await db.ArtifactFileAsync(a.CompanyId,id,format,false) is null)throw new RuleViolation("产物文件不存在，或来源单据已变化，请重新生成。");
 }
 // Historical authorization retains the same conversation, source and business-data checks.
 // A removed source file prevents opening the artifact, but need not erase its prior receipt.
 internal static async Task<bool> HistoryAvailableWithinAsync(IWorkspace db,Actor a,Guid id)
 {
  var artifact=await db.ArtifactAsync(a.CompanyId,id)??throw new RuleViolation("产物访问范围无法核验。");
  await Read(db,a,artifact.ConversationId);var available=true;var sources=Sources(artifact);
  foreach(var source in sources.Where(s=>s.Kind=="file")){
   var file=await db.ConversationFileHistoryAsync(a,source.Id)??throw new RuleViolation("产物来源访问范围无法核验。");
   if(file.ConversationId!=artifact.ConversationId)throw new RuleViolation("产物来源不属于当前对话。");
   available&=file.RemovedAt is null;
  }
  await SourcesWithinAsync(db,a,artifact.ConversationId,sources.Where(s=>s.Kind!="file").ToArray());
  await AgentArtifactData.ResolveAsync(db,a,artifact.Content);return available;
 }
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,AgentArtifactDraft draft)
 {
  await db.LockOpenArtifactConversationAsync(a,draft.ConversationId);
  var artifact=Map(draft);
  await PreviewWithinAsync(db,a,draft);
  // The draft id is the submit key: the same draft with the same content can only ever produce one row.
  return await BusinessExecutor.Once(db,a,"agent.artifact.save",draft.ArtifactId,new{artifact.Id,artifact.ConversationId,artifact.TurnId,artifact.Layout,artifact.ContentJson,artifact.ContentHash,draft.Sources},async()=>
  {
   await db.SaveArtifactAsync(a,artifact,draft.Sources);return draft.ArtifactId;
  });
 }
 public Task<Guid> SaveAsync(AgentArtifactDraft draft)=>run.Write(async(db,a)=>await SaveWithinAsync(db,a,draft));
 public Task<AgentArtifactPreview> PreviewAsync(AgentArtifactDraft draft)=>run.Read(async(db,a)=>await PreviewWithinAsync(db,a,draft));
 public Task<IReadOnlyList<AgentArtifact>> ListAsync(Guid conversation)=>run.Read(async(db,a)=>{await Read(db,a,conversation);return await db.ArtifactsAsync(a.CompanyId,conversation);});
 sealed record RenderPlan(AgentArtifact Artifact,AgentArtifactFile? File,ArtifactSnapshot? Snapshot,string Hash);
 async Task<RenderPlan> PlanAsync(IWorkspace db,Actor a,Guid id,string format)
 {
  var artifact=await db.ArtifactAsync(a.CompanyId,id)??throw new RuleViolation("产物不存在或不可访问。");
  await db.LockOpenArtifactConversationAsync(a,artifact.ConversationId);
  await Read(db,a,artifact.ConversationId);await SourcesWithinAsync(db,a,artifact.ConversationId,Sources(artifact));
  var snapshot=await AgentArtifactData.ResolveAsync(db,a,artifact.Content);
  // A file is only reusable while it still carries the very figures it was rendered from.
  var hash=Hash(snapshot);
  var existing=await db.ArtifactFileAsync(a.CompanyId,id,format,false);
  return new RenderPlan(artifact,existing is not null&&existing.ContentHash==hash?existing:null,snapshot,hash);
 }
 // Rendering happens outside a transaction; if the underlying document moved while it ran, the render is
 // refused rather than quietly replaced, matching how a moved 单据 output is marked superseded.
 public async Task<AgentArtifactFile> RenderAsync(RenderArtifact cmd,CancellationToken token=default)
 {
  var plan=await run.Write(async(db,a)=>{await Enabled(db,a);if(cmd.Id==Guid.Empty)throw new RuleViolation("缺少产物标识。");return await PlanAsync(db,a,cmd.Id,cmd.Format);});
  if(plan.File is not null)return plan.File;
  token.ThrowIfCancellationRequested();
  var bytes=renderer.Render(cmd.Format,plan.Artifact.Layout,plan.Snapshot!);
  if(bytes.Length is <1 or >GeneratedFileLimits.MaximumBytes)throw new RuleViolation("产物文件为空或超过大小上限。");
  token.ThrowIfCancellationRequested();
  return await run.Write(async(db,a)=>
  {
   await Enabled(db,a);
   var again=await PlanAsync(db,a,cmd.Id,cmd.Format);
   if(again.Hash!=plan.Hash)throw new RuleViolation("生成期间来源单据已变化，请重新生成。");
   if(again.File is not null)return again.File;
   await db.SaveArtifactFileAsync(a,again.Artifact,cmd.Format,bytes,Convert.ToHexString(SHA256.HashData(bytes)),plan.Hash);
   return await db.ArtifactFileAsync(a.CompanyId,cmd.Id,cmd.Format,false)??throw new RuleViolation("产物文件未能读取，请重新生成。");
  });
 }
 public Task<TemplateFile> DownloadAsync(Guid id,string format,bool contents=true)=>run.Read<TemplateFile>(async(db,a)=>
 {
  var artifact=await db.ArtifactAsync(a.CompanyId,id)??throw new RuleViolation("产物不存在或不可访问。");
  await Read(db,a,artifact.ConversationId);await SourcesWithinAsync(db,a,artifact.ConversationId,Sources(artifact));
  var file=await db.ArtifactFileAsync(a.CompanyId,id,format,contents)??throw new RuleViolation("产物文件不存在，或来源单据已变化，请重新生成。");
  return new TemplateFile(ArtifactFormats.FileName(artifact.Title,format),ArtifactFormats.ContentType(format),file.Data,file.FileId);
 });
}
