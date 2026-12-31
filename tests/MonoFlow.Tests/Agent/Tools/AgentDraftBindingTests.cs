using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Draft_tools_split_order_fields_and_bind_codes_to_exact_database_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var tools=AgentService.AvailableTools(await f.Workspace.MeAsync());
  var quote=tools.Single(t=>t.Name=="prepare_quotation").Schema;var order=tools.Single(t=>t.Name=="prepare_order").Schema;
  Assert.True(quote.GetProperty("properties").TryGetProperty("validUntil",out _));Assert.False(order.GetProperty("properties").TryGetProperty("validUntil",out _));Assert.DoesNotContain("validUntil",order.GetProperty("required").EnumerateArray().Select(x=>x.GetString()));
  Assert.True(quote.GetProperty("properties").TryGetProperty("title",out _));Assert.True(order.GetProperty("properties").TryGetProperty("title",out _));Assert.DoesNotContain("title",quote.GetProperty("required").EnumerateArray().Select(x=>x.GetString()));
  var quoteUpdate=tools.Single(t=>t.Name=="prepare_quotation_update").Schema.GetProperty("properties").GetProperty("changes").GetProperty("properties");
  var orderUpdate=tools.Single(t=>t.Name=="prepare_order_update").Schema.GetProperty("properties").GetProperty("changes").GetProperty("properties");
  Assert.True(quoteUpdate.TryGetProperty("validUntil",out _));Assert.False(orderUpdate.TryGetProperty("validUntil",out _));Assert.True(quoteUpdate.TryGetProperty("title",out _));Assert.True(orderUpdate.TryGetProperty("title",out _));
  foreach(var kind in new[]{"quotation","order"})
  {
   f.Model.Kind=kind;var c=await f.Agent.CreateAsync();await f.Agent.SendAsync(c,Guid.NewGuid(),"准备草稿");var p=Assert.Single((await f.Agent.GetAsync(c)).Proposals);var draft=JsonDocument.Parse(p.PayloadJson).RootElement;
   Assert.Equal(f.Customer,draft.GetProperty("CustomerId").GetGuid());Assert.Equal(f.Product,Assert.Single(draft.GetProperty("Lines").EnumerateArray()).GetProperty("ProductId").GetGuid());
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from "+(kind=="quotation"?"quotations":"orders")));await f.Agent.ConfirmAsync(c,p.Id,p.Hash);
  }
 });
 [PostgreSqlFact]
 public Task Draft_codes_from_authorized_recent_receipts_can_be_reused_without_requery()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  foreach(var group in new[]{false,true})
  {
   var model=new DraftBindingModel(f.Model);var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=group?await service.CreateGroupAsync(new(Guid.NewGuid(),"历史编码边界",[])):await service.CreateAsync();
   await service.SendAsync(c,Guid.NewGuid(),"准备报价");var first=Assert.Single((await service.GetAsync(c)).Proposals);model.Replay=true;await service.SendAsync(c,Guid.NewGuid(),"沿用上次客户型号，不重新查询");var v=await service.GetAsync(c);
   Assert.Equal("ready",v.Turns.Last().State);Assert.Single(v.Proposals,p=>p.TurnId==v.Turns.Last().Id&&p.State=="pending");Assert.Equal(2,v.Proposals.Count);Assert.Equal(first.Hash,v.Proposals.Single(p=>p.Id==first.Id).Hash);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 public Task Draft_bindings_recheck_renamed_and_disabled_sources_before_preparing()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  foreach(var change in new[]{"customer-code","customer-active","product-code","product-active"})
  {
   var model=new DraftBindingModel(f.Model){StopOnRejection=true};model.BeforePrepare=async()=>
   {
    if(change.StartsWith("customer")){var x=await f.Workspace.CustomerAsync(f.Customer);if(change.EndsWith("code"))x.Code="RENAMED-C";else x.Active=false;await f.Workspace.SaveCustomerAsync(x);}
    else{var x=await f.Workspace.ProductAsync(f.Product);if(change.EndsWith("code"))x.Code="RENAMED-P";else x.Active=false;await f.Workspace.SaveProductAsync(x);}
   };
   var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await service.CreateAsync();await service.SendAsync(c,Guid.NewGuid(),"准备报价");var v=await service.GetAsync(c);AssertRejectedTurn(v,model.Rejection);
   var customer=await f.Workspace.CustomerAsync(f.Customer);customer.Code="AGENT-C";customer.Active=true;await f.Workspace.SaveCustomerAsync(customer);var product=await f.Workspace.ProductAsync(f.Product);product.Code="AGENT-P";product.Active=true;await f.Workspace.SaveProductAsync(product);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 public Task Draft_field_feedback_identifies_nested_failures_without_coercing_values()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  foreach(var fault in new[]{"array","date","number","missing-line","quote-date"})
  {
   var model=new DraftBindingModel(f.Model){Fault=fault};var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await service.CreateAsync();await service.SendAsync(c,Guid.NewGuid(),"准备报价");var v=await service.GetAsync(c);Assert.Equal("ready",v.Turns.Single().State);Assert.Single(v.Proposals);
   var feedback=Assert.Single(model.Feedback);var path=fault switch{"array"=>"$.lines","date"=>"$.lines[0].deliveryDate","number"=>"$.lines[0].unitPrice","missing-line"=>"$.lines[0].taxRate",_=>"$.validUntil"};
   Assert.Equal(path,feedback.GetProperty("path").GetString());Assert.NotEmpty(feedback.GetProperty("expected").GetString()!);Assert.NotEmpty(feedback.GetProperty("actual").GetString()!);Assert.False(feedback.TryGetProperty("schema",out _));
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 public Task Draft_rejects_unqueried_codes_and_requires_model_to_resubmit_undeclared_fields()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var other=new Customer{Code="OTHER-C",Name="存在但未查询的客户"};await f.Workspace.SaveCustomerAsync(other);
  foreach(var fault in new[]{"old-id","unknown-code","wrong-product","order-expiry"})
  {
   f.Model.Kind=fault=="order-expiry"?"order":"quotation";var model=new DraftBindingModel(f.Model){Fault=fault};var service=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await service.CreateAsync();await service.SendAsync(c,Guid.NewGuid(),"准备草稿");var v=await service.GetAsync(c);if(fault is "old-id" or "order-expiry"){Assert.Equal("ready",v.Turns.Single().State);Assert.Single(v.Proposals);Assert.Single(model.Feedback);Assert.Contains("未声明字段",model.Feedback[0].GetProperty("actual").GetString());}else{Assert.Equal("ready",v.Turns.Single().State);Assert.Single(v.Proposals);Assert.Equal("reference_not_in_results",Assert.Single(model.Feedback).GetProperty("error").GetString());}
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select (select count(*) from quotations)+(select count(*) from orders)"));
 });
 sealed class DraftBindingModel(IAgentModel inner):IAgentModel
 {
  public bool Replay,StopOnRejection;public string? Rejection;public string Fault="";public Func<Task>? BeforePrepare;public AgentCall? Last;public List<JsonElement> Feedback=[];int attempts;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Rejection=RejectedReceiptStatus(messages);if(StopOnRejection&&Rejection is not null)return new("引用资料已经变化，请重新核对，未创建单据。");
   var msg=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last();if(msg.GetProperty("role").GetString()=="tool"){var result=JsonDocument.Parse(msg.GetProperty("content").GetString()!).RootElement;if(result.TryGetProperty("error",out var error)&&error.GetString() is "invalid_tool_arguments" or "reference_not_in_results")Feedback.Add(result.Clone());}
   if(Replay){if(PreparedReceipt(messages))return new("待确认，尚未保存。");return new("",Last! with{Id=Guid.NewGuid().ToString()});}
   var reply=await inner.CompleteAsync(c,messages,tools,token);if(reply.Call?.Name is not("prepare_quotation" or "prepare_order"))return reply;Last=reply.Call;
   if(BeforePrepare is not null){var action=BeforePrepare;BeforePrepare=null;await action();}
   if(attempts++>0||Fault.Length==0)return reply;
   var args=JsonNode.Parse(reply.Call.Arguments)!;
   switch(Fault)
   {
    case "array":args["lines"]=args["lines"]![0]!.DeepClone();break;
    case "date":args["lines"]![0]!["deliveryDate"]="None";break;
    case "number":args["lines"]![0]!["unitPrice"]="¥100";break;
    case "missing-line":args["lines"]![0]!.AsObject().Remove("taxRate");break;
    case "quote-date":args["validUntil"]="";break;
    case "old-id":args.AsObject().Remove("customerCode");args["customerId"]=Guid.NewGuid();break;
    case "unknown-code":args["customerCode"]="OTHER-C";break;
    case "wrong-product":args["lines"]![0]!["productCode"]="AGENT-P-WRONG";break;
    case "order-expiry":args["validUntil"]=null;break;
   }
   return new(reply.Text,reply.Call with{Arguments=args.ToJsonString()});
  }
 }
}
