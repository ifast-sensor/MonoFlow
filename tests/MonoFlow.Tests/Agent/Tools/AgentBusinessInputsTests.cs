using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact] public Task Standard_quote_and_order_accept_null_adjustment_reason_and_default_a_missing_tax()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var defaultTax=ProductKinds.DefaultTaxRate((await f.Workspace.ProductAsync(f.Product)).Kind);
  foreach(var kind in new[]{"quotation","order"}){
   var countBefore=await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM quotations)+(SELECT count(*) FROM orders)");
   object Draft(decimal? tax)=>new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason=(string?)null,negotiatedGross=(decimal?)null,lines=new[]{new{skuCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=tax,deliveryDate=(DateOnly?)null}}};
   var args=JsonSerializer.SerializeToElement(Draft(13));var fields=args.EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value.Clone());if(kind=="quotation")fields["validUntil"]=BusinessDate.Today.AddMonths(2);
   var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_"+kind,fields));
   var preview=JsonSerializer.Deserialize<AgentQuotePreview>(flow.Proposal.PreviewJson)!;Assert.Equal("",preview.DiscountReason);Assert.False(preview.NeedsReview);Assert.Equal(113,preview.Totals.Gross);
   Assert.Equal(countBefore,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM quotations)+(SELECT count(*) FROM orders)"));
   var id=await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);var sales=new SalesService(new FixedUser(f.User),f.Db);var saved=kind=="quotation"?await sales.QuoteAsync(id):await sales.OrderAsync(id);Assert.Equal(13,saved.Lines[0].TaxRate);Assert.Equal("",saved.DiscountReason);
   fields=JsonSerializer.SerializeToElement(Draft(null)).EnumerateObject().ToDictionary(p=>p.Name,p=>(object?)p.Value.Clone());if(kind=="quotation")fields["validUntil"]=BusinessDate.Today.AddMonths(2);
   var unsaved=await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM quotations)+(SELECT count(*) FROM orders)");
   var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_"+kind,fields));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"税率未约定，请准备报价");
   var fallback=JsonSerializer.Deserialize<AgentQuotePreview>(Assert.Single((await agent.GetAsync(chat)).Proposals).PreviewJson)!;Assert.Equal((decimal?)defaultTax,Assert.Single(fallback.Lines).TaxRate);Assert.Equal(unsaved,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM quotations)+(SELECT count(*) FROM orders)"));
  }
 });
 [PostgreSqlFact] public Task Null_adjustment_reason_does_not_allow_manual_price_line_discount_or_total_discount()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  foreach(var kind in new[]{"quotation","order"})foreach(var adjustment in new[]{"manual","line","total"}){
   var fields=new Dictionary<string,object?>{{"customerCode","AGENT-C"},{"date",BusinessDate.Today},{"terms",""},{"discountReason",null},{"negotiatedGross",adjustment=="total"?(decimal?)90:null},{"lines",new[]{new{skuCode="AGENT-P",quantity=1,unitPrice=adjustment=="manual"?(decimal?)80:null,discountPercent=adjustment=="line"?10:0,taxRate=0,deliveryDate=(DateOnly?)null}}}};if(kind=="quotation")fields["validUntil"]=BusinessDate.Today.AddMonths(2);
   var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_"+kind,fields));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"调价原因尚未约定");Assert.Empty((await agent.GetAsync(chat)).Proposals);using var feedback=JsonDocument.Parse(brain.Feedback);Assert.Contains("价格调整说明",feedback.RootElement.GetProperty("content").GetString());
   fields["discountReason"]="用户明确的采购优惠";var flow=await PrepareSequence(f,("search_customers",new{search="AGENT-C"}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_"+kind,fields));Assert.True(JsonSerializer.Deserialize<AgentQuotePreview>(flow.Proposal.PreviewJson)!.NeedsReview);
  }
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM quotations)+(SELECT count(*) FROM orders)"));
 });
 [PostgreSqlFact] public Task New_customer_and_standard_quote_with_null_reason_remain_atomic_until_confirmation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var customer=new{name="业务报价新客户"};var quote=new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,validUntil=BusinessDate.Today.AddMonths(2),terms="",discountReason=(string?)null,negotiatedGross=(decimal?)null,lines=new[]{new{skuCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,discountPercent=0,taxRate=13,deliveryDate=(DateOnly?)null}}};
  var steps=new object[]{new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=customer},new{key="quote",tool="prepare_quotation",dependsOn=new[]{"customer"},arguments=quote}};
  var flow=await PrepareSequence(f,("search_customers",new{search=customer.name}),("search_sales_skus",new{search="AGENT-P",page=1}),("prepare_operations",new{steps}));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE name=@name",new{customer.name}));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(flow.Proposal.PayloadJson)!;var preparedCustomer=JsonSerializer.Deserialize<SalesCustomerPreview>(plan.Steps[0].Proposal.PreviewJson)!;
  Assert.Equal("C"+BusinessDate.Today.Year+"0001",preparedCustomer.Code);
  await f.Workspace.CreateSalesCustomerAsync(Guid.NewGuid(),new("","确认前另一客户"));
  await flow.Agent.ConfirmAsync(flow.Chat,flow.Proposal.Id,flow.Proposal.Hash);
  var customerId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM customers WHERE name=@name",new{customer.name});var quoteId=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM quotations");var saved=await new SalesService(new FixedUser(f.User),f.Db).QuoteAsync(quoteId);Assert.Equal(customerId,saved.CustomerId);Assert.Equal(preparedCustomer.Code,saved.CustomerCode);Assert.Equal(113,saved.Gross);
 });
}
