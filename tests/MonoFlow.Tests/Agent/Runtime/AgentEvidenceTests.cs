using Dapper;

using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Product_results_distinguish_visible_unconfigured_and_restricted_for_private_and_group()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var capture=new ProductEvidenceBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(capture));
  async Task<JsonElement> QueryProduct(AgentService service,Guid? conversation=null){var c=conversation??await service.CreateAsync();await service.SendAsync(c,Guid.NewGuid(),"查看产品价格");Assert.Equal("ready",(await service.GetAsync(c)).Turns.Last().State);return JsonDocument.Parse(capture.Result).RootElement.GetProperty("items")[0].Clone();}
  var visible=await QueryProduct(agent);Assert.Equal("visible",visible.GetProperty("priceStatus").GetString());Assert.Equal("小易测试型号",visible.GetProperty("name").GetString());Assert.Equal(100,visible.GetProperty("defaultSkuPrices")[0].GetProperty("unitPrice").GetDecimal());Assert.Equal("tax_exclusive",visible.GetProperty("priceBasis").GetString());Assert.DoesNotContain("\\u",capture.Result);
  var cat=new Category{Name="无价目"};await f.Workspace.SaveCategoryAsync(cat);await f.Workspace.SaveProductAsync(new(){Code="NO-PRICE",Name="未配置价目型号",CategoryId=cat.Id});capture.Search="NO-PRICE";var none=await QueryProduct(agent);Assert.Equal("unconfigured",none.GetProperty("priceStatus").GetString());Assert.False(none.TryGetProperty("defaultSkuPrices",out _));
  var member=await GroupUser(f,"price-reader",[new("product.view",DataScope.All)]);capture.Search="AGENT-P";var reader=new AgentService(new FixedUser(member.Id),f.Db,new ProposalRequestModel(capture));await reader.SetPreferenceAsync("direct");var hidden=await QueryProduct(reader);Assert.Equal("restricted",hidden.GetProperty("priceStatus").GetString());Assert.False(hidden.TryGetProperty("defaultSkuPrices",out _));Assert.False(hidden.TryGetProperty("defaultSkuPriceVersion",out _));
  var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"共同范围",[member.Id]));hidden=await QueryProduct(agent,group);Assert.Equal("restricted",hidden.GetProperty("priceStatus").GetString());Assert.False(hidden.TryGetProperty("defaultSkuPrices",out _));Assert.False(hidden.TryGetProperty("defaultSkuPriceVersion",out _));
 });
 [PostgreSqlFact]
 public Task Wrong_references_can_be_corrected_without_loading_unmatched_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);
  foreach(var format in new[]{true,false}){var brain=new ReferenceEvidenceBrain(format);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"查询订单");var view=await agent.GetAsync(c);Assert.Equal("ready",view.Turns.Single().State);Assert.Empty(view.Proposals);Assert.True(brain.ReadCorrectDetail);Assert.Equal(format?"invalid_tool_arguments":"rule_rejected",brain.Error);Assert.Equal(format?"$.id":"",brain.ErrorPath);Assert.False(brain.ErrorHadDetails);}
 });
 [PostgreSqlFact]
 public Task Reference_retry_rechecks_permission_and_never_publishes_after_revocation()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await QueryDocumentsFixture(f);var brain=new ReferenceEvidenceBrain(false){AfterRejection=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.view'")};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"查询订单");Assert.Equal("failed",(await agent.GetAsync(c)).Turns.Single().State);Assert.False(brain.ReadCorrectDetail);Assert.Equal("",await f.Sql.ExecuteScalarAsync<string>("select answer from agent_turns where conversation_id=@c",new{c}));
 });
 [PostgreSqlFact]
 public Task Actual_change_receipts_exclude_unchanged_dates_amounts_and_lines()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);
  var commercial=await CommercialUpdateSetup(f,"order");commercial.Model.Changes=new{terms="新条款"};await Verify(commercial.User,commercial.Model,"reviewed","terms");
  var contract=await ContractUpdateSetup(f);contract.Model.Changes=new{title="新标题"};await Verify(contract.User,contract.Model,"title");
  var shipment=await ShipmentUpdateSetup(f);shipment.Model.Changes=new{carrier="新承运商",trackingNo="SF001"};await Verify(shipment.User,shipment.Model,"carrier","trackingNo");
  async Task Verify(Guid user,IAgentModel inner,params string[] expected){var probe=new ReceiptEvidenceBrain(inner);var agent=new AgentService(new FixedUser(user),f.Db,new ProposalRequestModel(probe));var c=await agent.CreateAsync();await agent.SendAsync(c,Guid.NewGuid(),"准备修改");var v=await agent.GetAsync(c);var p=Assert.Single(v.Proposals);Assert.Equal("pending",p.State);var receipt=probe.Receipt!.Value;Assert.Equal(expected.Order(),receipt.GetProperty("changes").EnumerateArray().Select(x=>x.GetProperty("path").GetString()!).Order());Assert.False(receipt.GetProperty("businessSaved").GetBoolean());Assert.Equal(JsonDocument.Parse(p.PreviewJson).RootElement.GetProperty("Number").GetString(),receipt.GetProperty("preview").GetProperty("number").GetString());Assert.False(receipt.GetProperty("preview").TryGetProperty("Number",out _));}
 });
 sealed class ProductEvidenceBrain:IAgentModel
 {
  public string Search="AGENT-P",Result="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t){var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last();if(last.GetProperty("role").GetString()=="tool"){Result=last.GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("已查询。"));}return Task.FromResult(new AgentModelReply("",new(Guid.NewGuid().ToString(),"search_products",JsonSerializer.Serialize(new{search=Search}))));}
 }
 sealed class ReferenceEvidenceBrain(bool malformed):IAgentModel
 {
  public string Error="",ErrorPath="";public bool ReadCorrectDetail,ErrorHadDetails;public Func<Task>? AfterRejection;
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t){var ms=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(ms,m=>m.GetProperty("role").GetString()=="user");var replies=ms.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>JsonDocument.Parse(m.GetProperty("content").GetString()!).RootElement.Clone()).ToArray();AgentModelReply Call(string name,object value)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(value)));
   if(replies.Length==0)return Call("search_orders",new{search="",page=1});var id=replies[0].GetProperty("items")[0].GetProperty("id").GetString()!;
   if(replies.Length==1)return Call("get_order",new{id=malformed?"bad-uuid":Guid.NewGuid().ToString()});
   if(replies.Length==2){Error=replies[1].GetProperty("code").GetString()!;ErrorPath=replies[1].TryGetProperty("path",out var path)?path.GetString()!:"";ErrorHadDetails=replies[1].TryGetProperty("detail",out _);if(AfterRejection is not null)await AfterRejection();return Call("get_order",new{id});}
   ReadCorrectDetail=replies.Last().GetProperty("detail").GetProperty("summary").GetProperty("id").GetString()==id;return new("已查询正确的订单。");
  }
 }
 sealed class ReceiptEvidenceBrain(IAgentModel inner):IAgentModel
 {
  public JsonElement? Receipt;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken t){if(PreparedReceipt(messages)){Receipt=JsonDocument.Parse(JsonSerializer.SerializeToElement(messages).EnumerateArray().Last(m=>m.GetProperty("role").GetString()=="tool").GetProperty("content").GetString()!).RootElement.Clone();return Task.FromResult(new AgentModelReply("已准备实际变更，待确认。"));}return inner.CompleteAsync(c,messages,tools,t);}
 }
}
