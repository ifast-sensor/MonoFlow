using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static MemoryStream EvidenceBytes(string text)=>new(Encoding.UTF8.GetBytes("%PDF-1.7 "+text));
 static async Task<(ContractService Contracts,AttachmentService Files,Contract Contract,Guid Source)> DraftContractFile(Fixture f,string category)
 {
  var current=new FixedUser(f.User);var files=new AttachmentService(current,f.Db);var contracts=new ContractService(current,f.Db);
  var party=new SigningParty{Label="更正凭证主体",Default=true,Profile=new(){Name="测试公司"}};await new SigningPartyService(current,f.Db).SaveAsync(party,Guid.NewGuid());
  var draft=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="更正凭证",Amount=100,SigningPartyId=party.Id,Terms="租赁约定",Lines=[new(){ProductId=f.Product,Quantity=1}]};
  await contracts.SaveAsync(draft,Guid.NewGuid());var contract=await contracts.GetAsync(draft.Id);
  var body=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),category,"原件说明",true,true),"body.pdf",EvidenceBytes("body"));contract=await contracts.GetAsync(contract.Id);
  return(contracts,files,contract,body);
 }
 static async Task<(ContractService Contracts,AttachmentService Files,Contract Contract,Guid Signed)> ArchivedSignedContract(Fixture f)
 {
  var (contracts,files,contract,body)=await DraftContractFile(f,"合同正文");
  await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid(),FileId:body),"approve");contract=await contracts.GetAsync(contract.Id);
  var signed=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"签署件","",true,true),"signed.pdf",EvidenceBytes("signature"));contract=await contracts.GetAsync(contract.Id);
  await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today,FileId:signed),"sign");contract=await contracts.GetAsync(contract.Id);
  contract=await PaidContract(new FixedUser(f.User),f.Db,contract);
  await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid()){SettlementChecked=true},"archive");return(contracts,files,await contracts.GetAsync(contract.Id),signed);
 }
 static async Task<(ContractService Contracts,AttachmentService Files,Contract Contract,Guid Source)> DirectArchivedContract(Fixture f)
 {
  var current=new FixedUser(f.User);var files=new AttachmentService(current,f.Db);var contracts=new ContractService(current,f.Db);
  var party=new SigningParty{Label="直接归档主体",Default=true,Profile=new(){Name="测试公司"}};await new SigningPartyService(current,f.Db).SaveAsync(party,Guid.NewGuid());
  var input=new ContractArchiveInput{CustomerId=f.Customer,Title="历史归档原件更正",Date=BusinessDate.Today,Amount=100,Note="历史合同",SigningPartyId=party.Id,BusinessKind="sale"};
  await contracts.ArchiveAsync(input,Guid.NewGuid(),"source.pdf",EvidenceBytes("source contract"));
  var contract=await contracts.GetAsync(input.Id);
  var source=Assert.Single(await files.ListAsync(new("contract",contract.Id,contract.VersionId)),x=>x.RemovedAt is null).Id;
  return(contracts,files,contract,source);
 }
 static async Task<(ShipmentService Service,Shipment Shipment,Guid Receipt,AttachmentService Files)> ReceivedEvidence(Fixture f)
 {
  var current=new FixedUser(f.User);var shipping=new ShipmentService(current,f.Db);var files=new AttachmentService(current,f.Db);
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var draft=new ShipmentDraft{SourceKind="direct",Purpose="sample",CustomerId=f.Customer,Recipient="张工",Address="现场",
   Lines=[new(){ProductId=f.Product,SpecificationId=sku.Id,Quantity=1}]};
  await shipping.SaveAsync(draft,Guid.NewGuid());var shipment=await shipping.GetAsync(draft.Id);
  await shipping.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today),"post");shipment=await shipping.GetAsync(draft.Id);
  var receipt=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"签字回单","",false,true),"old.pdf",EvidenceBytes("old"));
  shipment=await shipping.GetAsync(draft.Id);
  await shipping.ActAsync(new(shipment.Id,shipment.Version,Guid.NewGuid(),BusinessDate.Today,"张工",receipt),"receive");
  return(shipping,await shipping.GetAsync(draft.Id),receipt,files);
 }
 [PostgreSqlFact]public Task Draft_file_replacement_is_atomic_repeatable_and_requires_attachment_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var (contracts,files,contract,old)=await DraftContractFile(f,"合同正文");
  var target=new AttachmentTarget("contract",contract.Id,contract.VersionId);
  var command=new AttachmentFileReplacement(old,contract.Version,Guid.NewGuid(),"更新草稿正文");
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission IN ('contract.approve','contract.sign','contract.archive')");
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceWithFileAsync(command with{Version=contract.Version-1},"new.pdf",EvidenceBytes("revision")));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceWithFileAsync(command,"same.pdf",EvidenceBytes("body")));
  Assert.Equal(old,Assert.Single(await files.ListAsync(target)).Id);
  var next=await files.ReplaceWithFileAsync(command,"new.pdf",EvidenceBytes("revision"));
  Assert.Equal(next,await files.ReplaceWithFileAsync(command,"new.pdf",EvidenceBytes("revision")));
  var current=Assert.Single(await files.ListAsync(target));
  Assert.Equal(next,current.Id);Assert.False(current.Evidence);Assert.Equal("原件说明",current.Description);
  var audit=await f.Sql.QuerySingleAsync<string>("SELECT details FROM audit_log WHERE action='contract.attachment.replace' AND resource_id=@Id",contract);
  Assert.Contains(old.ToString(),audit);Assert.Contains(next.ToString(),audit);Assert.Contains("new.pdf",audit);
  contract=await contracts.GetAsync(contract.Id);
  Assert.Equal(command.Version+1,contract.Version);Assert.Equal("draft",contract.Status);
  Assert.Null(contract.SignedFileId);Assert.Null(contract.ApprovedBodyFileId);Assert.Null(contract.SignedDate);
  var final=await files.UploadAsync(new(target,contract.Version,Guid.NewGuid(),"合同正文","",true,true),"final.pdf",EvidenceBytes("final"));
  contract=await contracts.GetAsync(contract.Id);
  Assert.Equal(final,await files.ReplaceAsync(new(next,final,contract.Version,Guid.NewGuid(),"使用已上传的正文")));
  Assert.False(Assert.Single(await files.ListAsync(target)).Evidence);
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='contract.attachment.remove'");
  contract=await contracts.GetAsync(contract.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceWithFileAsync(new(final,contract.Version,Guid.NewGuid(),"无权移除"),"blocked.pdf",EvidenceBytes("blocked")));
  Assert.Equal(final,Assert.Single(await files.ListAsync(target)).Id);
 });
 [PostgreSqlFact]public Task Draft_file_replacement_agent_confirms_and_mcp_can_replace_the_result()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var (contracts,files,contract,old)=await DraftContractFile(f,"签署件");
  var target=new AttachmentTarget("contract",contract.Id,contract.VersionId);
  var current=new FixedUser(f.User);
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(new OperationSequenceBrain()));
  var chat=await agent.CreateAsync();
  var upload=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"signed.pdf",EvidenceBytes("signed"));
  agent=new AgentService(current,f.Db,new ProposalRequestModel(new OperationSequenceBrain(("list_conversation_files",new{}),("get_contract",new{id=contract.Id}),("prepare_attachment_action",new{action="replace",attachmentId=old,uploadFileId=upload,reason="补齐双签页"}))));
  await agent.SendAsync(chat,Guid.NewGuid(),"用双签版替换草稿上的签署件");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  Assert.Equal(old,Assert.Single(await files.ListAsync(target)).Id);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var signed=Assert.Single(await files.ListAsync(target));Assert.Equal("signed.pdf",signed.Name);Assert.False(signed.Evidence);
  var secret=await new PersonalApiTokens(current,f.Db).CreateAsync("核对草稿");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var access=new AgentAccessBusiness(new(identity!),f.Db);
  var staged=await access.StageAsync(await AttachmentService.ReadUploadAsync("clear.pdf",EvidenceBytes("clear signed"),null));
  contract=await contracts.GetAsync(contract.Id);
  var command=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{attachmentId=signed.Id,uploadFileId=staged,version=contract.Version,reason="原件更清晰"}});
  var id=JsonSerializer.SerializeToElement(await access.CallAsync("replace_contract_evidence",command)).GetProperty("id").GetGuid();
  var final=Assert.Single(await files.ListAsync(target));Assert.Equal(id,final.Id);Assert.Equal("签署件",final.Category);Assert.False(final.Evidence);
  contract=await contracts.GetAsync(contract.Id);
  Assert.Equal("draft",contract.Status);Assert.Null(contract.SignedDate);Assert.Null(contract.SignedFileId);Assert.Null(contract.ApprovedBodyFileId);
 });
 [Theory][InlineData("合同正文",false,true)][InlineData("签署件",false,true)][InlineData("其他",false,false)][InlineData("签署件",true,false)]
 public void Draft_file_replacement_eligibility(string category,bool evidence,bool expected)=>
  Assert.Equal(expected,AttachmentService.IsDraftReplacementFile(new(){Category=category,Evidence=evidence}));
 [PostgreSqlFact]public Task Evidence_replacement_switches_receipt_and_cleans_only_retired_file_with_replay()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (shipping,shipment,old,files)=await ReceivedEvidence(f);
  var next=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"签字回单","清晰原件",false,true),"new.pdf",EvidenceBytes("clear"));
  shipment=await shipping.GetAsync(shipment.Id);
  var command=new AttachmentReplacement(old,next,shipment.Version,Guid.NewGuid(),"照片更清晰");
  var rejected=command with{Version=shipment.Version-1,Key=Guid.NewGuid()};
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceAsync(rejected));
  var preview=await files.PreviewReplacementAsync(command);Assert.Equal(old,preview.Before.Id);Assert.Equal(next,preview.After.Id);
  Assert.Equal(next,await files.ReplaceAsync(command));Assert.Equal(next,await files.ReplaceAsync(command));
  var saved=await shipping.GetAsync(shipment.Id);Assert.Equal(shipment.Status,saved.Status);Assert.Equal(shipment.ReceivedDate,saved.ReceivedDate);Assert.Equal(shipment.ShippedDate,saved.ShippedDate);
  var listed=await files.ListAsync(new("shipment",shipment.Id));
  Assert.False(listed.Single(x=>x.Id==old).Evidence);Assert.Equal(next,listed.Single(x=>x.Id==old).ReplacedById);
  Assert.True(listed.Single(x=>x.Id==next).Evidence);
  Assert.Equal(next,await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM shipment_receipt_files WHERE shipment_id=@Id",saved));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.CleanupReplacedAsync(new(new("shipment",saved.Id),next,saved.Version,Guid.NewGuid(),"不能删当前凭证")));
  var clean=new ReplacedAttachmentCleanup(new("shipment",saved.Id),old,saved.Version,Guid.NewGuid(),"清理旧扫描件");
  Assert.Equal(old,await files.CleanupReplacedAsync(clean));Assert.Equal(old,await files.CleanupReplacedAsync(clean));
  Assert.Single(await files.ListAsync(new("shipment",saved.Id)));
  Assert.NotEmpty((await files.DownloadAsync(next)).Data);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM attachment_replacements WHERE old_attachment_id=@old",new{old}));
  // Successful replay still checks the caller's current data scope and permissions.
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='shipment.attachment.remove'");
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceAsync(command));
  await Assert.ThrowsAsync<RuleViolation>(()=>files.CleanupReplacedAsync(clean));
 });
 [PostgreSqlFact]public Task Evidence_replacement_contract_preserves_signing_facts_and_refreshes_approved_pdf()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var files=new AttachmentService(current,f.Db);var contracts=new ContractService(current,f.Db);
  var party=new SigningParty{Label="我方",Default=true,Profile=new(){Name="测试公司"}};await new SigningPartyService(current,f.Db).SaveAsync(party,Guid.NewGuid());
  var draft=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="租赁",SigningPartyId=party.Id,Terms="租赁约定",Lines=[new(){ProductId=f.Product,Quantity=1}]};
  await contracts.SaveAsync(draft,Guid.NewGuid());var contract=await contracts.GetAsync(draft.Id);
  var old=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"合同正文","",true,true),"body.pdf",EvidenceBytes("body"));
  contract=await contracts.GetAsync(contract.Id);
  await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid(),FileId:old),"approve");contract=await contracts.GetAsync(contract.Id);
  var next=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"合同正文","",true,true),"clear.pdf",EvidenceBytes("clear body"));contract=await contracts.GetAsync(contract.Id);
  await files.ReplaceAsync(new(old,next,contract.Version,Guid.NewGuid(),"扫描清晰度更正"));contract=await contracts.GetAsync(contract.Id);
  Assert.Equal("approved",contract.Status);Assert.Equal(next,contract.ApprovedBodyFileId);
  Assert.Equal((await files.DownloadAsync(next)).FileId,(await contracts.ApprovedBodyPdfAsync(contract.Id)).FileId);
  var signed=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"签署件","",true,true),"signed.pdf",EvidenceBytes("signature"));contract=await contracts.GetAsync(contract.Id);
  await contracts.ActAsync(new(contract.Id,contract.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today,FileId:signed),"sign");contract=await contracts.GetAsync(contract.Id);
  var replacement=await files.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"签署件","",true,true),"signed-clear.pdf",EvidenceBytes("signature clearer"));contract=await contracts.GetAsync(contract.Id);
  await files.ReplaceAsync(new(signed,replacement,contract.Version,Guid.NewGuid(),"签章更清晰"));contract=await contracts.GetAsync(contract.Id);
  Assert.Equal("signed",contract.Status);Assert.Equal(BusinessDate.Today,contract.SignedDate);Assert.Equal(replacement,contract.SignedFileId);
  await files.CleanupReplacedAsync(new(new("contract",contract.Id),signed,contract.Version,Guid.NewGuid(),"旧件清理"));
  contract=await contracts.GetAsync(contract.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>files.ReplaceAsync(new(next,replacement,contract.Version,Guid.NewGuid(),"不同类别")));
  var other=new ContractDraft{IndependentRental=true,CustomerId=f.Customer,Title="其他",SigningPartyId=party.Id,Terms="其他约定",Lines=[new(){ProductId=f.Product}]};
  await contracts.SaveAsync(other,Guid.NewGuid());
  // Another approval still using the retired original must continue to protect it.
  await f.Sql.ExecuteAsync("UPDATE contract_versions SET approved_body_file_id=@old WHERE contract_id=@id",new{old,id=other.Id});
  contract=await contracts.GetAsync(contract.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>files.CleanupReplacedAsync(new(new("contract",contract.Id),old,contract.Version,Guid.NewGuid(),"仍有引用")));
 });
 [PostgreSqlFact]public Task Evidence_file_correction_replaces_archived_signed_copy_and_keeps_original()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,files,contract,signed)=await ArchivedSignedContract(f);
  var command=new AttachmentFileReplacement(signed,contract.Version,Guid.NewGuid(),"扫描件更清晰");
  var next=await files.ReplaceWithFileAsync(command,"clearer.pdf",EvidenceBytes("clearer signature"));var same=await files.ReplaceWithFileAsync(command,"clearer.pdf",EvidenceBytes("clearer signature"));
  Assert.Equal(next,same);
  contract=await contracts.GetAsync(contract.Id);
  Assert.Equal("archived",contract.Status);Assert.Equal(next,contract.SignedFileId);
  var listed=await files.ListAsync(new("contract",contract.Id));var old=listed.Single(x=>x.Id==signed);Assert.Equal(next,old.ReplacedById);Assert.True(listed.Single(x=>x.Id==next).Evidence);
  Assert.Equal("%PDF-1.7 signature",Encoding.UTF8.GetString((await files.DownloadAsync(signed)).Data));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM attachment_replacements WHERE old_attachment_id=@old",new{old=signed}));
 });
 [PostgreSqlFact]public Task Evidence_replacement_agent_prepares_and_confirms_the_shared_operation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (shipping,shipment,old,files)=await ReceivedEvidence(f);
  var next=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"签字回单","",false,true),"new.pdf",EvidenceBytes("new"));
  var brain=new OperationSequenceBrain(("get_shipment",new{id=shipment.Id}),("prepare_attachment_action",new{action="replace",attachmentId=old,fileId=next,reason="扫描清晰度更正"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"用新回单替换旧回单");
  var loaded=await agent.GetAsync(chat);Assert.True(loaded.Proposals.Count==1,brain.Feedback+" "+JsonSerializer.Serialize(loaded.Turns));var proposal=Assert.Single(loaded.Proposals);Assert.Equal("attachment_replace",proposal.Operation);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.True((await files.ListAsync(new("shipment",shipment.Id))).Single(x=>x.Id==next).Evidence);
  Assert.Equal("received",(await shipping.GetAsync(shipment.Id)).Status);
 });
 [PostgreSqlFact]public Task Evidence_file_correction_replaces_direct_archive_source_without_creating_signing_facts()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,files,contract,source)=await DirectArchivedContract(f);
  var command=new AttachmentFileReplacement(source,contract.Version,Guid.NewGuid(),"历史归档原件更正");
  var next=await files.ReplaceWithFileAsync(command,"signed.pdf",EvidenceBytes("signed original"));
  Assert.Equal(next,await files.ReplaceWithFileAsync(command,"signed.pdf",EvidenceBytes("signed original")));
  contract=await contracts.GetAsync(contract.Id);
  Assert.Equal("archived",contract.Status);Assert.Null(contract.SignedFileId);Assert.Null(contract.ApprovedBodyFileId);
  var listed=await files.ListAsync(new("contract",contract.Id,contract.VersionId));
  var old=listed.Single(x=>x.Id==source);Assert.False(old.Evidence);Assert.Equal(next,old.ReplacedById);
  var corrected=listed.Single(x=>x.Id==next);Assert.Equal("合同正文",corrected.Category);Assert.True(corrected.Evidence);
  Assert.Equal("%PDF-1.7 source contract",Encoding.UTF8.GetString((await files.DownloadAsync(source)).Data));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM attachment_replacements WHERE old_attachment_id=@source",new{source}));
  var audit=await f.Sql.QuerySingleAsync<string>("SELECT details FROM audit_log WHERE action='contract.attachment.replace' AND resource_id=@id",new{id=contract.Id});
  Assert.Contains(source.ToString(),audit);Assert.Contains(next.ToString(),audit);Assert.Contains("\"reason\"",audit);
 });
 [PostgreSqlFact]public Task Evidence_file_correction_agent_replaces_direct_archive_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,files,contract,source)=await DirectArchivedContract(f);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain()));var chat=await agent.CreateAsync();
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"signed.pdf",EvidenceBytes("signed original"));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("list_conversation_files",new{}),("get_contract",new{id=contract.Id}),("prepare_attachment_action",new{action="replace",attachmentId=source,uploadFileId=file,reason="历史归档原件更正"}))));
  await agent.SendAsync(chat,Guid.NewGuid(),"更正直接归档合同的原件扫描件");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("attachment_replace",proposal.Operation);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  contract=await contracts.GetAsync(contract.Id);Assert.Equal("archived",contract.Status);Assert.Null(contract.SignedFileId);Assert.Null(contract.ApprovedBodyFileId);
  var listed=await files.ListAsync(new("contract",contract.Id,contract.VersionId));
  Assert.Equal(source,listed.Single(x=>x.ReplacedById is not null).Id);
  var corrected=Assert.Single(listed,x=>x.Id!=source);Assert.Equal("合同正文",corrected.Category);Assert.True(corrected.Evidence);
 });
 [PostgreSqlFact]public Task Evidence_file_correction_agent_uses_a_conversation_file_for_archived_contract()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,_,contract,signed)=await ArchivedSignedContract(f);
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain()));var chat=await agent.CreateAsync();
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"clearer.pdf",EvidenceBytes("clearer signature"));
  agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("list_conversation_files",new{}),("get_contract",new{id=contract.Id}),("prepare_attachment_action",new{action="replace",attachmentId=signed,uploadFileId=file,reason="扫描件更清晰"}))));
  await agent.SendAsync(chat,Guid.NewGuid(),"更正归档合同的签署件扫描件");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("attachment_replace",proposal.Operation);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  contract=await contracts.GetAsync(contract.Id);Assert.Equal("archived",contract.Status);Assert.NotEqual(signed,contract.SignedFileId);
 });
 [PostgreSqlFact]public Task Evidence_replacement_mcp_accepts_a_staged_file_for_an_archived_signed_copy()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,_,contract,signed)=await ArchivedSignedContract(f);
  var secret=await new PersonalApiTokens(new FixedUser(f.User),f.Db).CreateAsync("合同证据更正");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var access=new AgentAccessBusiness(new(identity!),f.Db);
  var pending=await access.StageAsync(await AttachmentService.ReadUploadAsync("clearer.pdf",EvidenceBytes("clearer signature"),null));
  var command=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{attachmentId=signed,uploadFileId=pending,version=contract.Version,reason="扫描件更清晰"}});
  var saved=JsonSerializer.SerializeToElement(await access.CallAsync("replace_contract_evidence",command));
  var next=saved.GetProperty("id").GetGuid();
  contract=await contracts.GetAsync(contract.Id);Assert.Equal("archived",contract.Status);Assert.Equal(next,contract.SignedFileId);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_access_uploads WHERE id=@pending",new{pending}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM attachment_replacements WHERE old_attachment_id=@signed",new{signed}));
 });
 [PostgreSqlFact]public Task Evidence_replacement_mcp_corrects_direct_archive_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (contracts,files,contract,source)=await DirectArchivedContract(f);
  var secret=await new PersonalApiTokens(new FixedUser(f.User),f.Db).CreateAsync("历史归档原件更正");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var access=new AgentAccessBusiness(new(identity!),f.Db);
  var pending=await access.StageAsync(await AttachmentService.ReadUploadAsync("signed.pdf",EvidenceBytes("signed original"),null));
  var command=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{attachmentId=source,uploadFileId=pending,version=contract.Version,reason="历史归档原件更正"}});
  var next=JsonSerializer.SerializeToElement(await access.CallAsync("replace_contract_evidence",command)).GetProperty("id").GetGuid();
  contract=await contracts.GetAsync(contract.Id);Assert.Equal("archived",contract.Status);Assert.Null(contract.SignedFileId);Assert.Null(contract.ApprovedBodyFileId);
  var listed=await files.ListAsync(new("contract",contract.Id,contract.VersionId));
  var old=listed.Single(x=>x.Id==source);Assert.Equal(next,old.ReplacedById);Assert.False(old.Evidence);
  var corrected=listed.Single(x=>x.Id==next);Assert.Equal("合同正文",corrected.Category);Assert.True(corrected.Evidence);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_access_uploads WHERE id=@pending",new{pending}));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM attachment_replacements WHERE old_attachment_id=@source",new{source}));
 });
 [PostgreSqlFact]public Task Evidence_replacement_mcp_lists_files_and_executes_without_a_conversation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var (shipping,shipment,old,files)=await ReceivedEvidence(f);
  var next=await files.UploadAsync(new(new("shipment",shipment.Id),shipment.Version,Guid.NewGuid(),"签字回单","",false,true),"new.pdf",EvidenceBytes("new"));
  shipment=await shipping.GetAsync(shipment.Id);
  var secret=await new PersonalApiTokens(new FixedUser(f.User),f.Db).CreateAsync("文件操作");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var access=new AgentAccessBusiness(new(identity!),f.Db);
  var listed=JsonSerializer.SerializeToElement(await access.CallAsync("list_document_attachments",JsonSerializer.SerializeToElement(new{kind="shipment",id=shipment.Id})));
  Assert.Equal(2,listed.GetArrayLength());
  var command=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{attachmentId=old,replacementId=next,version=shipment.Version,reason="扫描纠正"}});
  var saved=await access.CallAsync("replace_shipment_evidence",command);
  Assert.Equal(next,JsonSerializer.SerializeToElement(saved).GetProperty("id").GetGuid());
  await access.CallAsync("replace_shipment_evidence",command);
  shipment=await shipping.GetAsync(shipment.Id);
  await access.CallAsync("cleanup_shipment_evidence",JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{target=new{kind="shipment",id=shipment.Id},attachmentId=old,version=shipment.Version,reason="清理旧扫描"}}));
  Assert.Single(await files.ListAsync(new("shipment",shipment.Id)));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_conversations"));
 });
}

