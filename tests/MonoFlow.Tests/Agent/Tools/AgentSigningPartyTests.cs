using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Signing_party_revision_keeps_identity_and_omitted_saved_fields_without_discard()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new SigningPartyService(new FixedUser(f.User),f.Db);
  var party=new SigningParty{Label="修订主体",Profile=new(){Name="修订公司",Phone="010-12345678",Email="contact@example.com"}};await service.SaveAsync(party,Guid.NewGuid());
  Guid proposalId=default;string oldHash="";
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_signing_parties",new{search="修订主体",includeInactive=false,page=1})),
   _=>Task.FromResult(RepairCall("prepare_signing_party",new{id=party.Id,changes=new{profile=new{phone="010-87654321",email=""}}})),
   messages=>{var receipt=RepairReceipt(messages);proposalId=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid();oldHash=receipt.GetProperty("proposalHash").GetString()!;return Task.FromResult(RepairCall("prepare_signing_party",new{expectedHash=oldHash,id=party.Id,changes=new{profile=new{phone="业务：010-12345678；开票：010-87654321"}}}));},
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("replaced",receipt.GetProperty("proposalChange").GetString());Assert.Equal(proposalId,receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());return Task.FromResult(Final("已修订联系电话，保留原邮箱。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"修订联系方式");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.True(proposal.ApprovalReady);Assert.Equal(proposalId,proposal.Id);Assert.NotEqual(oldHash,proposal.Hash);
  Assert.DoesNotContain(view.Events,e=>e.Tool=="discard_proposal");Assert.Contains(view.Events,e=>e.Summary?.Key=="已修订操作内容，尚未提交或保存。");
  Assert.Equal("010-12345678",Assert.Single(await service.ListAsync(true)).Profile.Phone);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,oldHash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var saved=Assert.Single(await service.ListAsync(true));Assert.Equal("业务：010-12345678；开票：010-87654321",saved.Profile.Phone);Assert.Equal("contact@example.com",saved.Profile.Email);
 });
 [PostgreSqlFact]
 public Task Signing_party_tools_create_patch_and_switch_default_through_shared_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new SigningPartyService(new FixedUser(f.User),f.Db);
  var old=new SigningParty{Label="原主体",Default=true,Profile=new(){Name="原公司"}};await service.SaveAsync(old,Guid.NewGuid());
  var create=new OperationSequenceBrain(("prepare_signing_party",new{id=(Guid?)null,changes=new{label="新主体",@default=true,profile=new{name="新公司",bankName="原开户行",bankAccount="00123456",bankCode="003071000001",signer="张三"}}}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(create));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"添加并设为默认");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("signing_party",proposal.Kind);Assert.True(proposal.ApprovalReady);
  var preview=JsonSerializer.Deserialize<AgentMaintenancePreview>(proposal.PreviewJson)!;Assert.Equal("原主体",preview.Before.GetProperty("defaultParty").GetProperty("label").GetString());
  Assert.Single(await service.ListAsync(true));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var added=(await service.ListAsync(true)).Single(p=>p.Label=="新主体");Assert.True(added.Default);Assert.False((await service.ListAsync(true)).Single(p=>p.Id==old.Id).Default);
  var update=new OperationSequenceBrain(("list_signing_parties",new{search="新主体",includeInactive=false,page=1}),("prepare_signing_party",new{id=added.Id,changes=new{profile=new{signer="李四"}}}));
  agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(update));chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"只改签署人");
  Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(chat)).Proposals).State);var changed=(await service.ListAsync(true)).Single(p=>p.Id==added.Id);
  Assert.Equal("李四",changed.Profile.Signer);Assert.Equal("原开户行",changed.Profile.BankName);Assert.Equal("00123456",changed.Profile.BankAccount);Assert.Equal("003071000001",changed.Profile.BankCode);Assert.True(changed.Default);
 });
 [PostgreSqlFact]
 public Task Signing_party_batch_reuses_created_identity_and_saves_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var steps=new object[]{new{key="party",tool="prepare_signing_party",dependsOn=Array.Empty<string>(),arguments=(object)new{id=(Guid?)null,changes=new{label="组合主体",profile=new{name="组合公司"}}}},new{key="edit",tool="prepare_signing_party",dependsOn=new[]{"party"},arguments=(object)new{id=new Dictionary<string,string>{{"$ref","party.id"}},changes=new{profile=new{signer="王五"}}}}};
  var brain=new OperationSequenceBrain(("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"添加主体并设置签署人");
  var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal("batch",proposal.Operation);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM signing_parties"));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  var party=Assert.Single(await new SigningPartyService(new FixedUser(f.User),f.Db).ListAsync(true));Assert.Equal("王五",party.Profile.Signer);
 });
 [PostgreSqlFact]
 public Task Signing_party_stale_version_or_default_change_cannot_be_silently_saved()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new SigningPartyService(new FixedUser(f.User),f.Db);var party=new SigningParty{Label="并发主体",Profile=new(){Name="原名"}};await service.SaveAsync(party,Guid.NewGuid());
  foreach(var conflict in new[]{"version","default"}){
   var brain=new OperationSequenceBrain(("list_signing_parties",new{search="并发主体",includeInactive=true,page=1}),("prepare_signing_party",new{id=party.Id,changes=new{label="待保存名称",@default=true}}));
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"变更主体");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);
   if(conflict=="version"){var changed=(await service.ListAsync(true)).Single(v=>v.Id==party.Id);changed.Profile=new(){Name="已被修改"};await service.SaveAsync(changed,Guid.NewGuid());}
   else await service.SaveAsync(new(){Label="另一个默认",Default=true,Profile=new(){Name="其他公司"}},Guid.NewGuid());
   await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal("并发主体",(await service.ListAsync(true)).Single(v=>v.Id==party.Id).Label);
  }
 });
 [PostgreSqlFact]
 public Task Signing_party_reads_and_history_follow_existing_permissions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new SigningPartyService(new FixedUser(f.User),f.Db);await service.SaveAsync(new(){Label="授权主体",Profile=new(){Name="主体公司",BankAccount="account-private"}},Guid.NewGuid());
  var reader=await GroupUser(f,"party-reader",[new("contract.write",DataScope.All),new("contract.amount.read",DataScope.All)]);
  var brain=new OperationSequenceBrain(("list_signing_parties",new{search="",includeInactive=false,page=1}));var agent=new AgentService(new FixedUser(reader.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查主体");Assert.False(Assert.Single((await agent.GetAsync(chat)).Turns).ContentRestricted);Assert.Contains("account-private",brain.Feedback);
  var actor=new Actor(reader.Id,Guid.NewGuid(),"reader",true,[new("contract.write",DataScope.All),new("contract.amount.read",DataScope.All)]);Assert.Contains(AgentService.AvailableTools(actor),t=>t.Name=="list_signing_parties");Assert.DoesNotContain(AgentService.AvailableTools(actor),t=>t.Name=="prepare_signing_party");
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN (SELECT role_id FROM user_roles WHERE user_id=@Id) AND permission='contract.amount.read'",new{reader.Id});var hidden=await agent.GetAsync(chat);Assert.True(Assert.Single(hidden.Turns).ContentRestricted);Assert.Empty(hidden.Events);
 });
}
