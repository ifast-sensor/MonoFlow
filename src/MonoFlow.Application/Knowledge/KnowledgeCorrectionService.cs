using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class KnowledgeCorrection
{
 public Guid Id{get;set;}public Guid DocumentId{get;set;}public Guid SourceVersionId{get;set;}public long Revision{get;set;}public string SectionsJson{get;set;}="[]";public string Reason{get;set;}="";public Guid? SubmittedVersionId{get;set;}
 public List<KnowledgeSection> Sections=>JsonSerializer.Deserialize<List<KnowledgeSection>>(SectionsJson)??[];
}
public sealed record CorrectKnowledge(Guid DocumentId,Guid SourceVersionId,long Revision,Guid Key,string Reason,IReadOnlyList<KnowledgeSection> Sections);
public partial interface IWorkspace
{
 Task<KnowledgeCorrection?> KnowledgeCorrectionAsync(Guid company,Guid document,Guid source);
 Task SaveKnowledgeCorrectionAsync(Actor a,CorrectKnowledge input,Guid id);
 Task<Guid> SubmitKnowledgeCorrectionAsync(Actor a,KnowledgeDocument document,KnowledgeCorrection correction,KnowledgeVersion source);
}
public sealed class KnowledgeCorrectionService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 public Task<KnowledgeCorrection> GetPageAsync(Guid document)=>run.Read((db,a)=>PageWithinAsync(db,a,document));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<KnowledgeCorrection> PageWithinAsync(IWorkspace db,Actor a,Guid document){if(a.IsCustomer)throw new RuleViolation("没有执行此操作的权限。");var d=await KnowledgeService.Readable(db,a,document);var source=await db.KnowledgeVersionAsync(a.CompanyId,d.LatestVersionId)??throw new RuleViolation("资料原件不存在。");return await db.KnowledgeCorrectionAsync(a.CompanyId,d.Id,source.Id)??new(){DocumentId=d.Id,SourceVersionId=source.Id,SectionsJson=source.SectionsJson};}
 public Task<Guid> SavePageAsync(CorrectKnowledge input)=>run.Write((db,a)=>SaveWithinAsync(db,a,input));
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,CorrectKnowledge input)
 {
  await db.LockSalesAsync(a.CompanyId);
  var d=await KnowledgeService.Readable(db,a,input.DocumentId,true);if(d.LatestVersionId!=input.SourceVersionId)throw new RuleViolation("资料原件已变化，请重新核对。");var source=await db.KnowledgeVersionAsync(a.CompanyId,input.SourceVersionId)??throw new RuleViolation("原件不存在。");if(source.Status!="extracted"&&!(source.Status=="failed"&&source.ErrorCode=="ocr_review"))throw new RuleViolation("请等待正文提取完成再校对。");var original=JsonSerializer.Deserialize<List<KnowledgeSection>>(source.SectionsJson)??[];
  var reason=Rules.Required(input.Reason,"校对原因",1000);if(input.Sections.Count is <1 or >100||input.Sections.Count!=original.Count||input.Sections.Where((s,i)=>s.Location!=original[i].Location||s.Context!=original[i].Context||JsonSerializer.Serialize(s.Ocr)!=JsonSerializer.Serialize(original[i].Ocr)).Any()||input.Sections.Any(s=>string.IsNullOrWhiteSpace(s.Text)||s.Text.Length>200000||s.Text.Contains('\0'))||input.Sections.Sum(s=>s.Text.Length)>2000000)throw new RuleViolation("只允许校对原页正文，来源页位置与原始 OCR 证据须保留。");
  return await BusinessExecutor.Once(db,a,"knowledge.correction.save",input.Key,input with{Reason=reason},async()=>{var old=await db.KnowledgeCorrectionAsync(a.CompanyId,d.Id,source.Id);BusinessExecutor.Version(old?.Revision??0,input.Revision);if(old?.SubmittedVersionId is not null)throw new RuleViolation("该校对已提交，请基于最新版本继续校对。");var id=old?.Id??Guid.NewGuid();await db.SaveKnowledgeCorrectionAsync(a,input with{Reason=reason},id);return id;});
 }
 public Task<Guid> SubmitAsync(Guid document,long revision,Guid key)=>run.Write((db,a)=>SubmitWithinAsync(db,a,document,revision,key));
 internal static async Task<Guid> SubmitWithinAsync(IWorkspace db,Actor a,Guid document,long revision,Guid key)
 {
  var d=await KnowledgeService.Readable(db,a,document,true);return await BusinessExecutor.Once(db,a,"knowledge.correction.submit",key,new{document,revision},async()=>{var correction=await db.KnowledgeCorrectionAsync(a.CompanyId,d.Id,d.LatestVersionId)??throw new RuleViolation("请先保存校对。");BusinessExecutor.Version(correction.Revision,revision);if(correction.SubmittedVersionId is Guid submitted)return submitted;var source=await db.KnowledgeVersionAsync(a.CompanyId,correction.SourceVersionId,true)??throw new RuleViolation("原件不存在。");return await db.SubmitKnowledgeCorrectionAsync(a,d,correction,source);});
 }
}