public sealed partial class AgentReplyProgressRenderingTests
{
 [Fact]public async Task Evidence_replacement_card_identifies_both_files_and_links_to_the_document()
 {
  var owner=Guid.NewGuid();var file=Guid.NewGuid();
  var preview=new AgentMaintenancePreview("shipment","attachment_replace",owner,5,"DN-TEST",
   JsonSerializer.SerializeToElement(new{file="旧回单.pdf",hash="OLD"}),JsonSerializer.SerializeToElement(new{file="清晰回单.pdf",hash="NEW",reason="扫描更清晰"}));
  var proposal=new AgentProposal{Kind="shipment",Operation="attachment_replace",State="pending",ApprovalReady=true,ExpiresAt=DateTime.UtcNow.AddMinutes(5),PreviewJson=JsonSerializer.Serialize(preview)};
  var html=await Render<MonoFlow.Web.Components.Agent.AgentMaintenanceCard>(new(){["Proposal"]=proposal});
  Assert.Contains("替换凭证",html);Assert.Contains("旧回单.pdf",html);Assert.Contains("清晰回单.pdf",html);Assert.Contains("确认替换",html);
  proposal.State="confirmed";proposal.ResultId=file;
  html=await Render<MonoFlow.Web.Components.Agent.AgentProposalResult>(new(){["Proposal"]=proposal});
  Assert.Contains("/shipments/"+owner,html);Assert.DoesNotContain("/shipments/"+file,html);
 }
}
