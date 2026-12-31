using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using MonoFlow.Web;
using MonoFlow.Web.Components.Contracts;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static async Task<(SalesDocument Order,Contract Contract)> SharedSettlement(Fixture f,decimal received=130,decimal contractTotal=1000)
 {
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var d=await SettlementOrder(f);
  var file=await new AttachmentService(user,f.Db).UploadAsync(new(new("order",d.Id),d.Version,Guid.NewGuid(),"其他","",true,true),"payment.pdf",EvidenceBytes("payment"));
  d=await sales.OrderAsync(d.Id);
  await new ContractReceiptService(user,f.Db).SaveAsync(Cash(d,received) with{AttachmentId=file,ReferenceNo="A1"},Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  await new ContractInvoiceService(user,f.Db).SaveAsync(Bill(d,400,"001"),Guid.NewGuid());
  return (d,await SignSettlement(f,d,contractTotal));
 }

 static async Task<WorkspaceService> SettlementDeleter(Fixture f)
 {
  var peer=await GroupUser(f,"settlement-delete",[new("order.view",DataScope.All),new("contract.view",DataScope.All),new(DeleteKinds.SpecialDeletePermission,DataScope.All)]);
  return new(new FixedUser(peer.Id),f.Db);
 }

 static async Task DeleteSettlementDocument(WorkspaceService ws,string kind,Guid id,long version)
 {
  DeleteItem item=new(id,version);
  var preview=Assert.Single(await ws.PreviewDeleteAsync(kind,[item],true));
  Assert.True(preview.Allowed,preview.Reason);
  Assert.True(preview.AdminDelete);
  await ws.DeleteAsync(kind,[item],new Dictionary<Guid,string>{{id,preview.Action}},"误建单据",true);
 }

 [PostgreSqlFact]
 public Task Order_settlement_special_contract_deletion_restores_rows_and_prevents_duplicates()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var original=Assert.Single((await cash.GetAsync(c.Id))!.Records);
  var before=await sales.OrderAsync(d.Id);
  var ws=await SettlementDeleter(f);
  await DeleteSettlementDocument(ws,"contract",c.Id,c.Version);
  var after=await sales.OrderAsync(d.Id);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Null(s!.ContractId);
  Assert.Equal(130,s.Received);
  Assert.Equal(400,s.Invoiced);
  Assert.Equal(after.Gross,s.Gross);
  Assert.True(after.Version>before.Version);
  var restored=Assert.Single((await cash.GetOrderAsync(d.Id)).Records);
  Assert.Equal(original.Id,restored.Id);
  Assert.NotNull(restored.AttachmentId);
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(after,130) with{ReferenceNo="A1"},Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(after,400,"001"),Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(before,1),Guid.NewGuid()));
  var replacement=await SignSettlement(f,after,1100);
  Assert.Equal(130,replacement.Balance!.Received);
  Assert.Equal(400,replacement.Invoices!.Invoiced);
  Assert.Equal(original.Id,Assert.Single((await cash.GetAsync(replacement.Id))!.Records).Id);
 });

 [PostgreSqlFact]
 public Task Order_settlement_special_order_deletion_preserves_contract_and_original_evidence()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f);
  var user=new FixedUser(f.User);
  var ws=await SettlementDeleter(f);
  var order=await new SalesService(user,f.Db).OrderAsync(d.Id);
  await DeleteSettlementDocument(ws,"order",d.Id,order.Version);
  var contracts=new ContractService(user,f.Db);
  c=await contracts.GetAsync(c.Id);
  Assert.Null(await contracts.SourceOrderLinkAsync(d.Id));
  Assert.Equal(130,c.Balance!.Received);
  Assert.Equal(400,c.Invoices!.Invoiced);
  await DeleteSettlementDocument(ws,"contract",c.Id,c.Version);
  Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE resource_id IN (@o,@c) AND action IN ('order.delete','contract.delete') AND details::jsonb->>'admin'='true'",new{o=d.Id,c=c.Id}));
  Assert.Equal(130,await f.Sql.ExecuteScalarAsync<decimal>("SELECT (records->'receipts'->0->>'amount')::numeric FROM document_deletion_evidence WHERE document_id=@Id",new{c.Id}));
  await VerifySettlementEvidenceFile(f,d.Id);
 });

 static async Task VerifySettlementEvidenceFile(Fixture f,Guid id)
 {
  var file=await f.Sql.ExecuteScalarAsync<Guid>("SELECT (records->'attachments'->0->>'file_id')::uuid FROM document_deletion_evidence WHERE document_id=@id AND evidence_kind IN ('order','contract')",new{id});
  Assert.NotEqual(Guid.Empty,file);
  var original=await File.ReadAllBytesAsync(f.Db.Files.PathFor(file));
  await f.Sql.ExecuteAsync("UPDATE stored_files SET cleanup_after=now()-interval '1 day' WHERE id=@file",new{file});
  await new FileCleanupService(f.Db).SweepAsync();
  Assert.Equal(original,await File.ReadAllBytesAsync(f.Db.Files.PathFor(file)));
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT EXISTS(SELECT FROM stored_files WHERE id=@file)",new{file}));
 }

 [PostgreSqlFact]
 public Task Order_settlement_special_order_deletion_archives_both_ledgers_and_reversals()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var d=await SettlementOrder(f);
  await cash.SaveAsync(Cash(d,130),Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  await bills.SaveAsync(Bill(d,400,"001"),Guid.NewGuid());
  var row=Assert.Single((await bills.GetOrderAsync(d.Id)).Records);
  d=await sales.OrderAsync(d.Id);
  await bills.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="reverse",ReversalOf=row.Id,Note="错票"},Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  Assert.False(Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(d.Id,d.Version)])).Allowed);
  var ws=await SettlementDeleter(f);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("order",[new(d.Id,d.Version)],null," ",true));
  await DeleteSettlementDocument(ws,"order",d.Id,d.Version);
  await Assert.ThrowsAsync<RuleViolation>(()=>sales.OrderAsync(d.Id));
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("""
   SELECT jsonb_array_length(records->'receipts')=1 AND jsonb_array_length(records->'invoices')=2
     AND EXISTS(SELECT FROM jsonb_array_elements(records->'invoices') i WHERE (i->>'reversal_of')::uuid=@original)
   FROM document_deletion_evidence WHERE document_id=@Id AND evidence_kind='order'
   """,new{d.Id,original=row.Id}));
 });

 [PostgreSqlFact]
 public Task Order_settlement_reversals_require_contract_grants_and_survive_revision()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f,130);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var contracts=new ContractService(user,f.Db);
  var ri=Assert.Single((await bills.GetAsync(c.Id))!.Records).Id;
  var rr=Assert.Single((await cash.GetAsync(c.Id))!.Records).Id;
  var peer=await GroupUser(f,"review-order",[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("order.invoice.reverse",DataScope.All),new("order.receipt.reverse",DataScope.All),new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All)]);
  var peerUser=new FixedUser(peer.Id);
  var reverseCash=new ContractReceiptInput{ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=rr,Note="测试"};
  var reverseBill=new ContractInvoiceInput{ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=ri,Note="测试"};
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractReceiptService(peerUser,f.Db).SaveAsync(reverseCash,Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractInvoiceService(peerUser,f.Db).SaveAsync(reverseBill,Guid.NewGuid()));
  await cash.SaveAsync(reverseCash,Guid.NewGuid());
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(0,s!.Received); Assert.Equal(400,s.Invoiced);
  c=await contracts.GetAsync(c.Id);
  await bills.SaveAsync(reverseBill with{Version=c.Version},Guid.NewGuid());
  s=await sales.SettlementAsync(d.Id);
  Assert.Equal(0,s!.Invoiced); Assert.Equal(0,s.Received);
  c=await contracts.GetAsync(c.Id);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"revise");
  s=await sales.SettlementAsync(d.Id);
  Assert.Equal(c.Id,s!.ContractId); Assert.Equal(1,s.Revision);
  Assert.Equal(1000,s.Gross);
 });

 [PostgreSqlFact]
 public Task Order_settlement_rejects_signing_below_receipts_without_moving_history()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  await cash.SaveAsync(Cash(d,130),Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  Assert.Contains("已回款", (await Assert.ThrowsAsync<RuleViolation>(()=>SignSettlement(f,d,100))).Message);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Null(s!.ContractId); Assert.Equal(130,s.Received);
 });

 [PostgreSqlFact]
 public Task Order_settlement_archived_reversal_requires_review_on_order()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f,1000);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var contracts=new ContractService(user,f.Db);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()){SettlementChecked=true},"archive");
  c=await contracts.GetAsync(c.Id);
  var rr=Assert.Single((await cash.GetAsync(c.Id))!.Records).Id;
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(1000,s!.Received); Assert.Equal(400,s.Invoiced);
  await cash.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=rr,Note="测试"},Guid.NewGuid());
  s=await sales.SettlementAsync(d.Id);
  Assert.Equal(0,s!.Received); Assert.Equal(400,s.Invoiced);Assert.True(s.SettlementReviewRequired);
  Assert.Single((await sales.PageAsync(new(){CollectionStatus="review"},true)).Items);
 });

 [PostgreSqlFact]
 public Task Order_settlement_contract_entries_return_with_overages_and_can_be_corrected()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f,130,1500);
  var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var sales=new SalesService(user,f.Db);
  var cash=new ContractReceiptService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  var file=await new AttachmentService(user,f.Db).UploadAsync(new(new("contract",c.Id,c.VersionId),c.Version,Guid.NewGuid(),"其他","",true,true),"invoice.pdf",EvidenceBytes("invoice"));
  c=await contracts.GetAsync(c.Id);
  await bills.SaveAsync(InvoiceEntry(c,800,"002") with{AttachmentId=file},Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  await cash.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=1100,Method="银行转账",ReceivedDate=BusinessDate.Today},Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  await DeleteSettlementDocument(await SettlementDeleter(f),"contract",c.Id,c.Version);
  d=await sales.OrderAsync(d.Id);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(-100,s!.Outstanding);
  Assert.Equal(-70,s.Remaining);
  Assert.Equal("回款超额",s.Balance.Status);
  Assert.Equal("开票超额",s.Invoices.Status);
  await Assert.ThrowsAsync<RuleViolation>(()=>cash.SaveAsync(Cash(d,1),Guid.NewGuid()));
  await Assert.ThrowsAsync<RuleViolation>(()=>bills.SaveAsync(Bill(d,1,"003"),Guid.NewGuid()));
  var bill=(await bills.GetOrderAsync(d.Id)).Records.Single(i=>i.InvoiceNumber=="002");
  Assert.Null(bill.AttachmentId);
  Assert.True(await f.Sql.ExecuteScalarAsync<bool>("""
   SELECT EXISTS(SELECT FROM document_deletion_files f JOIN document_deletion_evidence e
    USING(company_id,document_id,evidence_kind) CROSS JOIN LATERAL jsonb_array_elements(e.records->'invoices') i
    WHERE f.document_id=@id AND f.attachment_id=@file AND (i->>'id')::uuid=@row AND (i->>'attachment_id')::uuid=@file)
   """,new{id=c.Id,file,row=bill.Id}));
  await bills.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="reverse",ReversalOf=bill.Id,Note="开票有误"},Guid.NewGuid());
  d=await sales.OrderAsync(d.Id);
  var payment=(await cash.GetOrderAsync(d.Id)).Records.Single(r=>r.Amount==1100);
  await cash.SaveAsync(new(){OrderId=d.Id,Version=d.Version,Operation="reverse",ReversalOf=payment.Id,Note="回款有误"},Guid.NewGuid());
  s=await sales.SettlementAsync(d.Id);
  Assert.Equal(130,s!.Received);
  Assert.Equal(400,s.Invoiced);
 });

 [PostgreSqlFact]
 public Task Order_settlement_return_preserves_unknown_openings_reversals_and_rollback()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var d=await SettlementOrder(f);
  var user=new FixedUser(f.User);
  var sales=new SalesService(user,f.Db);
  var bills=new ContractInvoiceService(user,f.Db);
  await f.Sql.ExecuteAsync("UPDATE orders SET receipts_verified=false,invoices_verified=false WHERE id=@Id",new{d.Id});
  var c=await SignSettlement(f,d,1000);
  var contracts=new ContractService(user,f.Db);
  await bills.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="opening",Amount=0},Guid.NewGuid());
  c=await contracts.GetAsync(c.Id);
  var row=Assert.Single((await bills.GetAsync(c.Id))!.Records);
  await bills.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Operation="reverse",ReversalOf=row.Id,Note="重新核实"},Guid.NewGuid());
  var ws=await SettlementDeleter(f);
  await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("contract",[new(c.Id,c.Version)],null,"旧版本",true));
  Assert.Equal(c.Id,(await sales.SettlementAsync(d.Id))!.ContractId);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_deletion_evidence WHERE document_id=@Id",new{c.Id}));
  c=await contracts.GetAsync(c.Id);
  await DeleteSettlementDocument(ws,"contract",c.Id,c.Version);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Null(s!.ContractId);
  Assert.Null(s.Remaining);
  Assert.Null(s.Received);
  var rows=(await bills.GetOrderAsync(d.Id)).Records;
  Assert.Equal(2,rows.Count);
  Assert.Contains(rows,i=>i.ReversalOf==row.Id);
 });

 [PostgreSqlFact]
 public Task Order_settlement_overage_panels_show_correction_instead_of_new_entries()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f,1100,1500);
  var user=new FixedUser(f.User);
  var receipts=new ContractReceiptService(user,f.Db);
  await receipts.SaveAsync(new(){ContractId=c.Id,Version=c.Version,Amount=100,Method="银行转账",ReceivedDate=BusinessDate.Today},Guid.NewGuid());
  c=await new ContractService(user,f.Db).GetAsync(c.Id);
  var invoices=new ContractInvoiceService(user,f.Db);
  await invoices.SaveAsync(InvoiceEntry(c,800,"002"),Guid.NewGuid());
  c=await new ContractService(user,f.Db).GetAsync(c.Id);
  await DeleteSettlementDocument(await SettlementDeleter(f),"contract",c.Id,c.Version);
  d=await new SalesService(user,f.Db).OrderAsync(d.Id);
  using var text=new UiText(null!,null!,new LanguageNotifications(),new InvoiceJs(),NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(invoices)
   .AddSingleton(receipts).AddSingleton<IJSRuntime>(new InvoiceJs()).BuildServiceProvider();
  await using var renderer=new HtmlRenderer(services,NullLoggerFactory.Instance);
  var args=ParameterView.FromDictionary(new Dictionary<string,object?>{["Order"]=d,["Actor"]=await f.Workspace.MeAsync()});
  async Task<string> Render<T>() where T:IComponent=>await renderer.Dispatcher.InvokeAsync(async()=>
   System.Net.WebUtility.HtmlDecode((await renderer.RenderComponentAsync<T>(args)).ToHtmlString()));
  var cash=await Render<ContractReceiptPanel>();
  var bills=await Render<ContractInvoicePanel>();
  Assert.Contains("回款超额",cash);
  Assert.Contains("开票超额",bills);
  Assert.Contains(">冲销</button>",cash);
  Assert.Contains(">冲销</button>",bills);
  Assert.DoesNotContain(">登记回款</button>",cash);
  Assert.DoesNotContain(">登记开票</button>",bills);
 });

 [PostgreSqlFact]
 public Task Order_settlement_audit_failure_rolls_back_deletion_and_transfer()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var (d,c)=await SharedSettlement(f);
  var sales=new SalesService(new FixedUser(f.User),f.Db);
  var before=await sales.OrderAsync(d.Id);
  var ws=await SettlementDeleter(f);
  // Fail the final deletion audit, after the order has taken back the rows.
  await f.Sql.ExecuteAsync("""
   CREATE FUNCTION fail_contract_deletion() RETURNS trigger LANGUAGE plpgsql AS $$
   BEGIN RAISE EXCEPTION 'test rollback' USING ERRCODE='23514'; END $$;
   CREATE TRIGGER fail_contract_deletion BEFORE INSERT ON audit_log FOR EACH ROW
    WHEN (NEW.action='contract.delete') EXECUTE FUNCTION fail_contract_deletion();
   """);
  await Assert.ThrowsAsync<RuleViolation>(()=>DeleteSettlementDocument(ws,"contract",c.Id,c.Version));
  Assert.Equal(before.Version,(await sales.OrderAsync(d.Id)).Version);
  var s=await sales.SettlementAsync(d.Id);
  Assert.Equal(c.Id,s!.ContractId);
  Assert.Equal(130,s.Received);
  Assert.Equal(400,s.Invoiced);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_deletion_evidence WHERE document_id=@Id",new{c.Id}));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.settlement.restore' AND resource_id=@Id",new{d.Id}));
  await f.Sql.ExecuteAsync("DROP TRIGGER fail_contract_deletion ON audit_log");
  await DeleteSettlementDocument(ws,"contract",c.Id,c.Version);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.settlement.restore' AND resource_id=@Id",new{d.Id}));
 });
}
