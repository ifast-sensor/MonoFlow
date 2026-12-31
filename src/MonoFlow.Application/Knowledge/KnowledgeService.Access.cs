using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class KnowledgeService
{
 public Task<Guid> SetVisibilityAsync(KnowledgeAccessChange cmd)=>ChangeAccess(cmd with{Action="visibility"});
 public Task<Guid> PublishAsync(KnowledgeAccessChange cmd)=>ChangeAccess(cmd with{Action="publish"});
 public Task<Guid> WithdrawAsync(KnowledgeAccessChange cmd)=>ChangeAccess(cmd with{Action="withdraw"});
 Task<Guid> ChangeAccess(KnowledgeAccessChange cmd)=>run.Write((db,a)=>ChangeAccessWithinAsync(db,a,cmd));
 internal static async Task<(KnowledgeDocument Document,string Visibility,Guid? Published)> PreviewAccessWithinAsync(IWorkspace db,Actor a,KnowledgeAccessChange cmd)
 {
  var d=await Readable(db,a,cmd.Id,true);BusinessExecutor.Version(d.Version,cmd.Version);
  if(cmd.Action=="visibility"){
   if(!KnowledgeAccess.ValidVisibility(cmd.Visibility))throw new RuleViolation("资料可见范围无效。");
   if(d.Visibility=="customer"&&d.PublishedVersionId.HasValue&&cmd.Visibility!="customer")a.Require("knowledge.publish");
   return(d,cmd.Visibility,cmd.Visibility=="customer"?d.PublishedVersionId:null);
  }
  a.Require("knowledge.publish");
  if(cmd.Action=="withdraw"){if(!d.PublishedVersionId.HasValue)throw new RuleViolation("此资料尚未向客户发布。");return(d,d.Visibility,null);}
  if(cmd.Action!="publish"||cmd.VersionId is not Guid version)throw new RuleViolation("资料操作无效。");
  var v=await db.KnowledgeVersionAsync(a.CompanyId,version);
  if(v is null||v.DocumentId!=d.Id||v.Status!="extracted"||v.IndexStatus!="ready")throw new RuleViolation("请选择已完成正文提取和索引的资料版本。");
  return(d,"customer",v.Id);
 }
 internal static async Task<Guid> ChangeAccessWithinAsync(IWorkspace db,Actor a,KnowledgeAccessChange cmd)
 {
  // Replays return the receipt; fresh confirmations recheck identity, permissions and version.
  var readable=await Readable(db,a,cmd.Id,true);if(cmd.Action is "publish" or "withdraw"||readable.PublishedVersionId.HasValue&&cmd.Visibility!="customer")a.Require("knowledge.publish");
  return await BusinessExecutor.Once(db,a,"knowledge."+cmd.Action,cmd.Key,cmd.Action=="visibility"?(object)new KnowledgeAction(cmd.Id,cmd.Version,cmd.Key,cmd.Visibility):cmd,async()=>{
   var preview=await PreviewAccessWithinAsync(db,a,cmd);await db.ChangeKnowledgeAccessAsync(a,preview.Document,preview.Visibility,preview.Published,cmd.Action);return cmd.Id;
  });
 }
}
