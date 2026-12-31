using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task New_commercial_drafts_accept_omitted_delivery_dates_as_empty()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var kind in new[]{"quotation","order"}){
   var args=new Dictionary<string,object?>{["customerCode"]="AGENT-C",["date"]=BusinessDate.Today,["terms"]="",["discountReason"]="",["negotiatedGross"]=null,["lines"]=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13}}};
   if(kind=="quotation")args["validUntil"]=BusinessDate.Today.AddDays(30);
   var result=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),("prepare_"+kind,args));
   var id=await result.Agent.ConfirmAsync(result.Chat,result.Proposal.Id,result.Proposal.Hash);
   var sales=new SalesService(new FixedUser(f.User),f.Db);Assert.Null((kind=="order"?await sales.OrderAsync(id):await sales.QuoteAsync(id)).Lines.Single().DeliveryDate);
  }
 });
 [PostgreSqlFact]public Task Draft_line_patch_omission_preserves_delivery_date_and_explicit_null_clears_it()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);var expected=BusinessDate.Today.AddDays(10);
  var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,TaxRate=13,DeliveryDate=expected}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  foreach(var clear in new[]{false,true}){
   var order=await sales.OrderAsync(draft.Id);var line=order.Lines.Single();
   var row=new Dictionary<string,object?>{["id"]=line.Id,["productId"]=line.ProductId,["quantity"]=line.Quantity+1,["unitPrice"]=line.UnitPrice,["discountPercent"]=line.DiscountPercent,["taxRate"]=line.TaxRate};if(clear)row["deliveryDate"]=null;
   var result=await PrepareSequence(f,("get_order",new{id=order.Id}),("prepare_order_update",new{documentId=order.Id,changes=new{lines=new[]{row}}}));
   await result.Agent.ConfirmAsync(result.Chat,result.Proposal.Id,result.Proposal.Hash);Assert.Equal(clear?(DateOnly?)null:expected,(await sales.OrderAsync(order.Id)).Lines.Single().DeliveryDate);
  }
 });
}
