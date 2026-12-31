using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using MonoFlow.Web.Components.Agent;
using MonoFlow.Web.Components.Contracts;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Contract_invoice_preserves_contract_money_precision_and_requires_known_total()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var invoices=new ContractInvoiceService(user,f.Db);
  async Task<Contract> Archive(string title,decimal? amount){
   var input=new ContractArchiveInput{CustomerId=f.Customer,Title=title,Amount=amount};
   await contracts.ArchiveAsync(input,Guid.NewGuid(),title+".pdf",EvidenceBytes(title));
   return await contracts.GetAsync(input.Id);
  }
  var unknown=await Archive("Unknown",null);
  Assert.Null(unknown.Invoices!.Remaining);
  await Assert.ThrowsAsync<RuleViolation>(()=>invoices.SaveAsync(InvoiceEntry(unknown,1),Guid.NewGuid()));
  const decimal total=10000000000000000.01m;
  var large=await Archive("Large",total);
  await invoices.SaveAsync(InvoiceEntry(large,total),Guid.NewGuid());
  Assert.Equal(total,(await contracts.GetAsync(large.Id)).Invoices!.Invoiced);
 });

 [PostgreSqlFact]public Task Contract_invoice_precedes_shipping_and_payment_and_preserves_order_and_shipment_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var setup=await CommercialUpdateSetup(f,"order");
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  await sales.ConfirmAsync(new(setup.Document.Id,setup.Document.Version,Guid.NewGuid()));
  var order=await sales.OrderAsync(setup.Document.Id);
  var contracts=new ContractService(user,f.Db);
  var draft=new ContractDraft{OrderId=order.Id,Title="先开票",Terms="合同",Payments=[new(){Label="全款",Amount=order.Gross!.Value}]};
  await contracts.SaveAsync(draft,Guid.NewGuid());
  var invoices=new ContractInvoiceService(user,f.Db);
  var unsigned=await contracts.GetAsync(draft.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>invoices.SaveAsync(InvoiceEntry(unsigned,1),Guid.NewGuid()));
  await MarkContractSigned(f,contracts,draft.Id);
  var c=await contracts.GetAsync(draft.Id);
  var before=await sales.OrderAsync(order.Id);
  await invoices.SaveAsync(InvoiceEntry(c,c.Amount!.Value),Guid.NewGuid());
  Assert.Equal(before.Version,(await sales.OrderAsync(order.Id)).Version);
  Assert.Equal(c.Amount,(await contracts.GetAsync(c.Id)).Balance!.Outstanding);
  var ships=new ShipmentService(user,f.Db);
  var shipment=new ShipmentDraft{OrderId=order.Id,Recipient="张工",Phone="123",Address="现场",AddressReason="客户确认",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1,Serials=["INV-SERIAL"]}]};
  await ships.SaveAsync(shipment,Guid.NewGuid());
  var saved=await ships.GetAsync(shipment.Id);
  await ships.ActAsync(new(saved.Id,saved.Version,Guid.NewGuid(),BusinessDate.Today),"post");
  Assert.Equal(c.Amount,(await contracts.GetAsync(c.Id)).Invoices!.Invoiced);
 });

 [PostgreSqlFact]public Task Contract_invoice_batch_supports_two_entries_in_one_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,_)=await DirectArchivedContract(f);
  object Step(string key,int amount,string[] dependsOn)=>new{key,tool="prepare_invoice",arguments=new{contractId=c.Id,operation="record",amount,issuedDate=BusinessDate.Today,invoiceNumber=key},dependsOn};
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_operations",new{steps=new[]{Step("first",30,[]),Step("second",20,["first"])}}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Equal(0,(await contracts.GetAsync(c.Id)).Invoices!.Invoiced);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  Assert.Equal(50,(await contracts.GetAsync(c.Id)).Invoices!.Invoiced);
 });

 [PostgreSqlFact]public Task Contract_invoice_history_is_restricted_after_group_member_loses_amount_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (_,_,c,file)=await DirectArchivedContract(f);
  var user=new FixedUser(f.User);
  await new ContractInvoiceService(user,f.Db).SaveAsync(InvoiceEntry(c,13,"INV-SENSITIVE") with{AttachmentId=file},Guid.NewGuid());
  var peer=await GroupUser(f,"invoice-history",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Business)]);
  var link=new{id=c.Id,user=peer.Id};
  await f.Sql.ExecuteAsync("INSERT INTO document_participants(company_id,contract_id,user_id) SELECT company_id,@id,@user FROM users WHERE id=@user",link);
  await peer.Agent.SetPreferenceAsync("direct");
  var probe=new HistoryProbe();
  var agent=new AgentService(user,f.Db,new ProposalRequestModel(probe));
  async Task<Guid> Search(){
   var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"开票范围",[peer.Id]));
   probe.Plan(new HistoryRequest("search_contracts",new{search="INV-SENSITIVE",page=1,invoiceStatus="partial"}),new HistoryRequest("get_contract",new{id=c.Id}));
   await agent.SendAsync(chat,Guid.NewGuid(),"查看合同开票");
   return chat;
  }
  Assert.Single((await new ContractService(user,f.Db).PageAsync(new(){Search="inv-sensitive"})).Items);
  var original=await Search();
  Assert.Single(probe.Results[0].GetProperty("items").EnumerateArray());
  var entry=Assert.Single(probe.Results[1].GetProperty("detail").GetProperty("invoices").GetProperty("records").EnumerateArray());
  Assert.Equal("INV-SENSITIVE",entry.GetProperty("invoiceNumber").GetString());
  Assert.False(entry.TryGetProperty("attachmentId",out _));
  await f.Sql.ExecuteAsync("DELETE FROM document_participants WHERE contract_id=@id AND user_id=@user",link);
  Assert.Empty((await new ContractService(new FixedUser(peer.Id),f.Db).PageAsync(new(){Search="INV-SENSITIVE"})).Items);
  await Search();
  Assert.Empty(probe.Results[0].GetProperty("items").EnumerateArray());
  Assert.DoesNotContain("INV-SENSITIVE",probe.Results[1].GetRawText());
  Assert.True(Assert.Single((await peer.Agent.GetAsync(original)).Turns).ContentRestricted);
 });

 sealed class InvoiceJs:IJSRuntime
 {
  public ValueTask<T> InvokeAsync<T>(string id,object?[]? args)=>ValueTask.FromResult(default(T)!);
  public ValueTask<T> InvokeAsync<T>(string id,CancellationToken token,object?[]? args)=>InvokeAsync<T>(id,args);
 }

 [PostgreSqlFact]public Task Contract_invoice_page_and_agent_card_show_number_amount_and_record_controls()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,_)=await DirectArchivedContract(f);
  var invoices=new ContractInvoiceService(new FixedUser(f.User),f.Db);
  await invoices.SaveAsync(InvoiceEntry(c,40,"INV-0007"),Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_invoice",new{contractId=c.Id,operation="record",amount=15,invoiceNumber="INV-0008",issuedDate=BusinessDate.Today}));
  using var text=new UiText(null!,null!,new LanguageNotifications(),new InvoiceJs(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(invoices).AddSingleton<IJSRuntime>(new InvoiceJs()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  async Task<string> Render<T>(Dictionary<string,object?> args) where T:IComponent=>await renderer.Dispatcher.InvokeAsync(async()=>System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(args))).ToHtmlString()));
  var panel=await Render<ContractInvoicePanel>(new(){["Contract"]=c,["Actor"]=await f.Workspace.MeAsync()});
  foreach(var value in new[]{"部分开票","登记开票","冲销","INV-0007","40.00","60.00"})Assert.Contains(value,panel);
  var card=await Render<AgentMaintenanceCard>(new(){["Proposal"]=plan.Proposal,["ShowControls"]=false});
  foreach(var value in new[]{"合同开票","登记开票","INV-0008","剩余可开","45"})Assert.Contains(value,card);
 });

 static ContractInvoiceInput InvoiceEntry(Contract c,decimal amount,string number="001")=>new(){
  ContractId=c.Id,Version=c.Version,Amount=amount,InvoiceNumber=number,IssuedDate=BusinessDate.Today
 };

 [PostgreSqlFact]public Task Contract_invoice_installments_and_reversals_leave_archived_unverified_receipts_alone()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,file)=await DirectArchivedContract(f);
  var service=new ContractInvoiceService(new FixedUser(f.User),f.Db);
  Assert.Equal(100,Assert.Single((await contracts.PageAsync(new(){InvoiceStatus="none"})).Items).Invoices!.Remaining);
  var key=Guid.NewGuid();
  var first=InvoiceEntry(c,40) with{AttachmentId=file};
  var change=await service.PreviewAsync(first);
  Assert.Equal(40,change.After);
  Assert.Empty((await service.GetAsync(c.Id))!.Records);
  await service.SaveAsync(first,key);
  await service.SaveAsync(first,key);
  c=await contracts.GetAsync(c.Id);
  var original=Assert.Single((await service.GetAsync(c.Id))!.Records);
  Assert.Equal(file,original.AttachmentId);
  Assert.Equal(60,Assert.Single((await contracts.PageAsync(new(){InvoiceStatus="partial",CollectionStatus="unknown"})).Items).Invoices!.Remaining);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(InvoiceEntry(c,10," 001 "),Guid.NewGuid()));
  await service.SaveAsync(InvoiceEntry(c,60,"002"),Guid.NewGuid());
  Assert.Empty((await contracts.PageAsync(new(){InvoiceStatus="outstanding"})).Items);
  c=Assert.Single((await contracts.PageAsync(new(){InvoiceStatus="full"})).Items);
  Assert.Equal(100,c.Invoices!.Invoiced);
  var reverse=new ContractInvoiceInput{ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=original.Id,Note="重复录入"};
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(reverse with{Note=" "},Guid.NewGuid()));
  await service.SaveAsync(reverse,Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  Assert.Equal("archived",c.Status);
  Assert.Null(c.Balance!.Received);
  Assert.False(c.Balance.SettlementReviewRequired);
  Assert.Equal(60,c.Invoices!.Invoiced);
  var ledger=(await service.GetAsync(c.Id))!;
  Assert.Equal(3,ledger.Records.Count);
  Assert.True(ledger.Records.Single(i=>i.Id==original.Id).Reversed);
  Assert.Equal(40,ledger.Records.Single(i=>i.ReversalOf==original.Id).Amount);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(reverse with{Version=c.Version},Guid.NewGuid()));
  await service.SaveAsync(InvoiceEntry(c,40),Guid.NewGuid());
  Assert.Equal(4,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action LIKE 'contract.invoice.%' AND resource_id=@Id",new{c.Id}));
 });

 [PostgreSqlFact]public Task Contract_invoice_agent_requires_confirmation_queries_ledger_and_preserves_fulfillment_and_settlement()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (_,c,shipment)=await CorrectionFamily(f);
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_invoice",new{contractId=c.Id,operation="record",amount=c.Amount,invoiceNumber="0008",issuedDate=BusinessDate.Today}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Equal(0,(await contracts.GetAsync(c.Id)).Invoices!.Invoiced);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  c=await contracts.GetAsync(c.Id);
  Assert.Equal(c.Amount,c.Invoices!.Invoiced);
  Assert.Equal(c.Amount,c.Balance!.Outstanding);
  Assert.Equal(shipment.Version,(await new ShipmentService(user,f.Db).GetAsync(shipment.Id)).Version);
  var probe=new HistoryProbe();
  var agent=new AgentService(user,f.Db,new ProposalRequestModel(probe));
  probe.Plan(new HistoryRequest("search_contracts",new{search=c.Number,page=1,invoiceStatus="full"}),new HistoryRequest("get_contract",new{id=c.Id}));
  await agent.SendAsync(await agent.CreateAsync(),Guid.NewGuid(),"查看开票记录");
  Assert.Equal(c.Amount,Assert.Single(probe.Results[0].GetProperty("items").EnumerateArray()).GetProperty("invoiceBalance").GetProperty("invoiced").GetDecimal());
  var entry=Assert.Single(probe.Results[1].GetProperty("detail").GetProperty("invoices").GetProperty("records").EnumerateArray());
  Assert.Equal("0008",entry.GetProperty("invoiceNumber").GetString());
  var reverse=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_invoice",new{contractId=c.Id,operation="reverse",reversalOf=entry.GetProperty("id").GetGuid(),note="错录"}));
  await reverse.Agent.ConfirmAsync(reverse.Chat,reverse.Proposal.Id,reverse.Proposal.Hash);
  c=await PaidContract(user,f.Db,await contracts.GetAsync(c.Id));
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()){SettlementChecked=true},"archive");
  c=await contracts.GetAsync(c.Id);
  Assert.Equal(0,c.Invoices!.Invoiced);
  Assert.Equal(0,c.Balance!.Outstanding);
 });

 [PostgreSqlFact]public Task Contract_invoice_rejects_overruns_stale_cards_and_concurrent_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,_)=await DirectArchivedContract(f);
  var service=new ContractInvoiceService(new FixedUser(f.User),f.Db);
  var input=InvoiceEntry(c,60);
  foreach(var invalid in new[]{input with{Amount=-1},input with{Amount=0},input with{Amount=1.001m},input with{Amount=101},input with{IssuedDate=null},input with{IssuedDate=BusinessDate.Today.AddDays(1)},input with{AttachmentId=Guid.NewGuid()}})
   await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(invalid,Guid.NewGuid()));
  var plan=await PrepareSequence(f,("get_contract",new{id=c.Id}),("prepare_invoice",new{contractId=c.Id,operation="record",amount=10,issuedDate=BusinessDate.Today}));
  async Task<bool> Save(string number){
   try{await service.SaveAsync(input with{InvoiceNumber=number},Guid.NewGuid());return true;}catch(RuleViolation){return false;}
  }
  Assert.Single(await Task.WhenAll(Save("A"),Save("B")),x=>x);
  await Assert.ThrowsAsync<RuleViolation>(()=>plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash));
  c=await contracts.GetAsync(c.Id);
  Assert.Equal(60,c.Invoices!.Invoiced);
  await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveAsync(InvoiceEntry(c,41,"C"),Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Db.RunAsync(async db=>{await ContractService.CheckLedgerAmounts(db,c.CompanyId,c.Id,59);return true;}));
 });

 [PostgreSqlFact]public Task Contract_invoice_permissions_are_independent_and_group_filters_respect_amount_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (contracts,_,c,file)=await DirectArchivedContract(f);
  var peer=await GroupUser(f,"invoice-peer",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Business),new("contract.invoice.write",DataScope.All)]);
  var limited=new ContractInvoiceService(new FixedUser(peer.Id),f.Db);
  Assert.Null(await limited.GetAsync(c.Id));
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(InvoiceEntry(c,1),Guid.NewGuid()));
  await f.Db.RunAsync(async db=>{
   var actor=await db.ActorAsync(f.User);
   var viewer=await db.ActorAsync(peer.Id);
   Assert.Empty((await db.ContractPageAsync(actor,new(){InvoiceStatus="none",ReceiptAudience=[actor,viewer]})).Items);
   Assert.Null(Assert.Single((await db.ContractPageAsync(actor,new(){ReceiptAudience=[actor,viewer]})).Items).Invoices);
   return true;
  });
  await f.Sql.ExecuteAsync("INSERT INTO document_participants(company_id,contract_id,user_id) SELECT company_id,@id,@user FROM users WHERE id=@user",new{id=c.Id,user=peer.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(InvoiceEntry(c,1) with{AttachmentId=file},Guid.NewGuid()));
  await limited.SaveAsync(InvoiceEntry(c,1),Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  var row=Assert.Single((await limited.GetAsync(c.Id))!.Records);
  await Assert.ThrowsAsync<RuleViolation>(()=>limited.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=row.Id,Note="无冲销权"},Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractReceiptService(new FixedUser(peer.Id),f.Db).SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="opening",Amount=0},Guid.NewGuid()));
  var reader=await GroupUser(f,"invoice-reader",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("contract.receipt.write",DataScope.All)]);
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractInvoiceService(new FixedUser(reader.Id),f.Db).SaveAsync(InvoiceEntry(c,2,"B"),Guid.NewGuid()));
 });
}
