using Dapper;
using DbUp.Engine;
using MonoFlow.Infrastructure;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static async Task<SalesDocument> SettlementOrder(Fixture f,string title="销售订单",int quantity=10)
 {
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var order=new OrderDraft{Title=title,CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,UnitPrice=100,Quantity=quantity,TaxRate=13,DeliveryDate=BusinessDate.Today.AddDays(3)}]};
  await sales.SaveDirectOrderAsync(order,Guid.NewGuid());
  var draft=await sales.OrderAsync(order.Id);
  await sales.ConfirmAsync(new(draft.Id,draft.Version,Guid.NewGuid()));
  return await sales.OrderAsync(order.Id);
 }
 static async Task<Contract> SignSettlement(Fixture f,SalesDocument order,decimal amount,Func<Task>? beforeSigning=null)
 {
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var files=new AttachmentService(user,f.Db);
  var draft=new ContractDraft{OrderId=order.Id,Amount=amount,AmountReason="双方确认结算价",Title=order.Title,Terms="按约定交付",Payments=[new(){Label="全款",Amount=amount}]};
  await contracts.SaveAsync(draft,Guid.NewGuid());
  var c=await contracts.GetAsync(draft.Id);
  var body=await files.UploadAsync(new(new("contract",c.Id,c.VersionId),c.Version,Guid.NewGuid(),"合同正文","",true,true),"body.pdf",EvidenceBytes("body"));
  c=await contracts.GetAsync(c.Id);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),FileId:body),"approve");
  c=await contracts.GetAsync(c.Id);
  if(beforeSigning is not null)await beforeSigning();
  var signed=await contracts.UploadAsync(c.Id,c.Version,Guid.NewGuid(),"signed.pdf",EvidenceBytes("signature"));
  c=await contracts.GetAsync(c.Id);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today,FileId:signed),"sign");
  return await contracts.GetAsync(c.Id);
 }
 static ContractReceiptInput Cash(SalesDocument d,decimal amount)=>new(){OrderId=d.Id,Version=d.Version,Amount=amount,Method="银行转账",ReceivedDate=BusinessDate.Today};
 static ContractInvoiceInput Bill(SalesDocument d,decimal amount,string number)=>new(){OrderId=d.Id,Version=d.Version,Amount=amount,IssuedDate=BusinessDate.Today,InvoiceNumber=number};

 [PostgreSqlFact]public Task Order_settlement_upgrade_marks_only_preexisting_confirmed_orders_unknown()=>DbUpMigrationTests.InEmptyDatabase(async cs=>{
  const string migration="MonoFlow.Infrastructure.Migrations.20261230_002_order_settlements.sql";
  await DbUpMigrationTests.InitializePreviousBaselineAsync(cs);
  var scripts=DatabaseMigrator.UpgradeScripts().Where(s=>string.CompareOrdinal(s.Name,migration)<0).ToArray();
  await DatabaseMigrator.UpgradeAsync(cs,scripts);
  await using var db=new Database(cs);
  await db.BootstrapAsync("admin","管理员","long-test-password");
  await using var sql=new NpgsqlConnection(cs);
  await sql.OpenAsync();
  await sql.ExecuteAsync("""
   INSERT INTO customers(id,company_id,owner_id,code,name,created_by,updated_by)
   SELECT gen_random_uuid(),company_id,id,'S1','历史客户',id,id FROM users WHERE login='admin';
   INSERT INTO orders(id,company_id,owner_id,customer_id,number,numbering_date,order_date,customer_code,
    customer_name,recipient,phone,shipping_address,terms,discount_reason,original_gross,net,tax,gross,created_by,updated_by,status,confirmed_at)
   SELECT gen_random_uuid(),company_id,owner_id,id,'SO-'||state,current_date,current_date,code,name,
    '','','','','',100,100,0,100,owner_id,owner_id,state,CASE WHEN state='confirmed' THEN now() END
   FROM customers CROSS JOIN (VALUES ('draft'),('confirmed')) s(state) WHERE code='S1';
   """);
  // An earlier deletion may still have a recoverable original, or only its snapshot.
  await sql.ExecuteAsync("""
   INSERT INTO stored_files(id,company_id,name,content_type,size,sha256)
    SELECT gen_random_uuid(),company_id,'proof.pdf','application/pdf',1,repeat('A',64) FROM users WHERE login='admin';
   INSERT INTO document_deletion_evidence
    SELECT company_id,gen_random_uuid(),'contract',jsonb_build_object('attachments',jsonb_build_array(
     jsonb_build_object('id',gen_random_uuid(),'file_id',id),
     jsonb_build_object('id',gen_random_uuid(),'file_id',gen_random_uuid())))
    FROM stored_files WHERE name='proof.pdf';
   INSERT INTO document_deletion_evidence
    SELECT company_id,gen_random_uuid(),'contract','{"attachments":null}'::jsonb FROM users WHERE login='admin';
   """);
  await db.MigrateAsync();await db.MigrateAsync();
  Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_deletion_files"));
  await Assert.ThrowsAsync<PostgresException>(()=>sql.ExecuteAsync("DELETE FROM document_deletion_files"));
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT receipts_verified AND invoices_verified FROM orders WHERE status='draft'"));
  Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT b.outstanding IS NULL AND b.remaining IS NULL FROM orders q CROSS JOIN LATERAL order_settlement(q.company_id,q.id,current_date) b WHERE q.status='confirmed'"));
 });
 [PostgreSqlFact]public Task Order_settlement_writes_during_approval_are_serialized_and_stale_entries_do_not_follow_signing()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var order=await SettlementOrder(f);
  async Task<bool> Receive(SalesDocument current,string reference){
   try{await cash.SaveAsync(Cash(current,700) with{ReferenceNo=reference},Guid.NewGuid());return true;}
   catch(RuleViolation){return false;}
  }
  ContractInvoiceInput? pending=null;
  var c=await SignSettlement(f,order,order.Gross!.Value,async()=>{
   var current=await sales.OrderAsync(order.Id);
   Assert.Single(await Task.WhenAll(Receive(current,"A"),Receive(current,"B")),saved=>saved);
   pending=Bill(await sales.OrderAsync(order.Id),200,"STALE");
   await bills.PreviewAsync(pending);
  });
  Assert.Equal(700,c.Balance!.Received);
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(pending!,Guid.NewGuid()));
  Assert.Empty((await bills.GetAsync(c.Id))!.Records);
 });
 [PostgreSqlFact]public Task Order_settlement_batch_is_atomic_and_always_requires_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  object[] steps=[
   new{key="cash",tool="prepare_receipt",arguments=new{orderId=d.Id,operation="record",amount=120,method="银行转账",receivedDate=BusinessDate.Today},dependsOn=Array.Empty<string>()},
   new{key="bill",tool="prepare_invoice",arguments=new{orderId=d.Id,operation="record",amount=340,invoiceNumber="ORD-0001",issuedDate=BusinessDate.Today},dependsOn=new[]{"cash"}}];
  var plan=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_operations",new{steps}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Equal(0,(await sales.SettlementAsync(d.Id))!.Received);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(120,s!.Received);
  Assert.Equal(340,s.Invoiced);
 });
 [PostgreSqlFact]public Task Order_settlement_search_does_not_expose_contract_finances_after_revocation()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var user=new FixedUser(f.User);
  await new ContractInvoiceService(user,f.Db).SaveAsync(Bill(d,40,"S-001"),Guid.NewGuid());
  var c=await SignSettlement(f,d,d.Gross!.Value);
  var peer=await GroupUser(f,"settlement-peer",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),
   new("contract.view",DataScope.All),new("contract.amount.read",DataScope.Business)]);
  var ids=new{id=c.Id,user=peer.Id};
  await f.Sql.ExecuteAsync("INSERT INTO document_participants(company_id,contract_id,user_id) SELECT company_id,@id,@user FROM users WHERE id=@user",ids);
  await peer.Agent.SetPreferenceAsync("direct");
  var probe=new HistoryProbe();
  var agent=new AgentService(user,f.Db,new ProposalRequestModel(probe));
  async Task<Guid> Search(){
   var chat=await agent.CreateGroupAsync(new(Guid.NewGuid(),"查订单回款与开票",[peer.Id]));
   probe.Plan(new HistoryRequest("search_orders",new{search=d.Number,page=1,invoiceStatus="partial"}),new HistoryRequest("get_order",new{id=d.Id}));
   await agent.SendAsync(chat,Guid.NewGuid(),"查看订单开票");
   return chat;
  }
  var original=await Search();
  Assert.Single(probe.Results[0].GetProperty("items").EnumerateArray());
  Assert.Equal(c.Id,probe.Results[1].GetProperty("detail").GetProperty("settlement").GetProperty("contractId").GetGuid());
  await f.Sql.ExecuteAsync("DELETE FROM document_participants WHERE contract_id=@id AND user_id=@user",ids);
  await Search();
  Assert.Empty(probe.Results[0].GetProperty("items").EnumerateArray());
  Assert.DoesNotContain(c.Number,probe.Results[1].GetRawText());
  Assert.True(Assert.Single((await peer.Agent.GetAsync(original)).Turns).ContentRestricted);
 });
 [PostgreSqlFact]public Task Order_settlement_shared_after_signing_and_scoped_to_both_documents()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var file=await new AttachmentService(user,f.Db).UploadAsync(new(new("order",d.Id),d.Version,Guid.NewGuid(),"其他","",true,true),"payment.pdf",EvidenceBytes("receipt"));
  d=await sales.OrderAsync(d.Id);
  var key=Guid.NewGuid();
  await cash.SaveAsync(Cash(d,130) with{AttachmentId=file},key);
  await cash.SaveAsync(Cash(d,130) with{AttachmentId=file},key);
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(d,100,"001"),Guid.NewGuid()));
  d=await sales.OrderAsync(d.Id);
  await bills.SaveAsync(Bill(d,400,"001"),Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(d,100,"001"),Guid.NewGuid()));
  await bills.SaveAsync(Bill(d,100,"002"),Guid.NewGuid());
  var s=Assert.Single((await sales.PageAsync(new(){InvoiceStatus="partial",CollectionStatus="partial"},true)).Items).Settlement!;
  Assert.Equal(130,s.Received);Assert.Equal(500,s.Invoiced);Assert.Null(s.Overdue);
  Assert.True(await f.Db.RunAsync(async db=>(await db.OrderEndChecksAsync(d.CompanyId,d.Id)).HasSettlementRecords));
  var c=await SignSettlement(f,d,1000);
  Assert.Equal(130,c.Balance!.Received);Assert.Equal(500,c.Invoices!.Invoiced);
  Assert.Equal(c.Id,(await sales.SettlementAsync(d.Id))!.ContractId);
  Assert.Equal(2,(await bills.GetAsync(c.Id))!.Records.Count);
  var transferred=Assert.Single((await cash.GetAsync(c.Id))!.Records);
  Assert.True(transferred.OrderEvidence);Assert.Null(transferred.AttachmentId);
  Assert.Equal(file,await f.Sql.ExecuteScalarAsync<Guid>("SELECT attachment_id FROM contract_receipts WHERE id=@Id",new{transferred.Id}));
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(d,1),Guid.NewGuid()));
  var peer=await GroupUser(f,"sales-only",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("order.receipt.write",DataScope.All)]);
  var limited=new SalesService(new FixedUser(peer.Id),f.Db);
  Assert.Null(await limited.SettlementAsync(d.Id));
  Assert.Null(Assert.Single((await limited.PageAsync(new(),true)).Items).Settlement);
  Assert.Empty((await limited.PageAsync(new(){CollectionStatus="partial"},true)).Items);
 });
 [PostgreSqlFact]public Task Order_settlement_unknown_openings_independent_and_reversible()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  await f.Sql.ExecuteAsync("UPDATE orders SET receipts_verified=false,invoices_verified=false WHERE id=@Id",new{d.Id});
  Assert.Single((await sales.PageAsync(new(){CollectionStatus="unknown",InvoiceStatus="unknown"},true)).Items);
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(d,1),Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(d,1,"1"),Guid.NewGuid()));
  await bills.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="opening",Amount=0},Guid.NewGuid());
  var row=Assert.Single((await bills.GetOrderAsync(d.Id)).Records);
  d=await sales.OrderAsync(d.Id);
  await bills.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="reverse",ReversalOf=row.Id,Note="重新核实"},Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  await cash.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="opening",Amount=30},Guid.NewGuid());
  Assert.Null((await sales.SettlementAsync(d.Id))!.Remaining);
  var c=await SignSettlement(f,d,d.Gross!.Value);
  Assert.Equal(30,c.Balance!.Received);Assert.Null(c.Invoices!.Remaining);
  await bills.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="opening",Amount=100},Guid.NewGuid());
  Assert.Equal(100,(await sales.SettlementAsync(d.Id))!.Invoiced);
 });
 [PostgreSqlFact]public Task Order_settlement_rejects_lower_contract_without_moving_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var bills=new ContractInvoiceService(new FixedUser(f.User),f.Db);
  await bills.SaveAsync(Bill(d,500,"900"),Guid.NewGuid());
  Assert.Contains("已开票", (await Assert.ThrowsAsync<RuleViolation>(()=>SignSettlement(f,d,100))).Message);
  Assert.Equal(500,(await bills.GetOrderAsync(d.Id)).Balance.Invoiced);
 });
 [PostgreSqlFact]public Task Order_settlement_closed_orders_allow_late_payments_with_separate_grants()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  await f.Sql.ExecuteAsync("UPDATE orders SET status='closed',ended_at=now(),ended_by=@user,end_reason='完成',completion_checked=true WHERE id=@Id",new{d.Id,user=f.User});
  var peer=await GroupUser(f,"payments",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("order.receipt.write",DataScope.All)]);
  var user=new FixedUser(peer.Id);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(d,5,"123"),Guid.NewGuid()));
  await cash.SaveAsync(Cash(d,100),Guid.NewGuid());
  d=await new SalesService(user,f.Db).OrderAsync(d.Id);
  Assert.Equal("closed",d.Status);
  var row=Assert.Single((await cash.GetOrderAsync(d.Id)).Records);
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="reverse",ReversalOf=row.Id,Note="更正"},Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(d,d.Gross!.Value),Guid.NewGuid()));
  Assert.Equal(0,(await bills.GetOrderAsync(d.Id)).Balance.Invoiced);
 });
 [PostgreSqlFact]public Task Order_settlement_agent_requires_confirmation_and_lists_both_ledgers()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var plan=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_receipt",new{orderId=d.Id,operation="record",amount=50,receivedDate=BusinessDate.Today,method="银行转账"}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(plan.Proposal));
  Assert.Equal(0,(await sales.SettlementAsync(d.Id))!.Received);
  await plan.Agent.ConfirmAsync(plan.Chat,plan.Proposal.Id,plan.Proposal.Hash);
  var bill=await PrepareSequence(f,("get_order",new{id=d.Id}),("prepare_invoice",new{orderId=d.Id,operation="record",amount=100,issuedDate=BusinessDate.Today,invoiceNumber="0008"}));
  Assert.True(AgentService.RequiresAdjustmentConfirmation(bill.Proposal));
  await bill.Agent.ConfirmAsync(bill.Chat,bill.Proposal.Id,bill.Proposal.Hash);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(50,s!.Received);Assert.Equal(100,s.Invoiced);
 });
}
