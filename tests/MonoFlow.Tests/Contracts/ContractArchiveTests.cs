using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static MemoryStream ArchivePdf()=>new(Encoding.ASCII.GetBytes("%PDF-1.7 archive-original"));
 [PostgreSqlFact]public Task Direct_contract_archive_is_atomic_idempotent_and_preserves_original_without_order_or_approval()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var service=new ContractService(new FixedUser(f.User),f.Db);var input=new ContractArchiveInput{CustomerId=f.Customer,Title="测试客户 · 技术协议"};var key=Guid.NewGuid();
  await service.ArchiveAsync(input,key,"协议.pdf",ArchivePdf());await service.ArchiveAsync(input,key,"协议.pdf",ArchivePdf());
  var c=await service.GetAsync(input.Id);Assert.True(c.DirectArchive);Assert.Null(c.Amount);Assert.Equal("archived",c.Status);Assert.Empty(c.Lines);Assert.Empty(c.Payments);Assert.Null(c.SignedDate);Assert.Null(c.SignedFileId);Assert.Null(c.ApprovedBodyFileId);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_jobs"));
  var attachments=new AttachmentService(new FixedUser(f.User),f.Db);var file=Assert.Single(await attachments.ListAsync(new("contract",c.Id)));Assert.Equal(ArchivePdf().ToArray(),(await attachments.DownloadAsync(file.Id)).Data);
  Assert.Contains((await service.PageAsync(new())).Items,x=>x.Id==c.Id);
  Assert.Empty(await new DocumentFlowService(new FixedUser(f.User),f.Db).GetAvailableActionsAsync(new("contract",c.Id)));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ActAsync(new(c.Id,c.Version,Guid.NewGuid()),"revise"));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ArchiveAsync(new(){CustomerId=f.Customer,Title="重复"},Guid.NewGuid(),"另一个名字.pdf",ArchivePdf()));
  await Assert.ThrowsAsync<RuleViolation>(()=>service.ArchiveAsync(new(){CustomerId=f.Customer,Title="坏文件"},Guid.NewGuid(),"bad.pdf",new MemoryStream([1,2,3])));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  var viewer=await GroupUser(f,"contract-archive-reader",[new("contract.view",DataScope.All),new("contract.amount.read",DataScope.All),new("contract.attachment.read",DataScope.All)]);
  Assert.NotEmpty((await new AttachmentService(new FixedUser(viewer.Id),f.Db).DownloadAsync(file.Id)).Data);
  await Assert.ThrowsAsync<RuleViolation>(()=>new ContractService(new FixedUser(viewer.Id),f.Db).ArchiveAsync(new(){CustomerId=f.Customer,Title="无写权限"},Guid.NewGuid(),"协议.pdf",ArchivePdf()));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN(SELECT role_id FROM user_roles WHERE user_id=@id) AND permission='contract.amount.read'",new{id=viewer.Id});
  await Assert.ThrowsAsync<RuleViolation>(()=>new AttachmentService(new FixedUser(viewer.Id),f.Db).DownloadAsync(file.Id));
 });
 [PostgreSqlFact]public Task Direct_archive_number_correction_preserves_the_original_and_version()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var current=new FixedUser(f.User);
  var contracts=new ContractService(current,f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="已归档协议",ExternalNumber="OLD"},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var service=new DocumentCorrectionService(current,f.Db);
  var document=await service.GetAsync("contract",id);
  Assert.True(document.HistoricalArchive);
  Assert.Equal("OLD",document.ContractOptions!.ExternalNumber);
  var input=new DocumentCorrectionInput{Kind="contract",Id=id,Version=document.Version,ExternalNumber="ARCH-07",Reason="核对原件首页"};
  await service.SaveAsync(input,await service.PreviewAsync(input),Guid.NewGuid());
  var saved=await contracts.GetAsync(id);
  Assert.Equal("ARCH-07",saved.ExternalNumber);
  Assert.Equal(document.VersionId,saved.VersionId);
  Assert.Equal("archived",saved.Status);
  Assert.Null(saved.OrderId);
  Assert.Empty(saved.Lines);
  Assert.Equal(ArchivePdf().ToArray(),await HistoricalArchiveOriginal(f,id));
 });
 [PostgreSqlFact]public Task Historical_archive_lines_follow_the_original_without_changing_the_agreed_total()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var current=new FixedUser(f.User);
  var contracts=new ContractService(current,f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="历史设备合同",Amount=5000m},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var original=await contracts.GetAsync(id);
  Assert.True(original.DirectArchive);Assert.Equal(5000m,original.Amount);Assert.Empty(original.Lines);Assert.Equal("archived",original.Status);
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var service=new DocumentCorrectionService(current,f.Db);var lineId=Guid.NewGuid();
  async Task<DocumentCorrectionInput> Input(Action<DocumentCorrectionEdit> change)
  {
   var document=await service.GetAsync("contract",id);
   var input=new DocumentCorrectionInput{Kind="contract",Id=id,Version=document.Version,Reason="按历史合同原件补录标的"};var edit=new DocumentCorrectionEdit{LineId=lineId};change(edit);input.Lines.Add(edit);return input;
  }
  async Task Save(DocumentCorrectionInput input,int audits)
  {
   var preview=await service.PreviewAsync(input);var changed=Assert.Single(preview.Documents);
   Assert.True(changed.HistoricalArchive);Assert.Null(changed.Amount);Assert.Null(changed.Totals);
   await service.SaveAsync(input,preview,Guid.NewGuid());
   var saved=await contracts.GetAsync(id);
   Assert.Equal(5000m,saved.Amount);Assert.Equal("archived",saved.Status);Assert.Null(saved.OrderId);Assert.Equal(original.VersionId,saved.VersionId);
   Assert.Equal(ArchivePdf().ToArray(),await HistoricalArchiveOriginal(f,id));
   Assert.Equal(audits,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.correction' AND resource_id=@id",new{id}));
  }
  var first=await Input(edit=>{edit.Add=true;edit.ProductId=f.Product;edit.SpecificationId=sku.Id;edit.SpecificationVersion=sku.Version;edit.Quantity=2;});
  var firstPreview=await service.PreviewAsync(first);var firstLine=Assert.Single(Assert.Single(firstPreview.Documents).Lines);
  Assert.True(firstLine.Added);Assert.Equal(PricingCalculator.UnrecordedPriceSource,firstLine.Commercial!.PriceSource);Assert.Null(firstLine.Commercial.Gross);
  await Save(first,1);
  var afterQuantity=await contracts.GetAsync(id);var quantityLine=Assert.Single(afterQuantity.Lines);
  Assert.Equal(2m,quantityLine.Quantity);Assert.Equal(PricingCalculator.UnrecordedPriceSource,quantityLine.PriceSource);Assert.Null(quantityLine.Gross);Assert.Null(quantityLine.UnitPrice);

  await Save(await Input(edit=>edit.UnitPrice=0m),2);
  var explicitZero=Assert.Single((await contracts.GetAsync(id)).Lines);
  Assert.Equal("manual",explicitZero.PriceSource);Assert.Equal(0m,explicitZero.UnitPrice);Assert.Null(explicitZero.TaxRate);Assert.Null(explicitZero.DiscountPercent);
  await Save(await Input(edit=>edit.UnitPrice=100m),3);
  var partial=Assert.Single((await contracts.GetAsync(id)).Lines);
  Assert.Equal(100m,partial.UnitPrice);Assert.Null(partial.TaxRate);Assert.Null(partial.DiscountPercent);Assert.Null(partial.Gross);

  var priced=await Input(edit=>{edit.UnitPrice=100m;edit.TaxRate=13m;edit.DiscountPercent=0m;});
  var pricedPreview=await service.PreviewAsync(priced);var pricedLine=Assert.Single(Assert.Single(pricedPreview.Documents).Lines);
  Assert.Equal("manual",pricedLine.Commercial!.PriceSource);Assert.Equal(226m,pricedLine.Commercial.Gross);
  await Save(priced,4);
  Assert.Equal(226m,Assert.Single((await contracts.GetAsync(id)).Lines).Gross);

  await Save(await Input(edit=>edit.Quantity=3m),5);
  var changedQuantity=Assert.Single((await contracts.GetAsync(id)).Lines);
  Assert.Equal(3m,changedQuantity.Quantity);Assert.Equal(339m,changedQuantity.Gross);Assert.Equal("manual",changedQuantity.PriceSource);

  await Save(await Input(edit=>{edit.GrossUnitPrice=113m;edit.ClearFields=["taxRate"]; }),6);
  var inclusive=Assert.Single((await contracts.GetAsync(id)).Lines);
  Assert.Equal(113m,inclusive.GrossUnitPrice);Assert.Null(inclusive.UnitPrice);Assert.Null(inclusive.Net);Assert.Equal(339m,inclusive.Gross);
  await Save(await Input(edit=>edit.ClearFields=["price"]),7);
  var cleared=Assert.Single((await contracts.GetAsync(id)).Lines);
  Assert.Null(cleared.UnitPrice);Assert.Null(cleared.GrossUnitPrice);Assert.Null(cleared.Gross);Assert.Equal(0m,cleared.DiscountPercent);
  await Save(await Input(edit=>edit.Remove=true),8);
  Assert.Empty((await contracts.GetAsync(id)).Lines);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contract_versions WHERE contract_id=@id AND status<>'archived'",new{id}));
 });
 [Fact]public void Contract_tool_descriptions_default_to_sales_and_reserve_history_for_explicit_requests()
 {
  var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"管理员",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray());
  var tools=AgentService.AvailableTools(actor,stateActions:false,artifacts:false).ToDictionary(t=>t.Name);
  var archive=tools["prepare_contract_archive"].Description;
  Assert.Contains("明确要求历史备查、不管理履约",archive);Assert.Contains("单说“归档”“旧合同”",archive);Assert.Contains("已有主合同就用附件工具补原件",archive);Assert.Contains("只有订单就基于该订单用 prepare_contract",archive);Assert.Contains("原件上明确的合同单据日期",archive);Assert.Contains("date",tools["prepare_contract_archive"].Schema.GetProperty("required").EnumerateArray().Select(v=>v.GetString()));Assert.Contains("ownerId",tools["prepare_contract_archive"].Schema.GetProperty("properties").EnumerateObject().Select(v=>v.Name));
  var contract=tools["prepare_contract"].Description;
  Assert.Contains("默认准备关联销售订单的合同",contract);Assert.Contains("明确要求历史备查、不管理履约",contract);Assert.Contains("两者都没有且资料齐全就先准备订单草稿",contract);
  var remote=AgentAccessBusiness.RegisteredTools.ToDictionary(t=>t.Name);
  Assert.Contains("默认保存关联销售订单的合同",remote["save_contract"].Description);
  Assert.Contains("明确要求历史备查、不管理履约",remote["archive_contract"].Description);
  Assert.Contains("保存后可按原件补录标的",remote["archive_contract"].Description);
 }
 [Fact]public void Mcp_correction_tools_describe_archived_contacts_and_their_fields()
 {
  var tools=AgentAccessBusiness.RegisteredTools.ToDictionary(t=>t.Name);
  var preview=tools["preview_document_correction"];
  Assert.Contains("已归档合同",preview.Description);
  var contact=preview.Schema.GetProperty("properties").GetProperty("contact");
  Assert.Contains("省略保留",contact.GetProperty("description").GetString());
  var fields=contact.GetProperty("properties");
  foreach(var (field,meaning) in new[]{("name","姓名"),("phone","电话"),("email","邮箱")})
   Assert.Contains(meaning,fields.GetProperty(field).GetProperty("description").GetString());
  Assert.Contains("版本",tools["get_document_correction"].Description);
  Assert.Contains("预览",tools["save_document_correction"].Schema.GetProperty("properties").GetProperty("previewHash").GetProperty("description").GetString());
 }
 [PostgreSqlFact]public Task Xiaoyi_historical_archive_adds_quantity_only_line_through_shared_correction()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var contracts=new ContractService(current,f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="小易补录历史合同",Amount=5000m},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var prepared=await PrepareSequence(f,("get_contract",new{id}),("search_sales_skus",new{search=sku.Code,page=1,includePrices=false}),("prepare_contract_update",new{contractId=id,correction=true,reason="按原件补录标的",changes=new{lineChanges=new[]{new{operation="add",productId=f.Product,specificationId=sku.Id,quantity=2}}}}));
  var preview=System.Text.Json.JsonSerializer.Deserialize<DocumentCorrectionPreview>(prepared.Proposal.PreviewJson)!;var changed=Assert.Single(preview.Documents);
  Assert.True(changed.HistoricalArchive);Assert.Null(changed.Amount);Assert.Null(changed.Totals);
  await prepared.Agent.ConfirmAsync(prepared.Chat,prepared.Proposal.Id,prepared.Proposal.Hash);
  var saved=await contracts.GetAsync(id);var line=Assert.Single(saved.Lines);
  Assert.Equal(2m,line.Quantity);Assert.Equal(PricingCalculator.UnrecordedPriceSource,line.PriceSource);Assert.Equal(5000m,saved.Amount);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.correction' AND resource_id=@id",new{id}));
  Assert.Equal(ArchivePdf().ToArray(),await HistoricalArchiveOriginal(f,id));
 });
 [PostgreSqlFact]public Task Mcp_historical_archive_preview_and_save_use_the_shared_correction_rules()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var contracts=new ContractService(new FixedUser(f.User),f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="MCP补录历史合同",Amount=5000m},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var editor=await GroupUser(f,"historical-mcp-editor",[new("contract.view",DataScope.All),new("contract.recording.correct",DataScope.All),new("contract.amount.read",DataScope.All),new("product.view",DataScope.All)]);
  var secret=await new PersonalApiTokens(new FixedUser(editor.Id),f.Db).CreateAsync("历史合同补录");var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
  var mcp=new AgentAccessBusiness(new(identity!),f.Db);var web=new JsonSerializerOptions(JsonSerializerDefaults.Web);
  async Task<JsonElement> Call(string tool,object args)=>JsonSerializer.SerializeToElement(await mcp.CallAsync(tool,JsonSerializer.SerializeToElement(args,web)),web);
  var current=await Call("get_document_correction",new{kind="contract",id});var version=current.GetProperty("document").GetProperty("version").GetInt64();
  var input=new DocumentCorrectionInput{Kind="contract",Id=id,Version=version,Reason="按原件补录标的",Lines=[new(){Add=true,LineId=Guid.NewGuid(),ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=2}]};
  var review=await Call("preview_document_correction",input);var changed=Assert.Single(review.GetProperty("preview").GetProperty("documents").EnumerateArray());
  Assert.True(changed.GetProperty("historicalArchive").GetBoolean());Assert.Equal(JsonValueKind.Null,changed.GetProperty("amount").ValueKind);Assert.Equal(JsonValueKind.Null,changed.GetProperty("totals").ValueKind);
  await Call("save_document_correction",new{requestId=Guid.NewGuid(),input,previewHash=review.GetProperty("previewHash").GetString()});
  var saved=await contracts.GetAsync(id);var line=Assert.Single(saved.Lines);
  Assert.Equal(2m,line.Quantity);Assert.Equal(PricingCalculator.UnrecordedPriceSource,line.PriceSource);Assert.Equal(5000m,saved.Amount);
  var read=await Call("get_contract",new{id});
  var jsonLine=Assert.Single(read.GetProperty("lines").EnumerateArray());
  Assert.Equal(JsonValueKind.Null,jsonLine.GetProperty("unitPrice").ValueKind);
  Assert.Equal(JsonValueKind.Null,jsonLine.GetProperty("gross").ValueKind);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Historical_archive_keeps_explicit_zero_price_distinct_from_unrecorded()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var contracts=new ContractService(current,f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="零价历史合同",Amount=1000m},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));var service=new DocumentCorrectionService(current,f.Db);
  var document=await service.GetAsync("contract",id);
  var input=new DocumentCorrectionInput{Kind="contract",Id=id,Version=document.Version,Reason="原件明确约定零价",Lines=[new(){Add=true,LineId=Guid.NewGuid(),ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=1,UnitPrice=0m,TaxRate=0m,DiscountPercent=0m}]};
  var preview=await service.PreviewAsync(input);var line=Assert.Single(Assert.Single(preview.Documents).Lines);
  Assert.Equal("manual",line.Commercial!.PriceSource);Assert.Equal(0m,line.Commercial.Gross);
  await service.SaveAsync(input,preview,Guid.NewGuid());
  var saved=Assert.Single((await contracts.GetAsync(id)).Lines);Assert.Equal("manual",saved.PriceSource);Assert.Equal(0m,saved.Gross);Assert.Equal(1000m,(await contracts.GetAsync(id)).Amount);
 });
 [PostgreSqlFact]public Task Historical_archive_migration_preserves_explicit_zero_and_clears_only_legacy_placeholders()=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);var user=new FixedUser(f.User);
  var contracts=new ContractService(user,f.Db);
  var id=await contracts.ArchiveAsync(new(){CustomerId=f.Customer,Title="旧版历史合同",Amount=500m},Guid.NewGuid(),"原件.pdf",ArchivePdf());
  var svc=new DocumentCorrectionService(user,f.Db);var sku=Assert.Single(await f.Workspace.SpecificationsAsync(f.Product));
  var unknown=Guid.NewGuid();var documented=Guid.NewGuid();
  var input=new DocumentCorrectionInput{Kind="contract",Id=id,Version=(await contracts.GetAsync(id)).Version,Reason="按原件登记"};
  foreach(var row in new[]{unknown,documented})input.Lines.Add(new(){Add=true,LineId=row,ProductId=f.Product,SpecificationId=sku.Id,SpecificationVersion=sku.Version,Quantity=1,UnitPrice=0m,TaxRate=0m,DiscountPercent=0m});
  await svc.SaveAsync(input,await svc.PreviewAsync(input),Guid.NewGuid());
  // Recreate the previous release's marked placeholder and migration journal in this isolated clone.
  await f.Sql.ExecuteAsync("""
   ALTER TABLE contract_version_items DROP CONSTRAINT contract_order_line_prices_complete;
   UPDATE contract_version_items SET price_source='unrecorded' WHERE id=@unknown;
   DELETE FROM schemaversions WHERE scriptname='MonoFlow.Infrastructure.Migrations.20261126_002_archive_line_prices.sql';
   """,new{unknown});
  await f.Db.MigrateAsync();await f.Db.MigrateAsync();
  var saved=await contracts.GetAsync(id);var old=saved.Lines.Single(l=>l.Id==unknown);
  Assert.Null(old.UnitPrice);Assert.Null(old.TaxRate);Assert.Null(old.DiscountPercent);Assert.Null(old.Gross);
  Assert.Equal(0m,saved.Lines.Single(l=>l.Id==documented).UnitPrice);Assert.Equal(500m,saved.Amount);
 });

 static async Task<byte[]> HistoricalArchiveOriginal(Fixture f,Guid id)
 {
  var attachments=new AttachmentService(new FixedUser(f.User),f.Db);var file=Assert.Single(await attachments.ListAsync(new("contract",id)));
  return (await attachments.DownloadAsync(file.Id)).Data;
 }
 [PostgreSqlFact]public Task Xiaoyi_contract_archive_prepares_commits_and_reads_file_without_ocr()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"合同.pdf",ArchivePdf());
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("prepare_contract_archive",new{customerId=f.Customer,fileId=file,title="客户技术合同",date=BusinessDate.Today}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"这份旧合同仅留存原件，不管理订单发货，金额暂不填写");
  var view=await agent.GetAsync(chat);var proposal=Assert.Single(view.Proposals);Assert.Equal("archive_import",proposal.Operation);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var saved=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("confirmed",saved.State);Assert.True((await new ContractService(new FixedUser(f.User),f.Db).GetAsync(saved.ResultId!.Value)).DirectArchive);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM knowledge_jobs"));
 });
 [PostgreSqlFact]public Task Xiaoyi_new_customer_and_contract_archive_are_atomic_and_supported_in_combination()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"合同.pdf",ArchivePdf());
  var steps=new object[]{new{key="customer",tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=(object)new{code="ARCHIVE-C",name="新归档客户"}},new{key="archive",tool="prepare_contract_archive",dependsOn=new[]{"customer"},arguments=(object)new{customerId=new Dictionary<string,string>{{"$ref","customer.id"}},fileId=file,title="新客户 · 技术协议",date=BusinessDate.Today}}};
  var brain=new OperationSequenceBrain(("search_customers",new{search="ARCHIVE-C"}),("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(chat,Guid.NewGuid(),"新建客户并留存这份旧合同原件，不管理订单发货");var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,brain.Feedback+view.Turns.Last().Error);var p=view.Proposals.Single();
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
  await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(chat)).Proposals).State);
 });
 [PostgreSqlFact]public Task Historical_archive_uses_explicit_document_date_and_selected_owner()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"合同.pdf",ArchivePdf());var owner=await GroupUser(f,"archive-owner");var archiveDate=BusinessDate.Today.AddYears(-1);await f.Sql.ExecuteAsync("INSERT INTO number_rules(company_id,kind,year,prefix,open) SELECT company_id,'CT',@year,'CT',true FROM users WHERE id=@user",new{year=archiveDate.Year,user=f.User});
  var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_people",new{search="archive-owner"}),("prepare_contract_archive",new{customerId=f.Customer,fileId=file,title="按原件归档",date=archiveDate,ownerId=owner.Id}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(chat,Guid.NewGuid(),"按合同原件日期和负责人归档");
  var proposal=Assert.Single((await agent.GetAsync(chat)).Proposals);var preview=JsonSerializer.Deserialize<AgentMaintenancePreview>(proposal.PreviewJson)!;Assert.Equal(owner.Id,preview.After.GetProperty("owner").GetProperty("id").GetGuid());Assert.Equal(archiveDate,DateOnly.FromDateTime(preview.After.GetProperty("date").GetDateTime()));Assert.Equal(owner.Id,JsonSerializer.Deserialize<AgentContractArchiveInput>(proposal.PayloadJson)!.Contract.OwnerId);
  var id=await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);var saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(id);Assert.Equal(owner.Id,saved.OwnerId);Assert.Equal(archiveDate,saved.Date);
 });
 [PostgreSqlFact]public Task Group_contract_archive_allows_authorized_peer_confirmation_and_keeps_attachment_scope()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var peer=await GroupUser(f,"archive-peer");await peer.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"归档协作",[peer.Id]));
  var party=new SigningParty{Label="群聊归档主体",Profile=new(){Name="归档签约公司"}};await new SigningPartyService(new FixedUser(f.User),f.Db).SaveAsync(party,Guid.NewGuid());
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(group,Guid.NewGuid(),"合同.pdf",ArchivePdf());var archiveDate=BusinessDate.Today.AddDays(-30);var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("list_signing_parties",new{search="群聊归档主体",includeInactive=false,page=1}),("prepare_contract_archive",new{customerId=f.Customer,fileId=file,title="共同核对的合同",date=archiveDate,signingPartyId=party.Id,contact=new{id=(Guid?)null,name="商务联系人",phone="13800000000",email=""}}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(group,Guid.NewGuid(),"请归档合同原件",executorUserId:f.User);var proposal=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);await peer.Agent.ConfirmAsync(group,proposal.Id,proposal.Hash);
  var saved=Assert.Single((await peer.Agent.GetAsync(group)).Proposals);Assert.Equal("confirmed",saved.State);var id=saved.ResultId!.Value;Assert.Equal(f.User,(await new ContractService(new FixedUser(peer.Id),f.Db).GetAsync(id)).OwnerId);
  var contract=await new ContractService(new FixedUser(peer.Id),f.Db).GetAsync(id);Assert.Equal(archiveDate,contract.Date);Assert.Equal("归档签约公司",contract.SigningParty!.Name);Assert.Equal("商务联系人",contract.ContactName);
  var attachments=new AttachmentService(new FixedUser(peer.Id),f.Db);Assert.Single(await attachments.ListAsync(new("contract",id)));
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE role_id IN(SELECT role_id FROM user_roles WHERE user_id=@id) AND permission='contract.attachment.read'",new{id=peer.Id});await Assert.ThrowsAsync<RuleViolation>(()=>attachments.ListAsync(new("contract",id)));Assert.Empty((await peer.Agent.GetAsync(group)).Proposals);
 });
}
