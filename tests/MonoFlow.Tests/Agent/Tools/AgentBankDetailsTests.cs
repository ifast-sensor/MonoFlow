using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]
 public Task Customer_bank_details_create_patch_query_and_preserve_document_snapshots()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var create=new OperationSequenceBrain(("prepare_customer",new{name="银行资料客户",accountName="开户名称",bankName="测试银行支行",bankAccount="001234",bankCode="003071000001"}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(create));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"登记客户银行资料");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<SalesCustomerPreview>(proposal.PreviewJson)!;Assert.Equal("003071000001",preview.BankCode);
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var customer=await f.Workspace.CustomerAsync(preview.Id);Assert.Equal("001234",customer.BankAccount);Assert.Equal("开户名称",customer.AccountName);
  var sales=new SalesService(new FixedUser(f.User),f.Db);var quote=new QuoteDraft{CustomerId=customer.Id,ValidUntil=BusinessDate.Today.AddDays(30),Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(quote,Guid.NewGuid());
  var saved=await sales.QuoteAsync(quote.Id);Assert.Equal("003071000001",saved.Billing!.BankCode);Assert.Equal("001234",saved.Billing.Account);
  var brain=new CallbackRepairBrain(
   _=>Task.FromResult(RepairCall("search_customers",new{search="银行资料客户"})),
   _=>Task.FromResult(RepairCall("get_customer",new{id=customer.Id})),
   messages=>{var data=RepairReceipt(messages);Assert.Equal("003071000001",data.GetProperty("bankCode").GetString());Assert.Equal("001234",data.GetProperty("bankAccount").GetString());return Task.FromResult(RepairCall("prepare_customer_update",new{id=customer.Id,changes=new{bankCode="003071000002"}}));});
  agent=new(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"只更新银行行号");proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);
  Assert.Equal("003071000001",(await f.Workspace.CustomerAsync(customer.Id)).BankCode);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  customer=await f.Workspace.CustomerAsync(customer.Id);Assert.Equal("003071000002",customer.BankCode);Assert.Equal("001234",customer.BankAccount);Assert.Equal("测试银行支行",customer.BankName);
  Assert.Equal("003071000001",(await sales.QuoteAsync(quote.Id)).Billing!.BankCode);
  var order=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveDirectOrderAsync(order,Guid.NewGuid());Assert.Equal("003071000002",(await sales.OrderAsync(order.Id)).Billing!.BankCode);
 });
 [Fact]
 public void Banking_defaults_do_not_backfill_existing_or_explicitly_empty_snapshots()
 {
  var customer=new Customer{Name="客户",AccountName="账户",BankName="银行",BankAccount="0012",BankCode="0034"};
  var current=BillingSnapshot.Resolve(customer,null,null);Assert.Equal("账户",current.AccountName);Assert.Equal("0034",current.BankCode);
  var legacy=JsonSerializer.Deserialize<BillingSnapshot>("{\"Name\":\"历史抬头\",\"Bank\":\"原银行\",\"Account\":\"0001\"}")!;
  var retained=BillingSnapshot.Resolve(customer,null,legacy);Assert.Equal("",retained.BankCode);Assert.Equal("0001",retained.Account);Assert.Equal("",retained.AccountName);
  var cleared=BillingSnapshot.Resolve(customer,new(){Name="抬头"},current);Assert.Equal("",cleared.BankCode);Assert.Equal("",cleared.Account);
  Assert.Equal("",JsonSerializer.Deserialize<SigningPartyProfile>("{\"Name\":\"历史主体\"}")!.BankCode);
 }
}
