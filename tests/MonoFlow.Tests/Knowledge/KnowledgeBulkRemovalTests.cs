using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

// The knowledge library reuses the review-and-confirm flow of the draft lists but keeps its own removal semantics:
// owner only, a mandatory reason, and a soft removal that retains versions and originals.
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Knowledge_bulk_removal_reviews_owner_version_and_reason_then_soft_removes_only_own_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var keeper=await GroupUser(f,"knowledge-keeper",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All)]);
  var remover=await GroupUser(f,"knowledge-remover",[new("knowledge.view",DataScope.All),new("knowledge.write",DataScope.All),new("knowledge.remove",DataScope.All)]);
  var service=new WorkspaceService(new FixedUser(remover.Id),f.Db);
  var foreign=await IndexedKnowledge(f,"同事的共享资料","共享内容",shared:true);var foreignDoc=await Knowledge(f).GetAsync(foreign);
  var ownId=Guid.NewGuid();await Knowledge(f,remover.Id).UploadAsync(new(ownId,0,Guid.NewGuid(),"本人待移除资料"),"own.txt",KnowledgeText("本人内容"));
  var own=await Knowledge(f,remover.Id).GetAsync(ownId);var missing=Guid.NewGuid();
  var preview=await service.PreviewDeleteAsync("knowledge",[new DeleteItem(ownId,own.Version),new DeleteItem(foreign,foreignDoc.Version),new DeleteItem(missing,1)]);
  Assert.Equal("",Assert.Single(preview,p=>p.Id==ownId).Reason);
  Assert.Contains("所有者",Assert.Single(preview,p=>p.Id==foreign).Reason);
  Assert.Equal("记录不可访问",Assert.Single(preview,p=>p.Id==missing).Label);
  Assert.Contains("已变化",Assert.Single(await service.PreviewDeleteAsync("knowledge",[new DeleteItem(ownId,own.Version+1)])).Reason);
  await Assert.ThrowsAsync<RuleViolation>(()=>new WorkspaceService(new FixedUser(keeper.Id),f.Db).PreviewDeleteAsync("knowledge",[new DeleteItem(ownId,own.Version)]));
  var actions=new Dictionary<Guid,string>{[ownId]="delete",[foreign]="delete"};
  var noReason=await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync("knowledge",[new DeleteItem(ownId,own.Version)],new Dictionary<Guid,string>{[ownId]="delete"}));
  Assert.Contains("移除原因",noReason.Message);
  // One foreign document in the batch aborts the whole transaction, so the owner's own document stays untouched.
  await Assert.ThrowsAsync<RuleViolation>(()=>service.DeleteAsync("knowledge",[new DeleteItem(ownId,own.Version),new DeleteItem(foreign,foreignDoc.Version)],actions,"批量整理"));
  Assert.Null(await f.Sql.ExecuteScalarAsync<DateTime?>("SELECT removed_at FROM knowledge_documents WHERE id=@id",new{id=ownId}));
  Assert.Equal(1,await service.DeleteAsync("knowledge",[new DeleteItem(ownId,own.Version)],new Dictionary<Guid,string>{[ownId]="delete"},"批量整理"));
  Assert.Equal("批量整理",await f.Sql.ExecuteScalarAsync<string>("SELECT removal_reason FROM knowledge_documents WHERE id=@id",new{id=ownId}));
  Assert.DoesNotContain((await Knowledge(f,remover.Id).PageAsync(new())).Items,d=>d.Id==ownId);
  await Assert.ThrowsAsync<RuleViolation>(()=>Knowledge(f).GetAsync(ownId));
  // Versions and originals are kept for the retention rules even though every reader lost access.
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_versions WHERE document_id=@id",new{id=ownId}));
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT count(*)>0 FROM stored_files s JOIN knowledge_versions v ON v.file_id=s.id WHERE v.document_id=@id",new{id=ownId}));
  Assert.Contains(await f.Workspace.AuditAsync(),a=>a.Action=="knowledge.remove");
  Assert.DoesNotContain(await f.Workspace.AuditAsync(),a=>a.Details.Contains("批量整理"));
 });
}
