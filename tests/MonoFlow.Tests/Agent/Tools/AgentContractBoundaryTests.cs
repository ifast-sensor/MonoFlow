using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Proposal_replacement_requires_current_hash_and_two_prices_can_be_combined_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var first=await f.Workspace.ProductAsync(f.Product);var second=new Product{CategoryId=first.CategoryId,Code="SECOND-PRICE",Name="第二型号"};await f.Workspace.SaveProductAsync(second);
  var firstSku=(await f.Workspace.SpecificationsAsync(first.Id)).Single();var secondSku=(await f.Workspace.SpecificationsAsync(second.Id)).Single();string originalHash="",replacementHash="";Guid proposalId=default;
  object Price(Guid id,Guid sku,decimal price)=>new{id,specificationId=sku,tiers=new[]{new{minimum=1,maximum=(decimal?)null,unitPrice=price}}};
  AgentModelReply Replace(object input,string hash){var node=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(input))!.AsObject();node["expectedHash"]=hash;return RepairCall("prepare_sku_prices",node);}
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("list_products",new{search="",status="active",page=1})),
   _=>Task.FromResult(RepairCall("get_products",new{ids=new[]{first.Id,second.Id}})),
   _=>Task.FromResult(RepairCall("prepare_sku_prices",Price(first.Id,firstSku.Id,100))),
   messages=>{var r=RepairReceipt(messages);Assert.Equal("created",r.GetProperty("proposalChange").GetString());Assert.Single(r.GetProperty("currentOperations").EnumerateArray());originalHash=r.GetProperty("proposalHash").GetString()!;proposalId=r.GetProperty("outcome").GetProperty("proposalId").GetGuid();return Task.FromResult(RepairCall("prepare_sku_prices",Price(second.Id,secondSku.Id,200)));},
   messages=>{var r=RepairReceipt(messages);Assert.Equal("proposal_conflict",r.GetProperty("code").GetString());Assert.Equal(originalHash,r.GetProperty("proposalHash").GetString());return Task.FromResult(Replace(Price(second.Id,secondSku.Id,200),"stale"));},
   messages=>{Assert.Equal(originalHash,RepairReceipt(messages).GetProperty("proposalHash").GetString());return Task.FromResult(Replace(Price(second.Id,secondSku.Id,200),originalHash));},
   messages=>{var r=RepairReceipt(messages);Assert.Equal("replaced",r.GetProperty("proposalChange").GetString());Assert.Equal(proposalId,r.GetProperty("outcome").GetProperty("proposalId").GetGuid());Assert.Single(r.GetProperty("currentOperations").EnumerateArray());replacementHash=r.GetProperty("proposalHash").GetString()!;return Task.FromResult(RepairCall("prepare_operations",new{expectedHash=replacementHash,steps=new[]{new{key="first",tool="prepare_sku_prices",dependsOn=Array.Empty<string>(),arguments=Price(first.Id,firstSku.Id,100)},new{key="second",tool="prepare_sku_prices",dependsOn=Array.Empty<string>(),arguments=Price(second.Id,secondSku.Id,200)}}}));},
   messages=>{var r=RepairReceipt(messages);Assert.Equal("replaced",r.GetProperty("proposalChange").GetString());Assert.Equal(2,r.GetProperty("currentOperations").GetArrayLength());return Task.FromResult(Final("两个价格已组合，等待确认。"));});
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备两个价格");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal("operations",proposal.Kind);Assert.Equal(2,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);
  Assert.Equal(firstSku.PriceVersion,(await f.Workspace.SpecificationsAsync(first.Id)).Single().PriceVersion);Assert.Equal(secondSku.PriceVersion,(await f.Workspace.SpecificationsAsync(second.Id)).Single().PriceVersion);
  await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,originalHash));await Assert.ThrowsAsync<RuleViolation>(()=>agent.ConfirmAsync(chat,proposal.Id,replacementHash));await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal(100,(await f.Workspace.SpecificationsAsync(first.Id)).Single().Prices!.Single().UnitPrice);Assert.Equal(200,(await f.Workspace.SpecificationsAsync(second.Id)).Single().Prices!.Single().UnitPrice);
 });

 [PostgreSqlFact]public Task Search_evidence_preserves_exact_identifiers_and_exposes_product_pagination()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var embedding=new BusinessEmbedding();var service=new WorkspaceService(new FixedUser(f.User),f.Db,embedding);var p=await service.ProductAsync(f.Product);p.Code="IF-TCH-P";p.Name="超声轴力仪 专家版";await service.SaveProductAsync(p);
  for(var i=0;i<11;i++)await service.SaveProductAsync(new(){CategoryId=p.CategoryId,Code="PAGE-"+i,Name="分页型号 "+i});await DrainBusinessSearch(f,embedding);
  var page=await service.ProductPageAsync(new(){Search="IF-TCH-P 专家版 Expert"});Assert.Equal(p.Id,page.Items[0].Id);Assert.Equal("exact_match",page.Items[0].MatchKind);
  var brain=new ReplyCheckBrain([FluencyCall("search_products",new{search="分页型号",page=2}),Final("已读取第二页。")]);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"查第二页");var receipt=JsonDocument.Parse(Content(brain.Requests[1][^1])).RootElement;Assert.Equal(2,receipt.GetProperty("page").GetInt32());Assert.Equal(11,receipt.GetProperty("total").GetInt64());Assert.Single(receipt.GetProperty("items").EnumerateArray());Assert.False(receipt.GetProperty("hasMoreCandidates").GetBoolean());Assert.Equal("keywords",receipt.GetProperty("items")[0].GetProperty("matchKind").GetString());
 });
}
