using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task System_prices_resolve_per_line_at_current_quantity_and_freeze_the_reviewed_values()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);
  await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){Minimum=1,UnitPrice=100},new(){Minimum=10,UnitPrice=90}]);
  var second=new Product{Code="AGENT-P2",Name="第二型号",CategoryId=product.CategoryId};await f.Workspace.SaveProductAsync(second);await f.Workspace.SetDefaultSkuPricesAsync(second.Id,1,[new(){Minimum=1,UnitPrice=200},new(){Minimum=5,UnitPrice=180}]);
  var model=new TierDraftModel();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));
  var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"系统价两行，最后1800");var p=Assert.Single((await agent.GetAsync(c)).Proposals);var q=JsonSerializer.Deserialize<AgentQuotePreview>(p.PreviewJson)!;
  Assert.Equal(90,q.Lines[0].UnitPrice);Assert.Equal(200,q.Lines[1].UnitPrice);Assert.Equal(1898.40m,q.Totals.OriginalGross);Assert.Equal(1800,q.Totals.Gross);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  var id=await agent.ConfirmAsync(c,p.Id,p.Hash);Assert.Equal(1800,(await new SalesService(new FixedUser(f.User),f.Db).QuoteAsync(id)).Gross);
  c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"再准备");p=Assert.Single((await agent.GetAsync(c)).Proposals);product=await f.Workspace.ProductAsync(f.Product);await f.Workspace.SetDefaultSkuPricesAsync(product.Id,product.Version,[new(){Minimum=1,UnitPrice=101},new(){Minimum=10,UnitPrice=91}]);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(c,p.Id,p.Hash));Assert.Equal("superseded",(await agent.GetAsync(c)).Proposals.Single().State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
 });
 [PostgreSqlFact]
 public Task Repeated_reads_are_authorized_again_and_model_can_choose_a_clarifying_answer()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var model=new StagnationModel();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"优惠口径不清楚");var v=await agent.GetAsync(c);
  Assert.Equal(2,model.Reads);Assert.Equal("优惠100指整单减额还是最终成交总价？",v.Turns.Single().Answer);Assert.Empty(v.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  model=new StagnationModel{BeforeSecond=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='product.view'")};agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"再次查询");Assert.Equal("failed",(await agent.GetAsync(c)).Turns.Single().State);Assert.Equal(2,model.Reads);
 });
 [PostgreSqlFact]
 public Task Empty_search_and_missing_current_turn_query_are_feedback_not_implicit_resolution()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);foreach(var empty in new[]{false,true})
  {
   var model=new PrerequisiteModel(empty);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(model));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"准备报价");var v=await agent.GetAsync(c);
   Assert.Equal("ready",v.Turns.Single().State);Assert.Single(v.Proposals);Assert.Equal(1,model.Feedback);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("select count(*) from quotations"));
  }
 });
 sealed class PrerequisiteModel(bool emptySearch):IAgentModel
 {
  int step;public int Feedback;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last();if(last.GetProperty("role").GetString()=="tool"&&JsonDocument.Parse(last.GetProperty("content").GetString()!).RootElement.TryGetProperty("error",out _))Feedback++;
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   var draft=new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}};
   return Task.FromResult(step++ switch{0=>emptySearch?Call("search_customers",new{search=""}):Call("prepare_quotation",draft),1=>Call("search_customers",new{search="AGENT-C"}),2=>Call("search_products",new{search="AGENT-P"}),_=>Call("prepare_quotation",draft)});
  }
 }
 sealed class TierDraftModel:IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对工具结果，请确认卡片，尚未保存。"));
   var all=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var last=Array.FindLastIndex(all,m=>m.GetProperty("role").GetString()=="user");var step=all.Skip(last+1).Count(m=>m.GetProperty("role").GetString()=="tool");
   AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
   return Task.FromResult(step switch{0=>Call("search_customers",new{search="AGENT-C"}),1=>Call("search_products",new{search="AGENT-P"}),_=>Call("prepare_quotation",new{customerCode="AGENT-C",date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="批量采购",negotiatedGross=1800,lines=new[]{new{productCode="AGENT-P",quantity=12,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null},new{productCode="AGENT-P2",quantity=3,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}})});
  }
 }
 sealed class StagnationModel:IAgentModel
 {
  public int Reads;public Func<Task>? BeforeSecond;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(PreparedReceipt(messages))return new("已核对工具结果，请确认卡片，尚未保存。");
   if(Reads>=2)return new("优惠100指整单减额还是最终成交总价？");
   if(++Reads==2&&BeforeSecond is not null)await BeforeSecond();return new("",new(Guid.NewGuid().ToString(),"search_products","{\"search\":\"AGENT-P\"}"));
  }
 }
}
