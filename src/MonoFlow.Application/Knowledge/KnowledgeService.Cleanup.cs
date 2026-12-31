using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record KnowledgeCleanupItem(KnowledgeVersion Version,string RetainReason){public bool CanRemove=>RetainReason.Length==0;}
public sealed record KnowledgeCleanup(Guid Id,long Version,IReadOnlyList<KnowledgeCleanupItem> Items);
public sealed record CleanKnowledgeVersions(Guid Id,long Version,Guid[] VersionIds,Guid Key);
public partial interface IWorkspace
{
 Task<IReadOnlyList<Guid>> ReferencedKnowledgeVersionsAsync(Guid company,Guid document);
 Task CleanKnowledgeVersionsAsync(Actor actor,KnowledgeDocument document,Guid[] versions);
}
// 手动清理旧版本内容，保护最新、当前检索、当前发布和仍被纠错引用的版本；保留版本标识供历史追溯。
public sealed partial class KnowledgeService
{
 public Task<KnowledgeCleanup> PreviewCleanupAsync(Guid id)=>run.Read((db,a)=>CleanupPlan(db,a,id));
 static async Task<KnowledgeCleanup> CleanupPlan(IWorkspace db,Actor a,Guid id)
 {
  var d=await Readable(db,a,id,true);a.Require("knowledge.remove");
  var references=await db.ReferencedKnowledgeVersionsAsync(a.CompanyId,id);
  var versions=await db.KnowledgeVersionsAsync(a.CompanyId,id);
  return new(id,d.Version,versions.Where(v=>v.CleanedAt is null).Select(v=>new KnowledgeCleanupItem(v,
   v.Id==d.LatestVersionId?"最新上传版本":v.Id==d.ActiveVersionId?"当前检索版本":v.Id==d.PublishedVersionId?"当前客户发布版本":references.Contains(v.Id)?"校对记录仍在引用":v.Status is "queued" or "extracting"||v.IndexStatus is "queued" or "indexing"?"正在处理":"")).ToArray());
 }
 public Task<Guid> CleanupAsync(CleanKnowledgeVersions cmd)=>run.Write(async(db,a)=>
 {
  if(cmd.VersionIds.Length is <1 or >50||cmd.VersionIds.Distinct().Count()!=cmd.VersionIds.Length)throw new RuleViolation("请选择 1～50 个不重复的历史版本。");
  await db.LockSalesAsync(a.CompanyId);
  var d=await Readable(db,a,cmd.Id,true);a.Require("knowledge.remove");
  return await BusinessExecutor.Once(db,a,"knowledge.versions.cleanup",cmd.Key,cmd,async()=>
  {
   var plan=await CleanupPlan(db,a,cmd.Id);BusinessExecutor.Version(plan.Version,cmd.Version);
   if(cmd.VersionIds.Any(id=>!plan.Items.Any(i=>i.Version.Id==id&&i.CanRemove)))throw new RuleViolation("版本或引用关系已变化，请重新检查清理范围。");
   await db.CleanKnowledgeVersionsAsync(a,d,cmd.VersionIds);return cmd.Id;
  });
 });
}
