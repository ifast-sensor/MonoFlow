using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static object ContractPartyArguments(SalesDocument order,Guid party)=>new{orderId=order.Id,signingPartyId=party,date=BusinessDate.Today,title="指定主体合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="按原件约定",payments=new[]{new{label="约定款",trigger="签署后",dueDate=(DateOnly?)null,amount=order.Gross!.Value}}};
 [PostgreSqlFact]public Task Contract_tools_select_nondefault_party_and_keep_the_frozen_snapshot_on_unrelated_updates()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await ContractSetup(f);var parties=new SigningPartyService(new FixedUser(f.User),f.Db);
  var original=new SigningParty{Label="默认",Default=true,Profile=new(){Name="默认公司"}};var selected=new SigningParty{Label="盈欧",Profile=new(){Name="盈欧公司",Signer="原签署人"}};
  await parties.SaveAsync(original,Guid.NewGuid());await parties.SaveAsync(selected,Guid.NewGuid());
  var prepared=await PrepareSequence(f,("search_orders",new{search=s.Order.Number,page=1}),("get_order",new{id=s.Order.Id}),("list_signing_parties",new{search="盈欧",includeInactive=false,page=1}),("prepare_contract",ContractPartyArguments(s.Order,selected.Id)));
  var preview=JsonSerializer.Deserialize<AgentContractPreview>(prepared.Proposal.PreviewJson)!;Assert.Equal(selected.Id,preview.SigningPartyId);Assert.Equal("盈欧公司",preview.SigningParty!.Name);
  var id=await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);var contracts=new ContractService(new FixedUser(f.User),f.Db);Assert.Equal(selected.Id,(await contracts.GetAsync(id)).SigningPartyId);
  var contract=await contracts.GetAsync(id);await f.Db.RunBusinessAsync(async db=>{await db.SaveBusinessContactAsync("contract_versions",contract.CompanyId,contract.VersionId,new(null,"合同联系人","13800000000",""));return true;});
  selected=(await parties.ListAsync(true)).Single(p=>p.Id==selected.Id);selected.Profile=selected.Profile with{Name="后来更名的公司",Signer="后来的签署人"};await parties.SaveAsync(selected,Guid.NewGuid());
  var reader=await GroupUser(f,"contract-list-reader",[new("contract.view",DataScope.All)]);
  var listed=Assert.Single((await new ContractService(new FixedUser(reader.Id),f.Db).PageAsync(new())).Items);
  Assert.Equal("盈欧公司",listed.SigningPartyName);Assert.Equal("合同联系人",listed.ContactName);Assert.Equal("13800000000",listed.ContactPhone);Assert.Null(listed.Amount);Assert.Null(listed.SigningParty);
  var edit=await PrepareSequence(f,("search_contracts",new{search="指定主体合同",page=1}),("get_contract",new{id}),("prepare_contract_update",new{contractId=id,changes=new{title="保留原主体"}}));
  await edit.Agent.ConfirmAsync(edit.Chat,edit.Proposal.Id,edit.Proposal.Hash);var saved=await contracts.GetAsync(id);Assert.Equal(selected.Id,saved.SigningPartyId);Assert.Equal("原签署人",saved.SigningParty!.Signer);
  edit=await PrepareSequence(f,("search_contracts",new{search=saved.Number,page=1}),("get_contract",new{id}),("list_signing_parties",new{search="默认",includeInactive=false,page=1}),("prepare_contract_update",new{contractId=id,changes=new{signingPartyId=original.Id}}));
  var diff=JsonSerializer.Deserialize<AgentContractUpdatePreview>(edit.Proposal.PreviewJson)!;Assert.Equal("盈欧公司",diff.Before.SigningParty!.Name);Assert.Equal("默认公司",diff.After.SigningParty!.Name);
  await edit.Agent.ConfirmAsync(edit.Chat,edit.Proposal.Id,edit.Proposal.Hash);Assert.Equal(original.Id,(await contracts.GetAsync(id)).SigningPartyId);
 });
 [PostgreSqlFact]public Task Contract_party_change_after_preparation_invalidates_confirmation_instead_of_silently_changing_the_party()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await ContractSetup(f);var parties=new SigningPartyService(new FixedUser(f.User),f.Db);var party=new SigningParty{Label="选定",Profile=new(){Name="原主体"}};await parties.SaveAsync(party,Guid.NewGuid());
  var prepared=await PrepareSequence(f,("search_orders",new{search=s.Order.Number,page=1}),("get_order",new{id=s.Order.Id}),("list_signing_parties",new{search="选定",includeInactive=false,page=1}),("prepare_contract",ContractPartyArguments(s.Order,party.Id)));
  party=(await parties.ListAsync(true)).Single();party.Profile=party.Profile with{Name="后来修改的主体"};await parties.SaveAsync(party,Guid.NewGuid());
  await Assert.ThrowsAsync<RuleViolation>(()=>prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash));
  Assert.Empty((await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items);
 });
 [PostgreSqlFact]public Task Contract_party_selection_requires_an_authorized_query_and_an_active_party()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await ContractSetup(f);var parties=new SigningPartyService(new FixedUser(f.User),f.Db);var party=new SigningParty{Label="停用",Active=false,Profile=new(){Name="停用主体"}};await parties.SaveAsync(party,Guid.NewGuid());
  foreach(var queried in new[]{false,true}){
   var calls=new List<(string Tool,object Args)>{("search_orders",new{search=s.Order.Number,page=1}),("get_order",new{id=s.Order.Id})};
   if(queried)calls.Add(("list_signing_parties",new{search="停用",includeInactive=true,page=1}));calls.Add(("prepare_contract",ContractPartyArguments(s.Order,party.Id)));
   var brain=new OperationSequenceBrain(calls.ToArray());var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按指定主体准备");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("blocked",brain.Feedback);
  }
 });
}
