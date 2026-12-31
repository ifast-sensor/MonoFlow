using System.Text;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class ContractPrintingTests
{
 [Fact]
 public void Contract_templates_share_the_renderer_and_require_commercial_print_access()
 {
  foreach(var format in new[]{"docx","xlsx"})
  {
   var bytes=TemplateIntakeTests.Sample("contract",format);var structure=new OfficeTemplateInspector().Inspect("contract."+format,bytes);Assert.Empty(structure.Blockers);
   var mapping=TemplateIntakeTests.GoodMapping("contract",structure);mapping.Validate("contract",structure,true);
   var data=TemplateTrialData.Samples("contract")[0];var rendered=new OfficeTemplateRenderer().Render(format,"contract",bytes,mapping,data);
   Assert.Contains("产品销售合同",DocumentPrintTests.Text(rendered));Assert.Contains("113.00",DocumentPrintTests.Text(rendered));Assert.DoesNotContain("SAMPLE_PRIVATE",DocumentPrintTests.Text(rendered));
  }
  var id=Guid.NewGuid();new PrintTarget("contract",id,2).Validate();Assert.Throws<RuleViolation>(()=>new PrintTarget("contract",id,0).Validate());
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"test",true,[new("template.use",DataScope.All),new("contract.view",DataScope.All),new("contract.print",DataScope.All)]);
  Assert.DoesNotContain(DocumentSections.For(actor,ResourceAuthorization.For("contract",new(actor.CompanyId,actor.Id))),t=>t.Path=="contract-files");
  actor=actor with{Grants=actor.Grants.Append(new Grant("contract.amount.read",DataScope.All)).ToArray()};
  Assert.Contains(DocumentSections.For(actor,ResourceAuthorization.For("contract",new(actor.CompanyId,actor.Id))),t=>t.Path=="contract-files"&&t.Label=="附件与打印");
  Assert.NotNull(InternalTabRoutes.Match("contracts/templates"));Assert.Null(InternalTabRoutes.Match($"contracts?order={id}"));
 }

 [Fact]
 public void Shipped_example_can_be_mapped_and_filled_without_unsupported_parts()
 {
  var path=Path.GetFullPath("../../../../../src/MonoFlow.Web/wwwroot/template-examples/sales-contract.docx",AppContext.BaseDirectory);
  var bytes=File.ReadAllBytes(path);var structure=new OfficeTemplateInspector().Inspect("example.docx",bytes);Assert.Empty(structure.Blockers);
  var codes=TemplateFields.For("contract").Select(f=>f.Code).ToHashSet();var mapping=TemplateMapping.Empty(structure);
  foreach(var b in mapping.Bindings){var text=structure.Nodes.Single(n=>n.Key==b.Key).Text;b.Field=codes.Contains(text)?text:"$keep";}
  mapping.RepeatGroup=structure.Nodes.First(n=>n.Text=="item.name").Group;
  foreach(var sample in TemplateTrialData.Samples("contract"))
  {var output=new OfficeTemplateRenderer().Render("docx","contract",bytes,mapping,sample);var text=DocumentPrintTests.Text(output);Assert.Contains("试打签约公司",text);Assert.DoesNotContain("contract.total",text);}
 }

 [PostgreSqlFact]
 public Task Party_snapshots_body_selection_and_approval_preserve_history_and_recheck_permissions()=>DbUpMigrationTests.InDatabase(async cs=>
 {
  await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await DocumentPrintTests.GrantAll(ws,user);
  var parties=new SigningPartyService(current,db);var party=new SigningParty{Label="测试主体",Default=true,Profile=new(){Name="测试签约公司",Address="原地址",Signer="签署人",SignerTitle="经理",BankAccount="TEST-ACCOUNT",BankCode="003071000001"}};
  var key=Guid.NewGuid();await parties.SaveAsync(party,key);Assert.Equal(party.Id,await parties.SaveAsync(party,key));Assert.Single(await parties.ListAsync());party=(await parties.ListAsync(true)).Single();
  var sales=new SalesService(current,db);var cat=new Category{Name="合同产品"};await ws.SaveCategoryAsync(cat);var customer=new Customer{Code="CONTRACT-C",Name="合同客户",AccountName="客户账户",BankName="客户银行",BankAccount="001122",BankCode="003071000002"};await ws.SaveCustomerAsync(customer);var product=new Product{Code="CONTRACT-P",Name="合同产品",CategoryId=cat.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);
  var od=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=2,UnitPrice=100}]};await sales.SaveDirectOrderAsync(od,Guid.NewGuid());var order=await sales.OrderAsync(od.Id);await sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),"联系人","123","地址","PO","",order.Lines.ToDictionary(l=>l.Id,l=>BusinessDate.Today)));order=await sales.OrderAsync(order.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
  var contracts=new ContractService(current,db);var draft=new ContractDraft{OrderId=order.Id,Title="合同测试",Amount=200,Payments=[new(){Label="合同款",Amount=200}]};await contracts.SaveAsync(draft,Guid.NewGuid());var c=await contracts.GetAsync(draft.Id);Assert.Equal(party.Id,c.SigningPartyId);Assert.Equal("原地址",c.SigningParty!.Address);
  var staleParty=new SigningParty{Id=party.Id,Version=party.Version,Label=party.Label,Default=true,Profile=party.Profile};party.Profile=party.Profile with{Address="新地址",BankCode="003071000009"};await parties.SaveAsync(party,Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>parties.SaveAsync(staleParty,Guid.NewGuid()));Assert.Equal("原地址",(await contracts.GetAsync(c.Id)).SigningParty!.Address);
  var renderer=new OfficeTemplateRenderer();var templates=new TemplateService(current,db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(current,db,renderer);var template=await DocumentPrintTests.Publish(templates,trials,"contract","docx");var print=new DocumentPrintService(current,db,renderer);
  var defaults=new TemplateDefaultService(current,db);await defaults.SaveAsync(new(){Kind="contract",Language="zh-CN",PublicationId=template.PublishedId!.Value},Guid.NewGuid());Assert.Equal(template.PublishedId,(await print.GetAsync(new("contract",c.Id,c.Revision))).DefaultPublicationId);
  var command=new GenerateDocumentOutput(new("contract",c.Id,c.Revision),c.Version,template.PublishedId.Value,Guid.NewGuid());var output=await print.GenerateAsync(command);Assert.Equal(output,await print.GenerateAsync(command));var original=(await print.DownloadAsync(output,false)).Data;
  Assert.Equal("原地址",await sql.ExecuteScalarAsync<string>("SELECT snapshot_json::jsonb->'Fields'->>'party.address' FROM document_outputs WHERE id=@output",new{output}));Assert.Equal("draft",(await contracts.GetAsync(c.Id)).Status);Assert.Equal("003071000001",await sql.ExecuteScalarAsync<string>("SELECT snapshot_json::jsonb->'Fields'->>'party.bank_code' FROM document_outputs WHERE id=@output",new{output}));Assert.Equal("003071000002",await sql.ExecuteScalarAsync<string>("SELECT snapshot_json::jsonb->'Fields'->>'customer.bank_code' FROM document_outputs WHERE id=@output",new{output}));Assert.Equal("001122",c.Billing!.Account);
  draft=ContractService.Draft(c);draft.Terms="变更说明";await contracts.SaveAsync(draft,Guid.NewGuid());c=await contracts.GetAsync(c.Id);await Assert.ThrowsAsync<RuleViolation>(()=>contracts.UseOutputAsync(new(c.Id,c.Version,output,Guid.NewGuid())));
  output=await print.GenerateAsync(command with{Version=c.Version,Key=Guid.NewGuid()});var select=new ContractOutputSelection(c.Id,c.Version,output,Guid.NewGuid());await contracts.UseOutputAsync(select);await contracts.UseOutputAsync(select);c=await contracts.GetAsync(c.Id);Assert.Equal(output,c.BodyOutputId);Assert.Equal("draft",c.Status);
  draft=ContractService.Draft(c);draft.Terms="重新核对后的说明";await contracts.SaveAsync(draft,Guid.NewGuid());c=await contracts.GetAsync(c.Id);Assert.Null(c.BodyOutputId);
  output=await print.GenerateAsync(command with{Version=c.Version,Key=Guid.NewGuid()});await contracts.UseOutputAsync(new(c.Id,c.Version,output,Guid.NewGuid()));c=await contracts.GetAsync(c.Id);
  // A generated body must carry the immutable carrier: the editable Word output alone cannot be what "frozen" means.
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"approve"));c=await contracts.GetAsync(c.Id);Assert.Equal("draft",c.Status);Assert.Null(c.ApprovedBodyPdfFileId);
  var carrier=new DocumentPrintService(current,db,renderer,new DocumentPdfRenderer());
  var pinned=await carrier.GenerateAsync(command with{Version=c.Version,Key=Guid.NewGuid(),Pdf=true});var checkOutput=(await carrier.GetAsync(command.Target)).Outputs.Single(o=>o.Id==pinned);Assert.True(checkOutput.State=="ready",checkOutput.Error);await contracts.UseOutputAsync(new(c.Id,c.Version,pinned,Guid.NewGuid()));c=await contracts.GetAsync(c.Id);
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"approve");c=await contracts.GetAsync(c.Id);Assert.Equal(pinned,c.BodyOutputId);Assert.Equal("approved",c.Status);
  Assert.NotNull(c.ApprovedBodyPdfFileId);Assert.Equal("application/pdf",(await contracts.ApprovedBodyPdfAsync(c.Id)).ContentType);
  var approved=c;var approvedBytes=(await carrier.DownloadAsync(pinned,true)).Data;var commercialBefore=await sql.ExecuteScalarAsync<string>("SELECT (to_jsonb(v)-'contact_id'-'contact_name'-'contact_phone'-'contact_email')::text FROM contract_versions v WHERE id=@VersionId",new{c.VersionId});
  var correction=ContractService.Draft(c);correction.Contact=new(null,"周归胜","13800000008","contact@example.test");var correctionKey=Guid.NewGuid();
  await contracts.SaveAsync(correction,correctionKey);await contracts.SaveAsync(correction,correctionKey);c=await contracts.GetAsync(c.Id);
  Assert.Equal(approved.Version+1,c.Version);Assert.Equal("approved",c.Status);Assert.Equal(approved.Revision,c.Revision);Assert.Equal(approved.BodyOutputId,c.BodyOutputId);Assert.Equal(approved.ApprovedBodyPdfFileId,c.ApprovedBodyPdfFileId);Assert.Equal(correction.Contact,c.BusinessContact);
  Assert.Equal(commercialBefore,await sql.ExecuteScalarAsync<string>("SELECT (to_jsonb(v)-'contact_id'-'contact_name'-'contact_phone'-'contact_email')::text FROM contract_versions v WHERE id=@VersionId",new{c.VersionId}));Assert.Equal(approvedBytes,(await carrier.DownloadAsync(pinned,true)).Data);
  Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.contact' AND resource_id=@Id",new{c.Id}));
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(correction,Guid.NewGuid()));
  foreach(var change in new Action<ContractDraft>[] {d=>d.Terms="changed",d=>d.Amount=201,d=>d.CounterpartySigner="其他签署人",d=>d.RefreshSigningParty=true,d=>d.Payments[0].Amount=199,d=>d.Billing=new(){Address="新开票地址"}})
  {var blocked=ContractService.Draft(c);blocked.Contact=new(null,"另一个联系人","123","");change(blocked);await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(blocked,Guid.NewGuid()));}
  var foreignCustomer=new Customer{Code="CONTACT-OTHER",Name="其他客户",Contacts=[new(){Name="其他客户联系人"}]};await ws.SaveCustomerAsync(foreignCustomer);var wrongContact=ContractService.Draft(c);wrongContact.Contact=ContactSnapshot.From(foreignCustomer.Contacts[0]);await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(wrongContact,Guid.NewGuid()));
  Assert.Equal(c.Version,(await contracts.GetAsync(c.Id)).Version);
  var later=await print.GenerateAsync(command with{Version=c.Version,Key=Guid.NewGuid()});Assert.NotEqual(pinned,later);Assert.Equal(pinned,(await contracts.GetAsync(c.Id)).BodyOutputId);await Assert.ThrowsAsync<RuleViolation>(()=>contracts.UseOutputAsync(new(c.Id,c.Version,later,Guid.NewGuid())));
  var titleDraft=ContractService.Draft(c);titleDraft.Title="更正后的业务标题";
  await contracts.SaveAsync(titleDraft,Guid.NewGuid());c=await contracts.GetAsync(c.Id);
  Assert.Equal("approved",c.Status);Assert.True(c.BodyTitleNeedsReview);Assert.Equal(pinned,c.BodyOutputId);
  Assert.Equal(approved.ApprovedBodyPdfFileId,c.ApprovedBodyPdfFileId);Assert.Equal(approvedBytes,(await carrier.DownloadAsync(pinned,true)).Data);
  await Assert.ThrowsAsync<RuleViolation>(()=>contracts.UseOutputAsync(new(c.Id,c.Version,later,Guid.NewGuid())));
  Assert.Contains("标题已更新",(await Assert.ThrowsAsync<RuleViolation>(()=>contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today),"sign"))).Message);
  var correctedOutput=await carrier.GenerateAsync(command with{Version=c.Version,Key=Guid.NewGuid(),Pdf=true});
  var outputPreview=await db.RunAsync(async w=>await ContractService.PreviewOutputWithinAsync(w,await w.ActorAsync(user),new(c.Id,c.Version,correctedOutput,Guid.Empty)));
  Assert.Equal(correctedOutput,outputPreview.OutputId);Assert.Equal(pinned,(await contracts.GetAsync(c.Id)).BodyOutputId);
  await contracts.UseOutputAsync(new(c.Id,c.Version,correctedOutput,Guid.NewGuid()));c=await contracts.GetAsync(c.Id);
  Assert.False(c.BodyTitleNeedsReview);Assert.Equal(approved.ApprovedBodyPdfFileId,c.ApprovedBodyPdfFileId);
  var signed=await new AttachmentService(current,db).UploadAsync(new(new("contract",c.Id,c.VersionId),c.Version,Guid.NewGuid(),"签署件","",true,true),"signed.pdf",new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.7 signed")));
  c=await contracts.GetAsync(c.Id);await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid(),SignedDate:BusinessDate.Today,FileId:signed),"sign");c=await contracts.GetAsync(c.Id);
  titleDraft=ContractService.Draft(c);titleDraft.Title="签署后不可覆盖";await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(titleDraft,Guid.NewGuid()));
  var restricted=new RoleInfo{Name="合同金额不可见",Grants=[new("template.use",DataScope.All),new("contract.view",DataScope.All),new("contract.print",DataScope.All)]};await ws.SaveRoleAsync(restricted);var reader=new UserEdit{Login="contract-reader",Name="受限",Password="long-test-password",Roles=[restricted.Id]};await ws.SaveUserAsync(reader);var denied=new DocumentPrintService(new FixedUser(reader.Id),db,renderer);await Assert.ThrowsAsync<RuleViolation>(()=>denied.DownloadAsync(pinned,true));await Assert.ThrowsAsync<RuleViolation>(()=>new SigningPartyService(new FixedUser(reader.Id),db).ListAsync());
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractService(new FixedUser(reader.Id),db).ApprovedBodyPdfAsync(c.Id));
  await contracts.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"revise");var revision=await contracts.GetAsync(c.Id);Assert.Equal(2,revision.Revision);Assert.Null(revision.BodyOutputId);Assert.Null(revision.ApprovedBodyPdfFileId);Assert.Equal("原地址",revision.SigningParty!.Address);Assert.Equal(original,(await print.DownloadAsync((await print.GetAsync(new("contract",c.Id,1))).Outputs.Last().Id,false)).Data);
  Assert.Equal("application/pdf",(await contracts.ApprovedBodyPdfAsync(c.Id,1)).ContentType);
  draft=ContractService.Draft(revision);draft.RefreshSigningParty=true;await contracts.SaveAsync(draft,Guid.NewGuid());revision=await contracts.GetAsync(c.Id);Assert.Equal("新地址",revision.SigningParty!.Address);Assert.Equal("原地址",(await contracts.GetAsync(c.Id,1)).SigningParty!.Address);
  var attachments=new AttachmentService(current,db);var file=await attachments.UploadAsync(new(new("contract",c.Id,revision.VersionId),revision.Version,Guid.NewGuid(),"合同正文","",true,true),"body.pdf",new MemoryStream(Encoding.UTF8.GetBytes("%PDF-1.7 body")));revision=await contracts.GetAsync(c.Id);
  await contracts.ActAsync(new(c.Id,revision.Version,Guid.NewGuid(),FileId:file),"approve");revision=await contracts.GetAsync(c.Id);Assert.Equal(file,revision.ApprovedBodyFileId);Assert.Null(revision.BodyOutputId);
  // An uploaded PDF original is its own immutable carrier, so it is pinned too and served off the same endpoint.
  Assert.NotNull(revision.ApprovedBodyPdfFileId);Assert.Equal((await attachments.DownloadAsync(file,false)).FileId,(await contracts.ApprovedBodyPdfAsync(c.Id)).FileId);
  await Assert.ThrowsAsync<RuleViolation>(()=>attachments.RemoveAsync(new(file,revision.Version,Guid.NewGuid(),"尝试移除")));Assert.Equal("approved",(await contracts.GetAsync(c.Id)).Status);
  var other=new SigningParty{Label="备用主体",Default=true,Profile=new(){Name="备用公司"}};await parties.SaveAsync(other,Guid.NewGuid());Assert.Single(await parties.ListAsync(),p=>p.Default);party=(await parties.ListAsync(true)).Single(p=>p.Id==party.Id);party.Active=false;await parties.SaveAsync(party,Guid.NewGuid());Assert.DoesNotContain(await parties.ListAsync(),p=>p.Id==party.Id);Assert.Equal("新地址",(await contracts.GetAsync(c.Id)).SigningParty!.Address);
 });
 sealed class Analyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken t)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
