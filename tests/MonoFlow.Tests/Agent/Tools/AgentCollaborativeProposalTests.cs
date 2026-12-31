using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 sealed class CustomerOrderAppendBrain:IAgentModel
 {
  int step;
  public bool PauseAfterCustomer,BadReference;
  public Guid ProposalId;public string Hash="",Code="",Feedback="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   if(step++==0)return Task.FromResult(Call("search_products",new{search="AGENT-P"}));
   if(step==2)return Task.FromResult(Call("prepare_customer",new{name="组合新客户"}));
   if(ProposalId==Guid.Empty){
    var receipt=JsonSerializer.Deserialize<JsonElement>(Content(JsonSerializer.SerializeToElement(messages.Last())));
    ProposalId=receipt.GetProperty("outcome").GetProperty("proposalId").GetGuid();Hash=receipt.GetProperty("proposalHash").GetString()!;Code=receipt.GetProperty("preview").GetProperty("code").GetString()!;
   }
   if(PauseAfterCustomer){step=2;return Task.FromResult(new AgentModelReply("客户资料已准备。"));}
   if(step==3)return Task.FromResult(Call("prepare_operations",new{appendTo=ProposalId,expectedHash=Hash,steps=new[]{new{key="order",tool="prepare_order",arguments=new{
    customerCode=new Dictionary<string,string>{{"$ref",BadReference?"prior.missing":"prior.code"}},date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,
    lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}
   }}}}));
   Feedback=Content(JsonSerializer.SerializeToElement(messages.Last()));return Task.FromResult(new AgentModelReply("已核对客户与订单。"));
  }
 }
 [PostgreSqlFact]public Task Standalone_customer_can_be_extended_into_atomic_order_in_same_turn()=>CustomerOrderExtension(false);
 [PostgreSqlFact]public Task Standalone_customer_can_be_extended_into_atomic_order_in_later_turn()=>CustomerOrderExtension(true);
 static Task CustomerOrderExtension(bool later)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new CustomerOrderAppendBrain{PauseAfterCustomer=later};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"建立客户并准备订单");
  if(later){Assert.Equal("customer",Assert.Single((await agent.GetAsync(chat)).Proposals).Kind);brain.PauseAfterCustomer=false;await agent.SendAsync(chat,Guid.NewGuid(),"把订单追加进去，一起确认");}
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(brain.ProposalId,proposal.Id);Assert.Equal("operations",proposal.Kind);Assert.NotEqual(brain.Hash,proposal.Hash);
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!;Assert.Equal(2,plan.Steps.Count);Assert.Equal("prior",plan.Steps[0].Key);Assert.Equal(new[]{"prior"},plan.Steps[1].DependsOn);
  var customer=JsonSerializer.Deserialize<SalesCustomerDraft>(plan.Steps[0].Proposal.PayloadJson)!;var order=JsonSerializer.Deserialize<OrderDraft>(plan.Steps[1].Proposal.PayloadJson)!;
  Assert.Equal(customer.Id,order.CustomerId);Assert.Equal(brain.Code,customer.Input.Code);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,brain.Hash));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders WHERE customer_id=@id",new{id=customer.Id}));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
 });
 [PostgreSqlFact]public Task Invalid_extension_keeps_original_customer_card_without_partial_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new CustomerOrderAppendBrain{BadReference=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备客户订单");
  var p=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("customer",p.Kind);Assert.Equal(brain.Hash,p.Hash);Assert.Equal("pending",p.State);Assert.Contains("invalid_arguments",brain.Feedback);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Any_authorized_group_member_can_confirm_customer_order_and_retry_without_duplicate_saves()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"shared-confirmer");await peer.Agent.SetPreferenceAsync("direct");var brain=new CustomerOrderAppendBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"客户订单协作",[peer.Id]));await agent.SendAsync(group,Guid.NewGuid(),"新建客户并下单");
  var proposal=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);Assert.Equal(f.User,proposal.ExecutorUserId);
  var id=await peer.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);Assert.Equal(id,await agent.ConfirmAsync(group,proposal.Id,proposal.Hash));
  Assert.Equal(peer.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT owner_id FROM customers WHERE id=@id",new{id}));Assert.Equal((f.User,peer.Id),await f.Sql.QuerySingleAsync<(Guid,Guid)>("SELECT owner_id,created_by FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var saved=Assert.Single((await agent.GetAsync(group)).Proposals);Assert.Equal(peer.Id,saved.ExecutorUserId);Assert.Equal(proposal.Hash,saved.Hash);Assert.Equal("confirmed",saved.State);
  Assert.Equal(peer.Id,await f.Sql.ExecuteScalarAsync<Guid>("SELECT actor_id FROM audit_log WHERE action='agent.proposal.approval' AND resource_id=@id",new{id=proposal.Id}));
 });
 [PostgreSqlFact]public Task Read_only_group_member_cannot_confirm_and_does_not_consume_shared_card()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var reader=await GroupUser(f,"shared-reader",PermissionCatalog.All.Where(p=>p.Code.EndsWith(".view")||p.Code.EndsWith(".read")).Select(p=>new Grant(p.Code,DataScope.All)).ToList());await reader.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"权限协作",[reader.Id]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await reader.Agent.GetAsync(group)).Proposals);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal("access_denied",error.Code);Assert.Equal("pending",Assert.Single((await f.Agent.GetAsync(group)).Proposals).State);Assert.Single((await f.Agent.GetAsync(group)).Turns);
  await f.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [PostgreSqlFact]public Task Group_partial_permissions_roll_back_customer_before_order_and_leave_card_available()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"customer-only",PermissionCatalog.All.Where(p=>p.Code!="order.write").Select(p=>new Grant(p.Code,DataScope.All)).ToList());await peer.Agent.SetPreferenceAsync("direct");var brain=new CustomerOrderAppendBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"整组权限",[peer.Id]));await agent.SendAsync(group,Guid.NewGuid(),"创建客户和订单");var p=Assert.Single((await agent.GetAsync(group)).Proposals);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>peer.Agent.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal("access_denied",error.Code);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal("pending",Assert.Single((await agent.GetAsync(group)).Proposals).State);
  await agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Group_concurrent_confirmations_from_different_services_only_save_once()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"parallel-confirmer");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"同时确认",[peer.Id]));await f.Agent.SendAsync(group,Guid.NewGuid(),"准备报价");var p=Assert.Single((await f.Agent.GetAsync(group)).Proposals);
  async Task<Guid?> Attempt(AgentService agent){try{return await agent.ConfirmAsync(group,p.Id,p.Hash);}catch(RuleViolation e){Assert.Contains("正在处理",e.Message);return null;}}
  var attempts=await Task.WhenAll(Attempt(f.Agent),Attempt(peer.Agent));Assert.Contains(attempts,x=>x.HasValue);var first=await f.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal(first,await peer.Agent.ConfirmAsync(group,p.Id,p.Hash));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='agent.proposal.approval' AND resource_id=@id",new{id=p.Id}));
 });
 [PostgreSqlFact]public Task Group_confirmation_of_existing_order_update_preserves_business_owner()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await CommercialUpdateSetup(f,"order");var peer=await GroupUser(f,"order-confirmer");await peer.Agent.SetPreferenceAsync("direct");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(setup.Model));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"修改订单",[peer.Id]));await agent.SendAsync(group,Guid.NewGuid(),"调整订单条款和价格");var p=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);
  await peer.Agent.ConfirmAsync(group,p.Id,p.Hash);var order=await CommercialGet(f,"order",setup.Document.Id);Assert.Equal(setup.Document.OwnerId,order.OwnerId);Assert.Equal(450.03m,order.Gross);var saved=Assert.Single((await agent.GetAsync(group)).Proposals);var preview=JsonSerializer.Deserialize<CommercialUpdatePreview>(saved.PreviewJson)!;Assert.Equal(peer.Id,preview.ExecutorId);Assert.Equal(setup.Document.OwnerId,preview.OwnerId);
 });

}
