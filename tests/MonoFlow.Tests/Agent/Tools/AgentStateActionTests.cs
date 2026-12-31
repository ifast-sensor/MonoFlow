using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task<JsonElement> StateCommitReceipt(Fixture f,Guid chat,Guid proposal,bool replay=false)=>await f.Db.RunAsync(async db=>{
  var actor=await db.ActorAsync(f.User);var p=(await db.AgentProposalsAsync(actor,chat)).Single(p=>p.Id==proposal);
  var method=typeof(AgentService).GetMethod("BuildCommitReceipt",System.Reflection.BindingFlags.Static|System.Reflection.BindingFlags.NonPublic)!;
  var json=await (Task<string>)method.Invoke(null,[db,actor,p,replay])!;return JsonSerializer.Deserialize<JsonElement>(json);
 });
 [PostgreSqlFact]public Task Contract_state_error_exposes_order_status_and_authorized_actions()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,DeliveryDate=BusinessDate.Today}]};
  await new SalesService(new FixedUser(f.User),f.Db).SaveDirectOrderAsync(order,Guid.NewGuid());
  await new SalesService(new FixedUser(f.User),f.Db).EndOrderAsync(new(order.Id,1,Guid.NewGuid(),"取消订单"),"cancel");
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>new ContractService(new FixedUser(f.User),f.Db).SaveAsync(new(){OrderId=order.Id,Title="状态检查"},Guid.NewGuid()));
  Assert.Equal("state_conflict",error.Code);var context=JsonSerializer.SerializeToElement(error.Data["businessContext"],AgentService.ContextJson);
  Assert.Equal("cancelled",context.GetProperty("current").GetProperty("businessStatus").GetString());Assert.Equal(new[]{"draft","confirmed"},context.GetProperty("requiredStatuses").EnumerateArray().Select(v=>v.GetString()).ToArray());Assert.True(context.GetProperty("current").TryGetProperty("availableActions",out _));
 });
 [PostgreSqlFact]public Task State_action_is_disabled_by_default_and_confirmation_is_idempotent()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);var model=new ActionBrain{Kind="quotation",Action="issue"};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"发布报价");Assert.DoesNotContain("prepare_business_action",model.LastTools);Assert.Empty((await agent.GetAsync(chat)).Proposals);
  await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);policy.EnableStateActions=true;await db.SaveAgentPolicyAsync(actor,policy);return true;});
  chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"发布报价");var view=await agent.GetAsync(chat);var p=Assert.Single(view.Proposals);Assert.Equal("action",p.Operation);Assert.Equal("draft",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM quotation_versions WHERE quotation_id=@id",new{id=ids.Quote}));Assert.Equal(ids.Quote,await agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal(ids.Quote,await agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal("issued",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM quotation_versions WHERE quotation_id=@id",new{id=ids.Quote}));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='quotation.issue'"));
 });
 [PostgreSqlFact]public Task Business_action_prepares_with_only_kind_id_and_action()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);policy.EnableStateActions=true;await db.SaveAgentPolicyAsync(actor,policy);return true;});
  var model=new ActionBrain{Kind="quotation",Action="issue",Minimal=true};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"发布报价");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("action",proposal.Operation);Assert.Equal(ids.Quote,await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));Assert.Equal("issued",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM quotation_versions WHERE quotation_id=@id",new{id=ids.Quote}));
 });
 [PostgreSqlFact]public Task State_action_post_does_not_reserve_and_old_versions_cannot_commit()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);policy.EnableStateActions=true;await db.SaveAgentPolicyAsync(actor,policy);return true;});
  var model=new ActionBrain{Kind="shipment",Action="post"};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"发货四台");var prepared=await agent.GetAsync(chat);Assert.True(prepared.Proposals.Count==1,string.Join(";",prepared.Turns.Select(t=>t.Error))+" | "+model.LastResult);var p=Assert.Single(prepared.Proposals);var sales=new SalesService(new FixedUser(f.User),f.Db);Assert.Equal(0,(await sales.OrderAsync(ids.Order)).Lines[0].ShippedQuantity);await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(4,(await sales.OrderAsync(ids.Order)).Lines[0].ShippedQuantity);
  model.Kind="contract";model.Action="approve";chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"批准合同");prepared=await agent.GetAsync(chat);Assert.True(prepared.Proposals.Count==1,string.Join(";",prepared.Turns.Select(t=>t.Error))+" | "+model.LastResult);p=Assert.Single(prepared.Proposals);await f.Sql.ExecuteAsync("UPDATE contracts SET version=version+1 WHERE id=@id",new{id=ids.Contract});await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal("draft",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM contract_versions WHERE contract_id=@id",new{id=ids.Contract}));
 });
 [PostgreSqlFact]public Task Shipment_post_preview_keeps_each_line_specification()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var ids=await QueryDocumentsFixture(f);await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);policy.EnableStateActions=true;await db.SaveAgentPolicyAsync(actor,policy);return true;});
  var shipment=await new ShipmentService(new FixedUser(f.User),f.Db).GetAsync(ids.Shipment);
  var model=new ActionBrain{Kind="shipment",Action="post"};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"确认实际发货");
  var p=Assert.Single((await agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<AgentActionPreview>(p.PreviewJson)!;
  Assert.Equal(shipment.Lines.Select(l=>l.SpecificationJson),preview.Quantities.Select(l=>l.SpecificationJson));
  Assert.All(preview.Quantities,l=>Assert.NotEqual("{}",l.SpecificationJson));
 });
 [PostgreSqlFact]public Task State_action_uses_configured_reviews_and_the_same_available_actions_as_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var flows=new DocumentFlowService(new FixedUser(f.User),f.Db);var draft=await flows.GetDraftAsync("quotation");
  var role=await f.Sql.ExecuteScalarAsync<Guid>("SELECT ur.role_id FROM user_roles ur JOIN role_grants g ON g.role_id=ur.role_id AND g.company_id=ur.company_id WHERE ur.user_id=@id AND g.permission='document.flow.act' LIMIT 1",new{id=f.User});
  draft.Stages.Insert(1,new(){Key="review",Label="商务审核",Status="draft"});draft.Transitions.Single(t=>t.Action=="issue").From="review";draft.Transitions.Add(new(){Key="submit",From="draft",To="review",Action="advance",Label="提交商务审核",RoleId=role});await flows.PublishAsync(draft,Guid.NewGuid());
  var ids=await QueryDocumentsFixture(f);await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var policy=await db.AgentPolicyAsync(actor.CompanyId);policy.EnableStateActions=true;await db.SaveAgentPolicyAsync(actor,policy);return true;});
  var model=new ActionBrain{Kind="quotation",Action="advance",Transition="submit"};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"提交商务审核");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
  var preview=JsonSerializer.Deserialize<AgentActionPreview>(proposal.PreviewJson)!;Assert.Equal("提交商务审核",preview.ActionLabel);Assert.Equal("商务审核",preview.ToStage);
  Assert.Contains("submit",model.LastDetail);Assert.DoesNotContain("issue_draft",model.LastDetail);Assert.Equal("draft",(await flows.GetForDocumentAsync(new("quotation",ids.Quote))).Instance.Stage);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal("review",(await flows.GetForDocumentAsync(new("quotation",ids.Quote))).Instance.Stage);
  var receipt=await StateCommitReceipt(f,chat,proposal.Id);var result=receipt.GetProperty("results")[0];var state=result.GetProperty("businessState");
  Assert.Equal("confirmed",result.GetProperty("operationState").GetString());Assert.Equal("draft",state.GetProperty("businessStatus").GetString());Assert.Equal("商务审核",state.GetProperty("workflow").GetProperty("currentStage").GetString());Assert.Contains(state.GetProperty("availableActions").EnumerateArray(),a=>a.GetProperty("code").GetString()=="issue");
  Assert.Equal(result.GetProperty("version").GetInt64(),state.GetProperty("version").GetInt64());
  var replay=await StateCommitReceipt(f,chat,proposal.Id,true);Assert.False(replay.GetProperty("results")[0].TryGetProperty("businessState",out _));
  Assert.Equal("draft",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM quotation_versions WHERE quotation_id=@id",new{id=ids.Quote}));Assert.Contains(await flows.GetAvailableActionsAsync(new("quotation",ids.Quote)),x=>x.Code=="issue");
 });
 [Theory]
 [InlineData("order.close")][InlineData("order.cancel")][InlineData("order.terminate")][InlineData("order.reopen")][InlineData("order.replace")][InlineData("contract.terminate")][InlineData("shipment.return")][InlineData("shipment.correct")][InlineData("quotation.write")]
 public void Each_independent_action_permission_exposes_the_shared_prepare_tool(string permission)
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"独立办理人",true,[new(permission,DataScope.All)]);
  Assert.Contains(AgentService.AvailableTools(actor,true),t=>t.Name=="prepare_business_action");Assert.DoesNotContain(AgentService.AvailableTools(actor,false),t=>t.Name=="prepare_business_action");
 }
 sealed class ActionBrain:IAgentModel
 {
  public string LastResult="",LastDetail="";public string? Transition;public string Kind="quotation",Action="issue";public string[] LastTools=[];public bool Minimal;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   LastTools=tools.Select(t=>t.Name).ToArray();var ms=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(ms,m=>m.GetProperty("role").GetString()=="user");var results=ms.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>m.GetProperty("content").GetString()!).ToArray();LastResult=results.LastOrDefault()??"";AgentModelReply Call(string name,object args)=>new("",new("action-"+results.Length,name,JsonSerializer.Serialize(args)));
   if(results.Length==0)return Task.FromResult(Call("search_"+Kind+"s",new{search="",page=1}));var id=JsonDocument.Parse(results[0]).RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();if(results.Length==1)return Task.FromResult(Call("get_"+Kind,new{id}));if(results.Length==2){LastDetail=results[1];var detail=JsonDocument.Parse(results[1]).RootElement.GetProperty("detail");return Task.FromResult(Call("prepare_business_action",Minimal?(object)new{kind=Kind,id,action=Action}:new{kind=Kind,id,action=Action,transition=Transition,note="已核对",date=Kind=="shipment"?BusinessDate.Today.ToString("yyyy-MM-dd"):null,fileId=(string?)null}));}return Task.FromResult(new AgentModelReply("已准备，等待确认。"));
  }
 }
}
