using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Attachment_removal_deletes_only_the_link_and_preserves_authorized_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (shipping,shipment,receipt,files)=await ReceivedEvidence(f);
  var id=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"其他","",false,true),"extra.pdf",EvidenceBytes("extra"));
  var shared=Guid.NewGuid();
  await f.Sql.ExecuteAsync("INSERT INTO document_attachments(id,company_id,shipment_id,file_id,category,contains_prices,created_by) SELECT @shared,company_id,shipment_id,file_id,category,contains_prices,created_by FROM document_attachments WHERE id=@id",new{shared,id});
  shipment=await shipping.GetAsync(shipment.Id);var command=new AttachmentRemoval(id,shipment.Version,Guid.NewGuid(),"清理重复件");
  await files.RemoveAsync(command);Assert.Equal(id,await files.RemoveAsync(command));
  Assert.DoesNotContain(await files.ListAsync(new("shipment",shipment.Id)),x=>x.Id==id);
  Assert.NotEmpty((await files.DownloadAsync(shared)).Data);
  await Assert.ThrowsAsync<RuleViolation>(()=>files.DownloadAsync(id));
  Assert.False(await f.Db.RunBusinessAsync(async db=>await AttachmentService.HistoryAvailableWithinAsync(db,await db.ActorAsync(f.User),id)));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='shipment.attachment.remove' AND details::jsonb->>'Id'=@id",new{id=id.ToString()}));
  shipment=await shipping.GetAsync(shipment.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>files.RemoveAsync(new(receipt,shipment.Version,Guid.NewGuid(),"有效凭证不能清理")));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.attachment.read'");
  await Assert.ThrowsAsync<RuleViolation>(()=>files.RemoveAsync(command));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunBusinessAsync(async db=>await AttachmentService.HistoryAvailableWithinAsync(db,await db.ActorAsync(f.User),id)));
 });

 [PostgreSqlFact]public Task Attachment_removal_migration_retires_legacy_rows_but_protects_evidence()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (shipping,shipment,receipt,files)=await ReceivedEvidence(f);
  var id=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"其他","",false,true),"legacy.pdf",EvidenceBytes("legacy"));
  // Even inconsistent legacy evidence must not be physically detached by migration.
  await f.Sql.ExecuteAsync("UPDATE document_attachments SET removed_at=now(),removed_by=@user,removal_reason='旧版移除' WHERE id=ANY(@ids)",new{user=f.User,ids=new[]{id,receipt}});
  var migration=DatabaseMigrator.UpgradeScripts().Single(s=>s.Name.EndsWith("20261105_004_removed_attachments.sql")).Contents;
  await f.Sql.ExecuteAsync(migration);await f.Sql.ExecuteAsync(migration);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@id",new{id}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE id=@receipt",new{receipt}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='shipment.attachment.remove' AND details::jsonb->>'Id'=@id",new{id=id.ToString()}));
  Assert.False(await f.Db.RunBusinessAsync(async db=>await AttachmentService.HistoryAvailableWithinAsync(db,await db.ActorAsync(f.User),id)));
 });
}
