using System.Reflection;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // 防止新增工具已注册但数据库提案白名单漏项，直到实际调用才报通用错误。
 [PostgreSqlFact]public Task Every_registered_proposal_operation_is_accepted_by_database_constraints()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var catalog=(System.Collections.IDictionary)typeof(AgentService).GetField("ProposalHandlers",BindingFlags.Static|BindingFlags.NonPublic)!.GetValue(null)!;
  var checks=(await f.Sql.QueryAsync<string>("SELECT pg_get_expr(conbin,conrelid) FROM pg_constraint WHERE conrelid='agent_proposals'::regclass AND conname IN ('agent_proposals_kind_check','agent_proposals_operation_check')")).ToArray();Assert.Equal(2,checks.Length);
  foreach(var (kind,operation) in catalog.Keys.Cast<(string,string)>())foreach(var check in checks)
   Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT ("+check+") FROM (SELECT @kind::text AS kind,@operation::text AS operation) p",new{kind,operation}),kind+"/"+operation);
 });
 [PostgreSqlFact]public Task Outgoing_provider_schema_and_round_facts_follow_dynamic_loading()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var model=new DefinitionBoundaryModel();var agent=new AgentService(new FixedUser(f.User),f.Db,model);var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对客户和单据工具定义");Assert.Equal(3,model.Calls);Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);
 });
 sealed class DefinitionBoundaryModel:IAgentModel
 {
  public int Calls;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Calls++;var system=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Where(m=>m.GetProperty("role").GetString()=="system").Select(m=>m.GetProperty("content").GetString()!).ToArray();
   var facts=JsonSerializer.Deserialize<JsonElement>(system.Single(t=>t.StartsWith("[本轮运行时事实]" )).Split('\n',2)[1]);
   Assert.True(facts.TryGetProperty("turnStartedAt",out _));Assert.False(facts.TryGetProperty("serverNowUtc",out _));Assert.False(facts.TryGetProperty("currentModelIteration",out _));
   Assert.Contains("第"+Calls+"轮",system.Single(t=>t.StartsWith("[本轮工具轮次]")));
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   if(Calls==1)return Task.FromResult(Call("search_tools",new{query="prepare_order prepare_contract search_customers",limit=10}));
   var order=Assert.Single(tools,t=>t.Name=="prepare_order");Assert.True(order.Schema.GetProperty("properties").GetProperty("lines").GetProperty("items").GetProperty("properties").TryGetProperty("grossUnitPrice",out _));
   Assert.True(Assert.Single(tools,t=>t.Name=="prepare_contract").Schema.GetProperty("properties").TryGetProperty("signingPartyId",out _));
   if(Calls==2)return Task.FromResult(Call("search_customers",new{search="AGENT-C",match="exact"}));
   var last=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool");var result=JsonSerializer.Deserialize<JsonElement>(last.GetProperty("content").GetString()!);Assert.Equal("exact",result.GetProperty("mode").GetString());Assert.Equal("AGENT-C",result.GetProperty("items")[0].GetProperty("code").GetString());return Task.FromResult(new AgentModelReply("已核对。"));
  }
 }
 [PostgreSqlFact]public Task Saved_customer_can_be_used_without_requery_in_same_and_next_turn()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single();
  var model=new SavedCustomerModel(sku.Code);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model,continueAfterCommit:true));
  var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");await agent.SendAsync(chat,Guid.NewGuid(),"创建客户并按约定含税价录入订单");
  Assert.True(1==await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"),JsonSerializer.Serialize(await agent.GetAsync(chat))+"\n"+model.Last);
  Assert.Equal(10450m,await f.Sql.ExecuteScalarAsync<decimal>("SELECT gross FROM orders"));
  Assert.NotNull(model.Commit);Assert.Equal("CONTINUE-C",model.Commit!.Value.GetProperty("results")[0].GetProperty("output").GetProperty("code").GetString());
  var next=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_order",SavedCustomerModel.Order(sku.Code)))));
  await next.SendAsync(chat,Guid.NewGuid(),"再按刚才客户和规格录入一单");
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 sealed class SavedCustomerModel(string sku):IAgentModel
 {
  int step;public JsonElement? Commit;public string Last="";
  public static object Order(string sku)=>new{customerCode="CONTINUE-C",date=BusinessDate.Today,terms="",discountReason="合同约定含税95元",negotiatedGross=(decimal?)null,lines=new[]{new{skuCode=sku,quantity=110,unitPrice=(decimal?)null,grossUnitPrice=95m,discountPercent=0,taxRate=13}}};
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   JsonElement Receipt(){var last=messages.Select(m=>JsonSerializer.SerializeToElement(m)).Last(m=>m.GetProperty("role").GetString()=="tool");return JsonSerializer.Deserialize<JsonElement>(last.GetProperty("content").GetString()!);}
   Last=JsonSerializer.Serialize(messages.TakeLast(2));
   var reply=step++ switch{
    0=>Call("search_sales_skus",new{search="",code=sku,page=1}),
    1=>Call("prepare_customer",new{code="CONTINUE-C",name="接续测试客户"}),
    2=>Call("commit_proposal",new{proposalId=Receipt().GetProperty("outcome").GetProperty("proposalId"),expectedHash=Receipt().GetProperty("proposalHash"),requireConfirmation=false}),
    3=>Continue(),_=>new AgentModelReply("已完成。")};return Task.FromResult(reply);
   AgentModelReply Continue(){Commit=Receipt();return Call("prepare_order",Order(sku));}
  }
 }
 [PostgreSqlFact]public Task Group_comment_needs_writer_permission_only_for_executor_and_keeps_author_check()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var order=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13}]};
  await new SalesService(new FixedUser(f.User),f.Db).SaveDirectOrderAsync(order,Guid.NewGuid());
  var peer=await GroupUser(f,"comment-reader",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All)]);await peer.Agent.SetPreferenceAsync("direct");
  var brain=new OperationSequenceBrain(("search_orders",new{search="AGENT-C",page=1}),("get_order",new{id=order.Id}),("prepare_document_comment",new{kind="order",id=order.Id,body="客户确认交期调整，原约定不变。"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"记录变更说明",[peer.Id]));await agent.SendAsync(chat,Guid.NewGuid(),"在订单记录变更说明",executorUserId:f.User);
  var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count>0,JsonSerializer.Serialize(view)+"\n"+brain.Feedback);var p=Assert.Single(view.Proposals);await agent.ConfirmAsync(chat,p.Id,p.Hash);
  var comments=new DocumentCommentService(new FixedUser(f.User),f.Db);var saved=Assert.Single(await comments.PageAsync(new("order",order.Id)));Assert.Equal("客户确认交期调整，原约定不变。",saved.Body);
  var readerBrain=new OperationSequenceBrain(("list_document_comments",new{kind="order",id=order.Id}));
  var readerAgent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(readerBrain));await readerAgent.SendAsync(chat,Guid.NewGuid(),"查看刚记录的变更说明",executorUserId:f.User);
  var envelope=JsonSerializer.Deserialize<JsonElement>(readerBrain.Feedback);var commentResult=JsonSerializer.Deserialize<JsonElement>(envelope.GetProperty("content").GetString()!);Assert.Equal(saved.Id,commentResult.GetProperty("items")[0].GetProperty("id").GetGuid());
  var unauthorized=new DocumentCommentService(new FixedUser(peer.Id),f.Db);
  var ex=await Assert.ThrowsAsync<RuleViolation>(()=>unauthorized.SaveAsync(new(new("order",order.Id),Guid.NewGuid(),0,Guid.NewGuid(),"越权记录")));Assert.Contains("评论权限",ex.Message);
  var writer=await GroupUser(f,"comment-writer",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("document.comment",DataScope.All)]);
  var otherWriter=new DocumentCommentService(new FixedUser(writer.Id),f.Db);var authorError=await Assert.ThrowsAsync<RuleViolation>(()=>otherWriter.SaveAsync(new(new("order",order.Id),saved.Id,saved.Version,Guid.NewGuid(),"修改他人评论")));Assert.Contains("本人评论",authorError.Message);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM work_items"));
 });
 [PostgreSqlFact]public Task Exact_customer_lookup_uses_tax_number_and_audience_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var customer=await f.Workspace.CustomerAsync(f.Customer);customer.TaxNo="91310000123456789X";await f.Workspace.SaveCustomerAsync(customer);
  var peer=await GroupUser(f,"customer-owner-only",[new("customer.view",DataScope.Owner)]);
  await f.Db.RunAsync(async db=>{var actor=await db.ActorAsync(f.User);var other=await db.ActorAsync(peer.Id);
   var exact=await db.CustomerPageAsync(actor,new(){Search=customer.TaxNo,ExactMatch=true,Status="active"});Assert.Equal(customer.Id,Assert.Single(exact.Items).Id);Assert.Equal("exact",exact.SearchMode);Assert.Equal("exact_match",exact.Items[0].MatchKind);
   var missing=await db.CustomerPageAsync(actor,new(){Search="小易测试",ExactMatch=true});Assert.Empty(missing.Items);
   var hidden=await db.CustomerPageAsync(actor,new(){Search=customer.Name,ExactMatch=true,BusinessSearch=BusinessSearchService.Context(null,[actor,other])});Assert.Empty(hidden.Items);Assert.Equal(0,hidden.Total);return true;});
 });
 [PostgreSqlFact]public Task Batch_receipts_preserve_step_outputs_and_attachment_target_on_replay()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var setup=await DocumentOperationsSetup(f);await setup.Agent.SendAsync(setup.Chat,Guid.NewGuid(),"新建订单和合同并关联原件");var p=Assert.Single((await setup.Agent.GetAsync(setup.Chat)).Proposals);await setup.Agent.ConfirmAsync(setup.Chat,p.Id,p.Hash);
  var first=await StateCommitReceipt(f,setup.Chat,p.Id);var replay=await StateCommitReceipt(f,setup.Chat,p.Id,true);
  var outputs=first.GetProperty("results").EnumerateArray().ToArray();Assert.Equal(4,outputs.Length);
  var order=outputs[0].GetProperty("output");Assert.NotEmpty(order.GetProperty("lines").EnumerateArray());
  var attachment=outputs.Single(x=>x.GetProperty("operation").GetString()=="attachment").GetProperty("output");
  Assert.NotEqual(attachment.GetProperty("id").GetGuid(),attachment.GetProperty("target").GetProperty("id").GetGuid());
  Assert.Equal(outputs[2].GetProperty("resultId").GetGuid(),attachment.GetProperty("target").GetProperty("id").GetGuid());
  Assert.True(replay.GetProperty("replayed").GetBoolean());Assert.Equal(first.GetProperty("results").GetRawText(),replay.GetProperty("results").GetRawText());
 });
}

