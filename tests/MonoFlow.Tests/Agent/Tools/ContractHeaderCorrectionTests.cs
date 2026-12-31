using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Contract_header_correction_changes_only_the_reviewed_contract_and_rechecks_the_signing_party()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var family=await CorrectionFamily(f);
  var current=new FixedUser(f.User);
  var service=new DocumentCorrectionService(current,f.Db);
  var parties=new SigningPartyService(current,f.Db);
  var contracts=new ContractService(current,f.Db);
  var owner=await GroupUser(f,"correct-owner",[new("contract.view",DataScope.Owner)]);
  var old=family.Contract;
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractService(new FixedUser(owner.Id),f.Db).GetAsync(old.Id));
  var input=new DocumentCorrectionInput{Kind="contract",Id=old.Id,Version=old.Version,OwnerId=owner.Id,Reason="负责人录错"};
  var preview=await service.PreviewAsync(input);
  var change=Assert.Single(preview.Documents);
  Assert.Equal(old.OwnerId,change.Owner!.Before.Id);
  Assert.Equal(owner.Id,change.Owner.After.Id);
  Assert.Null(change.SigningParty);
  await service.SaveAsync(input,preview,Guid.NewGuid());
  var saved=await new ContractService(new FixedUser(owner.Id),f.Db).GetAsync(old.Id);
  Assert.Equal(owner.Id,saved.OwnerId);
  Assert.Equal(old.SigningPartyId,saved.SigningPartyId);
  input.Version=saved.Version;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));
  input.OwnerId=Guid.NewGuid();
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(input));

  var party=new SigningParty{Label="原件主体",Profile=new(){Name="合同签约公司",TaxNumber="TEST123",BankAccount="private-bank"}};
  await parties.SaveAsync(party,Guid.NewGuid());
  input.OwnerId=null;input.SigningPartyId=party.Id;input.Reason="按签署原件纠正主体";
  preview=await service.PreviewAsync(input);
  change=Assert.Single(preview.Documents);
  Assert.Null(change.Owner);
  Assert.Equal("TEST123",change.SigningParty!.After.Detail);
  Assert.DoesNotContain("private-bank",JsonSerializer.Serialize(preview));
  party=(await parties.ListAsync(true)).Single(p=>p.Id==party.Id);
  party.Profile=party.Profile with{BankAccount="updated-bank"};
  await parties.SaveAsync(party,Guid.NewGuid());
  Assert.Equal("version_conflict",(await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(input,preview,Guid.NewGuid()))).Code);
  await service.SaveAsync(input,await service.PreviewAsync(input),Guid.NewGuid());
  saved=await contracts.GetAsync(old.Id);
  Assert.Equal(owner.Id,saved.OwnerId);
  Assert.Equal("updated-bank",saved.SigningParty!.BankAccount);
  Assert.Equal(old.SignedFileId,saved.SignedFileId);
  Assert.Equal(old.VersionId,saved.VersionId);
  Assert.Equal(old.Status,saved.Status);
  Assert.Equal(family.Order.Version,(await new SalesService(current,f.Db).OrderAsync(family.Order.Id)).Version);
  Assert.Equal(family.Shipment.Version,(await new ShipmentService(current,f.Db).GetAsync(family.Shipment.Id)).Version);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.correction' AND resource_id=@Id",new{old.Id}));
 });

 [PostgreSqlFact]
 public Task Contract_header_correction_agent_can_choose_owner_and_party_without_commercial_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var family=await CorrectionFamily(f);
  var editor=await GroupUser(f,"header-editor",[new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All)]);
  var party=new SigningParty{Label="签约主体",Profile=new(){Name="原件公司",TaxNumber="TEST321",BankAccount="private-account"}};
  await new SigningPartyService(new FixedUser(f.User),f.Db).SaveAsync(party,Guid.NewGuid());
  var brain=new OperationSequenceBrain(("get_contract",new{id=family.Contract.Id}),("search_people",new{search="header-editor"}),
   ("list_signing_parties",new{search="原件公司",includeInactive=false,page=1}),
   ("prepare_contract_update",new{contractId=family.Contract.Id,correction=true,reason="按原件纠正",changes=new{ownerId=editor.Id,signingPartyId=party.Id,externalNumber="BUY-109"}}));
  var agent=new AgentService(new FixedUser(editor.Id),f.Db,new ProposalRequestModel(brain));
  var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"按原件纠正合同负责人、签约主体和对方合同号");
  var view=await agent.GetAsync(chat);
  Assert.DoesNotContain("private-account",brain.Feedback);
  Assert.True(view.Proposals.Count==1,brain.Feedback);
  var proposal=Assert.Single(view.Proposals);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var result=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(family.Contract.Id);
  Assert.Equal(editor.Id,result.OwnerId);
  Assert.Equal(party.Id,result.SigningPartyId);
  Assert.Equal("BUY-109",result.ExternalNumber);
 });

 [PostgreSqlFact]
 public Task Contract_number_correction_via_mcp_requires_review_and_handles_retries_and_permission_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var family=await CorrectionFamily(f);
  var contract=family.Contract;
  var editor=await GroupUser(f,"number-editor",[new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All),new("order.view",DataScope.All)]);
  var tokens=new PersonalApiTokens(new FixedUser(editor.Id),f.Db);
  var secret=await tokens.CreateAsync("纠正测试");
  var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var mcp=new AgentAccessBusiness(new(identity!),f.Db);
  var contracts=new ContractService(new FixedUser(f.User),f.Db);
  var web=new JsonSerializerOptions(JsonSerializerDefaults.Web);
  async Task<JsonElement> Call(string tool,object args)=>JsonSerializer.SerializeToElement(await mcp.CallAsync(tool,JsonSerializer.SerializeToElement(args,web)),web);
  var target=new{kind="contract",id=contract.Id};
  var current=await Call("get_document_correction",target);
  Assert.Equal(contract.ExternalNumber,current.GetProperty("contractOptions").GetProperty("externalNumber").GetString());
  Assert.Equal(JsonValueKind.Null,current.GetProperty("document").GetProperty("lines")[0].GetProperty("beforeCommercial").ValueKind);
  var input=new DocumentCorrectionInput{Kind="contract",Id=contract.Id,Version=contract.Version,ExternalNumber="PO-009",Reason="按原件纠正"};
  var review=await Call("preview_document_correction",input);
  var number=Assert.Single(review.GetProperty("preview").GetProperty("documents").EnumerateArray()).GetProperty("externalNumber");
  Assert.Equal(contract.ExternalNumber,number.GetProperty("before").GetString());
  Assert.Equal(input.ExternalNumber,number.GetProperty("after").GetString());
  Assert.Equal(contract.Version,(await contracts.GetAsync(contract.Id)).Version);
  var previewHash=review.GetProperty("previewHash").GetString();
  var requestId=Guid.NewGuid();
  Task<JsonElement> Save()=>Call("save_document_correction",new{requestId,input,previewHash});
  input.ExternalNumber="PO-010";
  Assert.Equal("version_conflict",(await Assert.ThrowsAsync<RuleViolation>(Save)).Code);
  input.ExternalNumber="PO-009";
  Assert.False((await Save()).GetProperty("replayed").GetBoolean());
  Assert.True((await Save()).GetProperty("replayed").GetBoolean());
  var saved=await contracts.GetAsync(contract.Id);
  Assert.Equal("PO-009",saved.ExternalNumber);
  Assert.Equal(contract.Version+1,saved.Version);
  Assert.Equal(contract.Number,saved.Number);
  Assert.Equal(contract.SignedFileId,saved.SignedFileId);
  Assert.Equal(family.Order.Version,(await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(family.Order.Id)).Version);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.correction' AND resource_id=@Id AND details::jsonb->'ExternalNumber'->>'After'='PO-009'",new{contract.Id}));
  await Assert.ThrowsAsync<RuleViolation>(()=>Call("preview_document_correction",new{kind="order",id=family.Order.Id,version=family.Order.Version,reason="核对日期",date=family.Order.Date.AddDays(-1)}));
  var service=new DocumentCorrectionService(new FixedUser(editor.Id),f.Db);
  var clear=new DocumentCorrectionInput{Kind="contract",Id=contract.Id,Version=saved.Version,ExternalNumber=new string('9',101),Reason="原件无对方编号"};
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(clear));
  clear.ExternalNumber=saved.ExternalNumber;
  await Assert.ThrowsAsync<RuleViolation>(()=>service.PreviewAsync(clear));
  clear.ExternalNumber="";
  var clearReview=await service.PreviewAsync(clear);
  await service.SaveAsync(clear,clearReview,Guid.NewGuid());
  Assert.Equal("",(await contracts.GetAsync(contract.Id)).ExternalNumber);
  Assert.Equal("version_conflict",(await Assert.ThrowsAsync<RuleViolation>(()=>Call("save_document_correction",new{requestId=Guid.NewGuid(),input,previewHash}))).Code);
  await f.Sql.ExecuteAsync("UPDATE role_grants SET permission='order.recording.correct' WHERE permission='contract.recording.correct' AND role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id)",new{editor.Id});
  Assert.Contains(await mcp.ListAsync(),t=>t.Name=="save_document_correction");
  Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(Save)).Code);
 });
}
