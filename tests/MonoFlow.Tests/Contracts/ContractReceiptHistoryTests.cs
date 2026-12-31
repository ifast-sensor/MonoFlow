using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Contract_receipt_contract_search_includes_business_collaborator_amounts()
  =>CheckContractReceiptSearch("all");

 [PostgreSqlFact] public Task Contract_receipt_status_filter_rechecks_business_membership_on_recall()
  =>CheckContractReceiptSearch("partial");

 [PostgreSqlFact] public Task Contract_receipt_group_search_requires_common_amount_access()
  =>CheckContractReceiptSearch("all",group:true);

 static Task CheckContractReceiptSearch(string status,bool group=false)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var peer=await GroupUser(f,"receipt-participant",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Business)]);
  var contract=new ContractArchiveInput{CustomerId=f.Customer,Title="协作回款合同",Amount=25000,OpeningReceived=18765};
  await new ContractService(new FixedUser(f.User),f.Db).ArchiveAsync(contract,Guid.NewGuid(),"history.pdf",EvidenceBytes("history"));
  var link=new{id=contract.Id,user=peer.Id};
  await f.Sql.ExecuteAsync("INSERT INTO document_participants(company_id,contract_id,user_id) SELECT company_id,@id,@user FROM users WHERE id=@user",link);
  var probe=new HistoryProbe();
  var agent=new AgentService(new FixedUser(group?f.User:peer.Id),f.Db,new ProposalRequestModel(probe));
  if(group)await peer.Agent.SetPreferenceAsync("direct");
  async Task<(Guid Chat,Guid Turn,System.Text.Json.JsonElement[] Items)> Search()
  {
   var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"回款范围",[peer.Id])):await agent.CreateAsync();
   var turn=Guid.NewGuid();
   probe.Plan(new HistoryRequest("search_contracts",new{search=contract.Title,page=1,collectionStatus=status}));
   await agent.SendAsync(chat,turn,"核对合同回款");
   return(chat,turn,Assert.Single(probe.Results).GetProperty("items").EnumerateArray().ToArray());
  }

  var original=await Search();
  var item=Assert.Single(original.Items);
  Assert.Equal(contract.Id,item.GetProperty("id").GetGuid());
  if(status=="all"){
   Assert.True(item.GetProperty("amountVisible").GetBoolean());
   Assert.Equal(25000m,item.GetProperty("total").GetDecimal());
   Assert.Equal(18765m,item.GetProperty("balance").GetProperty("received").GetDecimal());
  }
  await f.Sql.ExecuteAsync("DELETE FROM document_participants WHERE contract_id=@id AND user_id=@user",link);
  var fresh=await Search();
  if(status=="all"){
   var limited=Assert.Single(fresh.Items);
   Assert.False(limited.GetProperty("amountVisible").GetBoolean());
   Assert.False(limited.TryGetProperty("balance",out _));
   Assert.False(limited.TryGetProperty("total",out _));
  }else Assert.Empty(fresh.Items);

  Assert.True(Assert.Single((await peer.Agent.GetAsync(original.Chat)).Turns).ContentRestricted);
  probe.Plan(new HistoryRequest("read_conversation_message",new{turnId=original.Turn,part="progress",offset=0,limit=8000}));
  await agent.SendAsync(original.Chat,Guid.NewGuid(),"回读上次合同筛选结果");
  AssertBlockedReceipt(probe.Results);
 });

 [PostgreSqlFact] public Task Contract_receipt_search_history_rechecks_amount_permission()
  =>CheckCustomerReceiptHistory(detail:false,narrow:false);

 [PostgreSqlFact] public Task Contract_receipt_customer_detail_history_rechecks_amount_permission()
  =>CheckCustomerReceiptHistory(detail:true,narrow:false);

 [PostgreSqlFact] public Task Contract_receipt_search_history_rechecks_each_contract_when_scope_narrows()
  =>CheckCustomerReceiptHistory(detail:false,narrow:true);

 static Task CheckCustomerReceiptHistory(bool detail,bool narrow)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var other=await GroupUser(f,"other-receipts",[new("contract.view",DataScope.Owner)]);
  var contract=new ContractArchiveInput{OwnerId=other.Id,CustomerId=f.Customer,Title="历史合同",Amount=25000,OpeningReceived=18765};
  var contracts=new ContractService(user,f.Db);
  await contracts.ArchiveAsync(contract,Guid.NewGuid(),"history.pdf",EvidenceBytes("history"));
  if(narrow){
   var own=new ContractArchiveInput{CustomerId=f.Customer,Title="本人合同",Amount=2000,OpeningReceived=1234};
   await contracts.ArchiveAsync(own,Guid.NewGuid(),"own.pdf",EvidenceBytes("own"));
  }

  async Task<(AgentService Agent,Guid Chat,string Result)> ReadCustomer()
  {
   // 详情用不含回款的列表取得客户 ID，避免搜索已记录的权限掩盖详情遗漏。
   var model=detail
    ?new OperationSequenceBrain(("list_customers",new{search="AGENT-C",status="active",page=1}),("get_customer",new{id=f.Customer}))
    :new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}));
   var agent=new AgentService(user,f.Db,new ProposalRequestModel(model));
   var chat=await agent.CreateAsync();
   await agent.SendAsync(chat,Guid.NewGuid(),"核对 AGENT-C 的回款情况");
   Assert.Contains(f.Customer.ToString(),model.Feedback);
   Assert.DoesNotContain(contract.Id.ToString(),model.Feedback);
   return(agent,chat,model.Feedback);
  }

  var original=await ReadCustomer();
  var total=narrow?"19999":"18765";
  Assert.Contains(total,original.Result);
  Assert.False(Assert.Single((await original.Agent.GetAsync(original.Chat)).Turns).ContentRestricted);
  if(narrow)await f.Sql.ExecuteAsync("UPDATE role_grants SET scope='Owner' WHERE permission='contract.amount.read' AND role_id IN (SELECT role_id FROM user_roles WHERE user_id=@User)",new{f.User});
  else await RevokeReceiptGrant(f,"contract.amount.read");

  var fresh=await ReadCustomer();
  Assert.DoesNotContain(total,fresh.Result);
  if(narrow)Assert.Contains("1234",fresh.Result);
  Assert.False(Assert.Single((await fresh.Agent.GetAsync(fresh.Chat)).Turns).ContentRestricted);
  var history=Assert.Single((await original.Agent.GetAsync(original.Chat)).Turns);
  Assert.True(history.ContentRestricted);
  Assert.Empty(history.Answer);
 });
}