public sealed class AgentDecisionPreviewTests
{
 [Fact]public void Oversized_review_never_exposes_a_partial_index_and_retains_the_original_readback()
 {
  var steps=Enumerable.Range(0,32).Select(i=>new{key="step"+i,tool="prepare_business_action",kind="shipment",operation="action",preview=new{note=new string('x',2000)}});
  var turn=Guid.NewGuid();var raw=JsonSerializer.Serialize(new{status="prepared",preview=new{steps},proposalHash=new string('A',64),outcome=new{proposalId=Guid.NewGuid()}});
  foreach(var maximum in new[]{3000,512}){
   raw=AgentToolResultProjection.Reduce(raw,maximum==3000?turn:null,7,maximum);
   Assert.InRange(raw.Length,1,maximum);
   var root=JsonSerializer.Deserialize<JsonElement>(raw);
   Assert.True(root.GetProperty("stepIndexOmitted").GetBoolean());Assert.False(root.TryGetProperty("steps",out _));
   Assert.Equal(32,root.GetProperty("stepCount").GetInt32());
   Assert.Equal(turn,root.GetProperty("readback").GetProperty("turnId").GetGuid());
   Assert.Contains("回读",root.GetProperty("guidance").GetString());
  }
 }
 [Fact]public void Long_shipment_review_keeps_all_steps_and_discloses_missing_receipt_even_after_retightening()
 {
  var id=Guid.NewGuid();var turn=Guid.NewGuid();
  var lines=Enumerable.Range(1,9).Select(i=>new{position=i,productCode="P"+i,quantity=i,unit="件",parameterSnapshot=new string('x',3000)});
  object[] steps=[
   new{key="ship",tool="prepare_shipment",kind="shipment",operation="create",preview=new{customerName="目标客户",orderNumber="SO-77",recipient="收货人",date="2026-11-23",lines}},
   new{key="post",tool="prepare_business_action",kind="shipment",operation="action",preview=new{action="post",date="2026-11-23"}},
   new{key="receive",tool="prepare_business_action",kind="shipment",operation="action",preview=new{action="receive",date="2026-11-24",note="签收人",fileId=(Guid?)null}}];
  var afterSteps=new{ship=new{availableActions=new[]{new{key="post_draft",code="post",requiredFields=new[]{"date"}}}}};
  var raw=JsonSerializer.Serialize(new{status="prepared",preview=new{steps},proposalHash="hash",activeProposal=true,requiresUserConfirmation=true,outcome=new{proposalId=id,approvalRequested=false},afterSteps});
  var reduced=AgentToolResultProjection.Reduce(raw,turn,47);
  var first=JsonSerializer.Deserialize<JsonElement>(reduced);
  Assert.Equal(9,first.GetProperty("steps")[0].GetProperty("decision").GetProperty("lines").GetArrayLength());
  Assert.DoesNotContain("parameterSnapshot",reduced);
  foreach(var text in new[]{reduced,AgentToolResultProjection.Reduce(reduced,null,null,1800)}){
   var r=JsonSerializer.Deserialize<JsonElement>(text);
   Assert.False(r.GetProperty("businessSaved").GetBoolean());Assert.False(r.GetProperty("decisionComplete").GetBoolean());
   Assert.Equal(id,r.GetProperty("outcome").GetProperty("proposalId").GetGuid());Assert.Equal("hash",r.GetProperty("proposalHash").GetString());
   Assert.Equal(47,r.GetProperty("readback").GetProperty("round").GetInt32());
   Assert.Equal("post",r.GetProperty("afterSteps").GetProperty("ship").GetProperty("availableActions")[0].GetProperty("code").GetString());
   var details=r.GetProperty("steps");Assert.Equal(3,details.GetArrayLength());
   Assert.Equal(9,details[0].GetProperty("decision").GetProperty("lineCount").GetInt32());
   Assert.Equal("receive",details[2].GetProperty("decision").GetProperty("action").GetString());
   Assert.Equal(JsonValueKind.Null,details[2].GetProperty("decision").GetProperty("fileId").ValueKind);
   var guidance=r.GetProperty("guidance").GetString();Assert.Contains("requireConfirmation=true",guidance);Assert.Contains("直接保存前",guidance);
  }
 }

