using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Operations_shipment_preview_preserves_the_order_line_specification_snapshot()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f,false);var ids=await QueryDocumentsFixture(f);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(ids.Order);var item=order.Lines[0];
  var steps=new[]{new{key="ship",tool="prepare_shipment",dependsOn=Array.Empty<string>(),arguments=(object)new{orderId=ids.Order,date=BusinessDate.Today,recipient=order.Recipient,phone=order.Phone,address=order.ShippingAddress,addressReason="",carrier="",trackingNo="",lines=new[]{new{orderItemId=item.Id,quantity=1m}}}}};
  var brain=new OperationSequenceBrain(("get_order",new{id=ids.Order}),("prepare_operations",new{steps}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备发货");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);
  var p=Assert.Single(view.Proposals);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PreviewJson)!;
  var preview=JsonSerializer.Deserialize<AgentShipmentPreview>(plan.Steps.Single().Proposal.PreviewJson)!;
  Assert.Equal(item.SpecificationJson,Assert.Single(preview.Lines).SpecificationJson);
  Assert.NotEqual("{}",item.SpecificationJson);
  var feedback=JsonSerializer.Deserialize<JsonElement>(brain.Feedback).GetProperty("content").GetString()!;
  Assert.Equal(JsonValueKind.Null,JsonSerializer.Deserialize<JsonElement>(feedback).GetProperty("afterSteps").ValueKind);
 });

 [PostgreSqlFact]public Task Preview_actions_follow_shared_document_visibility()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);
  var peer=await GroupUser(f,"flow-reader",[new("order.view",DataScope.All)]);
  await f.Db.RunAsync(async db=>{
   var executor=await db.ActorAsync(f.User);var viewer=await db.ActorAsync(peer.Id);
   Assert.NotNull((await BusinessDocumentResult.ReadAsync(db,executor,"order",ids.Order,[executor])).BusinessState);
   Assert.Null((await BusinessDocumentResult.ReadAsync(db,executor,"order",ids.Order,[executor,viewer])).BusinessState);
   Assert.Null((await BusinessDocumentResult.ReadAsync(db,executor,"shipment",ids.Shipment,[executor,viewer])).BusinessState);
   return true;
  });
 });
 [PostgreSqlFact]public Task Preview_actions_support_append_then_review_without_loading_another_document()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);
  var ids=await QueryDocumentsFixture(f);
  var order=await new SalesService(new FixedUser(f.User),f.Db).OrderAsync(ids.Order);
  var create=new{key="ship",tool="prepare_shipment",arguments=new{orderId=order.Id,date=BusinessDate.Today,lines=new[]{new{orderItemId=order.Lines[0].Id,quantity=1m}}}};
  Guid proposalId=default;string? hash=null;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("get_order",new{id=order.Id})),
   _=>Task.FromResult(RepairCall("prepare_operations",new{steps=new[]{create}})),
   messages=>{
    var r=RepairReceipt(messages);Assert.False(r.GetProperty("businessSaved").GetBoolean());
    var draft=r.GetProperty("afterSteps").GetProperty("ship");
    Assert.Equal("draft",draft.GetProperty("businessStatus").GetString());
    var action=Assert.Single(draft.GetProperty("availableActions").EnumerateArray(),x=>x.GetProperty("code").GetString()=="post");
    proposalId=r.GetProperty("outcome").GetProperty("proposalId").GetGuid();hash=r.GetProperty("proposalHash").GetString();
    var post=new{key="post",tool="prepare_business_action",arguments=new{kind="shipment",id=new Dictionary<string,string>{{"$ref","ship.id"}},action=action.GetProperty("code"),transition=action.GetProperty("key"),date=BusinessDate.Today}};
    return Task.FromResult(RepairCall("prepare_operations",new{appendTo=proposalId,expectedHash=hash,steps=new[]{post}}));
   },
   messages=>{
    var r=RepairReceipt(messages);Assert.Equal("appended",r.GetProperty("proposalChange").GetString());
    var posted=r.GetProperty("afterSteps").GetProperty("post");
    Assert.Equal("posted",posted.GetProperty("businessStatus").GetString());
    Assert.Contains(posted.GetProperty("availableActions").EnumerateArray(),a=>a.GetProperty("code").GetString()=="receive");
    Assert.Equal(proposalId,r.GetProperty("outcome").GetProperty("proposalId").GetGuid());
    Assert.NotEqual(hash,r.GetProperty("proposalHash").GetString());
    return Task.FromResult(RepairCall("commit_proposal",new{proposalId,expectedHash=r.GetProperty("proposalHash"),requireConfirmation=true}));
   });
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();
  await agent.SendAsync(chat,Guid.NewGuid(),"准备发货，先给我看提案");
  var view=await agent.GetAsync(chat);var turn=Assert.Single(view.Turns);Assert.True(turn.State=="ready",turn.Error);
  var p=Assert.Single(view.Proposals);Assert.True(p.HasConfirmationCard());Assert.Equal(proposalId,p.Id);
  Assert.DoesNotContain("afterSteps",p.PreviewJson);Assert.DoesNotContain("afterSteps",p.PayloadJson);
  var target=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PreviewJson)!.Steps.First().ResultId;
  var ships=new ShipmentService(new FixedUser(f.User),f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>ships.GetAsync(target));
  await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal("posted",(await ships.GetAsync(target)).Status);
 });
}
