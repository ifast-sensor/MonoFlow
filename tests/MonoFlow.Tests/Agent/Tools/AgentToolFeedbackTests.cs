using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Commercial_sku_feedback_returns_all_bad_rows_and_keeps_combination_dependencies_atomic()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var checkedFeedback=false;
  var lines=Enumerable.Range(0,5).Select(i=>new{skuCode=i==3?"MISSING-A":i==4?"MISSING-B":sku.Code,quantity=1,unitPrice=(decimal?)null,grossUnitPrice=113m,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}).ToArray();
  var steps=new object[]{new{key="customer",tool="prepare_customer",arguments=(object)new{code="SKU-ROLLBACK-C",name="尚未保存的组合客户"}},new{key="order",tool="prepare_order",arguments=(object)new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,terms="",discountReason="按合同约定",negotiatedGross=(decimal?)null,lines}}};
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("get_product",new{id=f.Product,sections=new[]{"specifications"}})),
   _=>Task.FromResult(RepairCall("prepare_operations",new{steps})),
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("reference_not_in_results",receipt.GetProperty("code").GetString());
    var errors=receipt.GetProperty("errors").EnumerateArray().ToArray();Assert.Equal(new[]{"$.steps[1].arguments.lines[3].skuCode","$.steps[1].arguments.lines[4].skuCode"},errors.Select(e=>e.GetProperty("path").GetString()));
    Assert.Contains("不代表目录里不存在",errors[0].GetProperty("expected").GetString());Assert.Contains("SKU code",errors[0].GetProperty("expected").GetString());Assert.Equal("sku",errors[0].GetProperty("context").GetProperty("referenceType").GetString());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());checkedFeedback=true;return Task.FromResult(Final("两行规格需核对，尚未保存。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"按附件准备客户和订单");var view=await agent.GetAsync(chat);Assert.True(checkedFeedback,JsonSerializer.Serialize(view.Turns.Select(t=>t.Error)));Assert.Empty(view.Proposals);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code='SKU-ROLLBACK-C'"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Tool_field_feedback_collects_independent_nested_errors_before_business_execution()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var checkedFeedback=false;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("prepare_product_specifications",new{id=f.Product,unknown=true,specifications=new object[]{new{code="INVALID",surprise=true},new{id=(Guid?)null,name="INVALID",extra=true}}})),
   messages=>{
    var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());
    var errors=receipt.GetProperty("errors").EnumerateArray().ToArray();Assert.Equal(new[]{"$.unknown","$.specifications[0].surprise","$.specifications[1].extra"},errors.Select(e=>e.GetProperty("path").GetString()));
    Assert.Equal("id",Assert.Single(errors[1].GetProperty("missingRequiredFields").EnumerateArray()).GetString());Assert.False(receipt.GetProperty("errorsTruncated").GetBoolean());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());checkedFeedback=true;
    return Task.FromResult(Final("参数需要核对，尚未准备修改。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备规格修改");
  Assert.True(checkedFeedback);var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
 });

 [PostgreSqlFact]public Task Sku_batch_feedback_identifies_the_bad_row_without_preparing_partial_changes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var missing=Guid.NewGuid();var checkedFeedback=false;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("get_product",new{id=f.Product,sections=new[]{"specifications"}})),
   _=>Task.FromResult(RepairCall("prepare_product_specifications",new{id=f.Product,specifications=new[]{new{id=sku.Id,name="尚未保存"},new{id=missing,name="错误规格"}}})),
   messages=>{
    var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.specifications[1].id",receipt.GetProperty("path").GetString());Assert.Equal("reference_not_in_results",receipt.GetProperty("code").GetString());
    Assert.Equal(missing,receipt.GetProperty("context").GetProperty("rejectedId").GetGuid());Assert.Equal(f.Product,receipt.GetProperty("context").GetProperty("productId").GetGuid());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());checkedFeedback=true;
    return Task.FromResult(Final("需要核对规格。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对两项规格");var view=await agent.GetAsync(chat);
  Assert.True(checkedFeedback);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);Assert.Equal(sku.Name,Assert.Single(await f.Workspace.SpecificationsAsync(f.Product)).Name);
 });

 [PostgreSqlFact]public Task Operation_step_feedback_keeps_omitted_optional_fields()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var checkedFeedback=false;
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("prepare_operations",new{tool="prepare_customer",steps=new[]{new{key="customer",arguments=new{code="CHECK-C",name="校验客户"},unknown=true}}})),
   messages=>{
    var receipt=RepairReceipt(messages);Assert.Equal("$.steps[0].unknown",receipt.GetProperty("path").GetString());
    Assert.Equal(new[]{"key","arguments","tool","dependsOn"},receipt.GetProperty("context").GetProperty("allowedFields").EnumerateArray().Select(p=>p.GetString()));checkedFeedback=true;return Task.FromResult(Final("参数需要核对。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备客户资料");Assert.True(checkedFeedback);Assert.Empty((await agent.GetAsync(chat)).Proposals);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE code='CHECK-C'"));
 });

 [PostgreSqlFact]public Task Product_search_feedback_keeps_optional_page_and_rejects_unknown_filters()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true}){
   var checkedResult=false;
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("search_products",new{search="AGENT-P",includeTotal=true,limit=10,status="active",updatedByMe=true,updatedFrom="2026-10-26"})),
    messages=>{
     var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.includeTotal",receipt.GetProperty("path").GetString());
     Assert.Equal(new[]{"search","page","view"},receipt.GetProperty("context").GetProperty("allowedFields").EnumerateArray().Select(p=>p.GetString()));
     Assert.Equal(new[]{"search"},receipt.GetProperty("context").GetProperty("requiredFields").EnumerateArray().Select(p=>p.GetString()));
     Assert.Empty(receipt.GetProperty("missingRequiredFields").EnumerateArray());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());Assert.False(receipt.TryGetProperty("items",out _));
     return Task.FromResult(RepairCall("search_products",new{search="AGENT-P",page=1}));
    },
    messages=>{Assert.Equal(f.Product,Assert.Single(RepairReceipt(messages).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());return Task.FromResult(RepairCall("search_products",new{search="AGENT-P"}));},
    messages=>{Assert.Equal(f.Product,Assert.Single(RepairReceipt(messages).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());checkedResult=true;return Task.FromResult(Final("已核对型号。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"参数核对",[])):await agent.CreateAsync();
   await agent.SendAsync(chat,Guid.NewGuid(),"查询 AGENT-P");var view=await agent.GetAsync(chat);Assert.True(checkedResult,$"group={group}: {view.Turns.Single().Error}\n{brain.Feedback}");Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);
   Assert.Equal(new[]{"invalid_arguments","completed","completed"},view.Events.Where(e=>e.Kind=="tool_completed"&&e.Tool=="search_products").Select(e=>e.Status));
  }
 });

 [PostgreSqlFact]public Task Missing_product_feedback_identifies_batch_position_without_substituting_sku_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,[new(){ProductId=product.Id,Code="ADDITIONAL-SKU",Name="附加规格",Prices=[new(){UnitPrice=80}]}]);
  var sku=(await f.Workspace.SpecificationsAsync(f.Product)).Single(s=>s.Code=="ADDITIONAL-SKU");Assert.NotEqual(f.Product,sku.Id);
  foreach(var group in new[]{false,true}){
   var checkedResult=false;var missing=Guid.NewGuid();
   void Missing(JsonElement receipt,string path,Guid id){
    Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("product_not_found",receipt.GetProperty("code").GetString());Assert.Equal(path,receipt.GetProperty("path").GetString());
    Assert.Equal(id,receipt.GetProperty("context").GetProperty("rejectedId").GetGuid());Assert.Equal("product",receipt.GetProperty("context").GetProperty("referenceType").GetString());
    Assert.False(receipt.GetProperty("businessSaved").GetBoolean());Assert.False(receipt.TryGetProperty("items",out _));Assert.False(receipt.TryGetProperty("product",out _));
   }
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("get_products",new{ids=new[]{f.Product,sku.Id}})),
    messages=>{Missing(RepairReceipt(messages),"$.ids[1]",sku.Id);return Task.FromResult(RepairCall("get_product",new{id=missing}));},
    messages=>{Missing(RepairReceipt(messages),"$.id",missing);return Task.FromResult(RepairCall("get_products",new{ids=new[]{f.Product},sections=new[]{"specifications"}}));},
    messages=>{var item=Assert.Single(RepairReceipt(messages).GetProperty("items").EnumerateArray());Assert.Equal(f.Product,item.GetProperty("product").GetProperty("id").GetGuid());Assert.Contains(item.GetProperty("specifications").EnumerateArray(),s=>s.GetProperty("id").GetGuid()==sku.Id);checkedResult=true;return Task.FromResult(Final("已核对型号与规格。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=group?await agent.CreateGroupAsync(new(Guid.NewGuid(),"型号核对",[])):await agent.CreateAsync();
   await agent.SendAsync(chat,Guid.NewGuid(),"核对型号详情");var view=await agent.GetAsync(chat);Assert.True(checkedResult,$"group={group}: {view.Turns.Single().Error}\n{brain.Feedback}");Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);
   var failures=view.Events.Where(e=>e.Kind=="tool_completed"&&e.Status=="product_not_found").ToArray();Assert.Equal(2,failures.Length);
   Assert.DoesNotContain(view.Events,e=>e.Kind=="sources"&&failures.Any(failed=>failed.CallIndex==e.CallIndex));
  }
 });

 [PostgreSqlFact]public Task Automation_browsing_accepts_omitted_filter_but_rejects_empty_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var runs in new[]{false,true}){
   JsonElement omitted=default;var checkedFeedback=false;
   var schema=AgentService.AvailableTools(await f.Workspace.MeAsync()).Single(t=>t.Name=="list_automation_tasks").Schema;
   Assert.DoesNotContain("taskId",schema.GetProperty("required").EnumerateArray().Select(p=>p.GetString()));
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("list_automation_tasks",new{page=1,runs})),
    messages=>{omitted=RepairReceipt(messages);Assert.False(omitted.TryGetProperty("status",out _));return Task.FromResult(RepairCall("list_automation_tasks",new{page=1,runs,taskId=(Guid?)null}));},
    messages=>{Assert.Equal(omitted.GetRawText(),RepairReceipt(messages).GetRawText());return Task.FromResult(RepairCall("list_automation_tasks",new{page=1,runs,taskId=""}));},
    messages=>{var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.taskId",receipt.GetProperty("path").GetString());Assert.False(receipt.TryGetProperty("items",out _));checkedFeedback=true;return Task.FromResult(Final("已核对任务筛选参数。"));});
   var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查看我的自动化任务");
   Assert.Equal("ready",Assert.Single((await agent.GetAsync(chat)).Turns).State);Assert.True(checkedFeedback);
  }
 });

 [PostgreSqlFact]public Task Knowledge_browsing_accepts_omitted_filter_but_rejects_empty_or_unqueried_ids()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);JsonElement omitted=default;var checkedFeedback=false;
  var schema=AgentService.AvailableTools(await f.Workspace.MeAsync()).Single(t=>t.Name=="list_knowledge_documents").Schema;
  Assert.DoesNotContain("productId",schema.GetProperty("required").EnumerateArray().Select(p=>p.GetString()));
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_knowledge_documents",new{search="",page=1})),
   messages=>{omitted=RepairReceipt(messages);Assert.False(omitted.TryGetProperty("status",out _));return Task.FromResult(RepairCall("list_knowledge_documents",new{search="",page=1,productId=(Guid?)null}));},
   messages=>{Assert.Equal(omitted.GetRawText(),RepairReceipt(messages).GetRawText());return Task.FromResult(RepairCall("list_knowledge_documents",new{search="",page=1,productId=""}));},
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.Equal("$.productId",receipt.GetProperty("path").GetString());Assert.False(receipt.TryGetProperty("items",out _));return Task.FromResult(RepairCall("list_knowledge_documents",new{search="",page=1,productId=f.Product}));},
   messages=>{var receipt=RepairReceipt(messages);Assert.Equal("blocked",receipt.GetProperty("status").GetString());Assert.False(receipt.TryGetProperty("items",out _));checkedFeedback=true;return Task.FromResult(Final("已核对资料筛选参数。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查看可见资料");
  var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.True(checkedFeedback);Assert.Empty(view.Proposals);
 });

 [PostgreSqlFact]public Task Activity_argument_feedback_and_receipt_allow_native_confirmation_without_early_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var requestApproval in new[]{false,true}){
   var checkedFeedback=false;var checkedPrepared=false;
   var brain=new CallbackRepairBrain(
    _=>Task.FromResult(RepairCall("search_tools",new{query="search_customers prepare_customer_activity",limit=2})),
    _=>Task.FromResult(RepairCall("search_customers",new{search="AGENT-C"})),
    _=>Task.FromResult(RepairCall("prepare_customer_activity",new{customerId=f.Customer,type="phone",date=BusinessDate.Today,contactName="张工",subject="仪器参数",description="客户想了解仪器参数",followUpDate=BusinessDate.Today.AddDays(1)})),
    async messages=>{
     var receipt=RepairReceipt(messages);Assert.Equal("invalid_arguments",receipt.GetProperty("status").GetString());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());
     var allowed=receipt.GetProperty("context").GetProperty("allowedFields").EnumerateArray().Select(p=>p.GetString()).ToArray();
     foreach(var field in new[]{"occurredOn","channel","title","body","followUpOn"})Assert.Contains(field,allowed);
     Assert.DoesNotContain("type",allowed);Assert.Contains("body",receipt.GetProperty("missingRequiredFields").EnumerateArray().Select(p=>p.GetString()));
     Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));checkedFeedback=true;
     return RepairCall("prepare_customer_activity",new{customerId=f.Customer,occurredOn=BusinessDate.Today,channel="phone",contactName="张工",title="仪器参数",body="客户想了解仪器参数",nextStep="发送资料",followUpOn=BusinessDate.Today.AddDays(1)});
    },
    async messages=>{
     var receipt=RepairReceipt(messages);var outcome=receipt.GetProperty("outcome");Assert.Equal("prepared",receipt.GetProperty("status").GetString());Assert.False(outcome.GetProperty("approvalRequested").GetBoolean());Assert.False(outcome.GetProperty("businessSaved").GetBoolean());Assert.Contains("requireConfirmation=true",receipt.GetProperty("guidance").GetString());
     Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));checkedPrepared=true;
     return requestApproval?RepairCall("commit_proposal",new{proposalId=outcome.GetProperty("proposalId"),expectedHash=receipt.GetProperty("proposalHash"),requireConfirmation=true,confirmationReason="请核对沟通内容与约定日期"}):Final("记录内容已准备，暂不请求确认。");
    });
   // No fixture approval wrapper: MAF must bind only the model's explicit commit_proposal call.
   var agent=new AgentService(new FixedUser(f.User),f.Db,brain);var chat=await agent.CreateAsync();await agent.SetConfirmationModeAsync(chat,"automatic");
   await agent.SendAsync(chat,Guid.NewGuid(),"准备客户沟通记录让我确认，不直接保存");var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);
   Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.True(checkedFeedback);Assert.True(checkedPrepared);Assert.Equal("pending",proposal.State);Assert.Equal(requestApproval,proposal.ApprovalReady);
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));
   if(requestApproval){await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customer_activities"));}
   else await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,proposal.Hash));
  }
 });
}