 [Theory][InlineData(12000)][InlineData(3000)]public void Large_proposal_never_looks_like_complete_partial_steps(int maximum)
 {
  var steps=Enumerable.Range(0,9).Select(i=>new{key="s"+i,tool="prepare_order",kind="order",operation="create",preview=new{customerId=Guid.NewGuid(),gross=100+i,lines=Enumerable.Range(0,10).Select(j=>new{id=Guid.NewGuid(),description=new string('x',1000),gross=10})}});
  var raw=JsonSerializer.Serialize(new{status="prepared",preview=new{steps},proposalHash="hash",activeProposal=true,businessSaved=false});var turn=Guid.NewGuid();
  var reduced=AgentToolResultProjection.Reduce(raw,turn,5,maximum);Assert.True(reduced.Length<=maximum);using var json=JsonDocument.Parse(reduced);var root=json.RootElement;
  Assert.True(root.GetProperty("activeProposal").GetBoolean());Assert.Equal("hash",root.GetProperty("proposalHash").GetString());Assert.False(root.GetProperty("decisionComplete").GetBoolean());Assert.Equal(9,root.GetProperty("stepCount").GetInt32());Assert.Equal(9,root.GetProperty("steps").GetArrayLength());Assert.Equal("s8",root.GetProperty("steps")[8].GetProperty("key").GetString());Assert.Equal(turn,root.GetProperty("readback").GetProperty("turnId").GetGuid());
 }
}
