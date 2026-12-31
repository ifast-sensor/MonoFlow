using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Batch_sku_receipt_contains_every_code_change_without_unchanged_price_and_parameter_snapshots()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var product=await f.Workspace.ProductAsync(f.Product);var skus=Enumerable.Range(1,59).Select(i=>new ProductSpecification{ProductId=f.Product,Code="RECEIPT-"+i,Name="规格 "+i,Prices=[new(){UnitPrice=10+i}],Values=[new(){Name="长度",Number=i,Unit="m"}]}).ToArray();await f.Workspace.SaveSpecificationsAsync(product.Id,product.Version,skus);var before=await f.Workspace.SpecificationsAsync(product.Id);
  var operation=new{key="prefix",tool="prepare_product_specifications",dependsOn=Array.Empty<string>(),arguments=new{id=product.Id,specifications=before.Select(s=>new{id=s.Id,code="IF-"+s.Code}).ToArray()}};
  var inner=new OperationSequenceBrain(("list_products",new{search="",status="active",page=1}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=1}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=2}),("get_product",new{id=product.Id,sections=new[]{"specifications"},page=3}),("prepare_operations",new{steps=new[]{operation}}));var brain=new ReceiptEvidenceBrain(inner);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"统一加前缀");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);
  var actor=await f.Workspace.MeAsync();var fullReceipt=JsonSerializer.Deserialize<JsonElement>((await f.Db.RunAsync(db=>db.AgentToolResultsAsync(actor,view.Turns.Single().Id,true))).Single(r=>r.Tool=="prepare_operations").Result);
  var preview=fullReceipt.GetProperty("preview").GetProperty("steps")[0].GetProperty("preview");Assert.False(preview.TryGetProperty("before",out _));Assert.False(preview.TryGetProperty("after",out _));var changes=preview.GetProperty("changes").EnumerateArray().ToArray();Assert.Equal(60,changes.Length);foreach(var old in before){var change=Assert.Single(changes,c=>c.GetProperty("path").GetString()!.Contains(old.Id.ToString()));Assert.Equal(old.Code,change.GetProperty("before").GetString());Assert.Equal("IF-"+old.Code,change.GetProperty("after").GetString());}
  Assert.Contains("Before",proposal.PreviewJson);Assert.Contains("After",proposal.PreviewJson);Assert.True(fullReceipt.GetRawText().Length<proposal.PreviewJson.Length/2);Assert.NotNull(brain.Receipt);Assert.True(brain.Receipt.Value.GetRawText().Length<=12000);Assert.Equal(before.Select(s=>s.Code),(await f.Workspace.SpecificationsAsync(product.Id)).Select(s=>s.Code));
 });
}
