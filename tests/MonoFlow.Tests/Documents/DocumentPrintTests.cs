using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentPrintTests
{
    [Theory]
    [InlineData("docx","shipment.title")][InlineData("xlsx","shipment.title")]
    [InlineData("docx","shipment.order_title")][InlineData("xlsx","shipment.order_title")]
    public void Shipment_title_bindings_render_all_sources_and_keep_old_templates_valid(string format,string field)
    {
        var bytes=TemplateIntakeTests.Zip(TemplateIntakeTests.Entries("shipment",format).Select(e=>(e.Name,e.Text.Replace("SAMPLE_PRIVATE 客户旧信息",field))).ToList());
        var inspector=new OfficeTemplateInspector();var mapping=TemplateIntakeTests.GoodMapping("shipment",inspector.Inspect("title."+format,bytes));
        mapping.Validate("shipment",inspector.Inspect("title."+format,bytes),true);
        Assert.Contains(mapping.Bindings,b=>b.Field==field);
        foreach(var sample in TemplateTrialData.Samples("shipment"))
        {
            if(sample.Scenario=="multiple")sample.Fields["shipment.title"]=sample.Fields["shipment.order_title"]=new string('长',120);
            var result=inspector.Inspect("filled."+format,new OfficeTemplateRenderer().Render(format,"shipment",bytes,mapping,sample));
            var expected=sample.Fields[field];
            if(expected.Length>0)Assert.Contains(result.Nodes,n=>n.Text==expected);
            Assert.DoesNotContain(result.Nodes,n=>n.Text.Contains(field)||n.Text.Contains("SAMPLE_PRIVATE"));
            if(sample.Scenario!="multiple")Assert.Equal("",sample.Fields["shipment.order_title"]);
        }
        var old=inspector.Inspect("old."+format,TemplateIntakeTests.Sample("shipment",format));
        TemplateIntakeTests.GoodMapping("shipment",old).Validate("shipment",old,true);
    }

    [PostgreSqlFact]
    public Task Shipment_titles_use_the_whole_source_and_direct_shipment_purpose()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var extra=new Product{Code="P2",Name="配件",CategoryId=f.Product.CategoryId};await f.Workspace.SaveProductAsync(extra);await f.Workspace.SetDefaultSkuPricesAsync(extra.Id,1,[new(){UnitPrice=10}]);
        var ships=new ShipmentService(f.User,f.Db);
        async Task<OfficeRenderData> Print(ShipmentDraft draft)
        {
            await ships.SaveAsync(draft,Guid.NewGuid());
            var printed=(await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("shipment",draft.Id)))).Data;
            var listed=(await ships.PageAsync(new(){PageSize=100})).Items.Single(s=>s.Id==draft.Id);Assert.Equal(printed.Fields["shipment.title"],listed.BusinessTitle);
            return printed;
        }
        var orderDraft=new OrderDraft{CustomerId=f.Customer.Id,Title="项目原始标题",Lines=[new(){ProductId=f.Product.Id,Quantity=2,UnitPrice=100},new(){ProductId=extra.Id,Quantity=2,UnitPrice=10}]};
        await f.Sales.SaveDirectOrderAsync(orderDraft,Guid.NewGuid());var order=await f.Sales.OrderAsync(orderDraft.Id);
        await f.Sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),"收货人","123","地址","","",order.Lines.ToDictionary(l=>l.Id,l=>BusinessDate.Today)));order=await f.Sales.OrderAsync(order.Id);
        await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
        ShipmentDraft Batch(Guid line)=>new(){OrderId=order.Id,Recipient="收货人",Phone="123",Address="地址",Lines=[new(){OrderItemId=line,Quantity=1}]};
        var firstBatch=Batch(order.Lines[0].Id);var first=await Print(firstBatch);Assert.Equal("项目原始标题",first.Fields["shipment.title"]);Assert.Equal(first.Fields["shipment.title"],first.Fields["shipment.order_title"]);
        await f.Sql.ExecuteAsync("UPDATE orders SET title='' WHERE id=@Id",order);
        var fallback=await Print(Batch(order.Lines[1].Id));Assert.Equal("客户 · 设备等",fallback.Fields["shipment.title"]);Assert.Equal(fallback.Fields["shipment.title"],fallback.Fields["shipment.order_title"]);
        var firstAgain=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("shipment",firstBatch.Id)));
        Assert.Equal(fallback.Fields["shipment.title"],firstAgain.Data.Fields["shipment.title"]);
        Assert.DoesNotContain("unit_price",JsonSerializer.Serialize(fallback));
        var loans=new LoanService(f.User,f.Db);var loanId=await loans.CreateAsync(new(){CustomerId=f.Customer.Id,Reason=new string('长',200),Lines=[new(){ProductId=f.Product.Id,Quantity=2},new(){ProductId=extra.Id,Quantity=2}]},Guid.NewGuid());var loan=await loans.GetAsync(loanId);
        foreach(var line in loan.Lines)
        {
            var data=await Print(new(){SourceKind="loan",LoanId=loanId,Recipient="收货人",Address="地址",Lines=[new(){LoanItemId=line.Id,Quantity=1}]});
            Assert.Equal("客户 · 设备等 · 租借",data.Fields["shipment.title"]);Assert.Equal("",data.Fields["shipment.order_title"]);
        }
        var sku=Assert.Single(await f.Workspace.SpecificationsAsync(extra.Id));
        foreach(var purpose in new[]{"sale","sample","gift","repair","other"})
        {
            var data=await Print(new(){SourceKind="direct",CustomerId=f.Customer.Id,Purpose=purpose,Recipient="收货人",Address="地址",Lines=[new(){ProductId=extra.Id,SpecificationId=sku.Id,Quantity=1}]});
            Assert.Equal("客户 · 配件 · "+ShipmentPurposes.Label(purpose),data.Fields["shipment.title"]);Assert.Equal("",data.Fields["shipment.order_title"]);
        }
    });
    [PostgreSqlFact]
    public Task Previous_engine_publications_remain_printable_without_republishing()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="测试公司"}},Guid.NewGuid());
        var renderer=new OfficeTemplateRenderer();var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());
        var trials=new TemplateTrialService(f.User,f.Db,renderer);var template=await Publish(templates,trials,"quotation","docx");
        await using var sql=new NpgsqlConnection(cs);
        await sql.ExecuteAsync("UPDATE print_template_trials SET engine='openxml-fill-v3' WHERE template_id=@Id",new{template.Id});
        var draft=new QuoteDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100,Quantity=1}]};await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());
        var quote=await f.Sales.QuoteAsync(draft.Id);var prints=new DocumentPrintService(f.User,f.Db,renderer);
        var output=await prints.GenerateAsync(new(new("quotation",quote.Id,quote.Revision),quote.Version,template.PublishedId!.Value,Guid.NewGuid()));
        Assert.Contains("100.00",Text((await prints.DownloadAsync(output,false)).Data));
        var secret=await new PersonalApiTokens(f.User,f.Db).CreateAsync("打印测试");
        var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
        var remote=new AgentAccessBusiness(new(identity!),f.Db,office:renderer,inspector:new OfficeTemplateInspector());
        var request=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{target=new{kind="quotation",id=quote.Id},version=quote.Version,publicationId=template.PublishedId}});
        async Task<Guid> Generate()=>JsonSerializer.SerializeToElement(await remote.CallAsync("generate_document_output",request),new JsonSerializerOptions(JsonSerializerDefaults.Web)).GetProperty("id").GetGuid();
        var remoteId=await Generate();
        Assert.Equal(remoteId,await Generate());
        Assert.NotEqual(output,remoteId);
        var file=await AttachmentService.ReadUploadAsync("sample.docx",new MemoryStream(TemplateIntakeTests.Sample("quotation","docx")),null);
        var fileId=await remote.StageAsync(file);
        var templateId=Guid.NewGuid();
        var upload=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{fileId,templateId,version=0,kind="quotation",name="远端试打"}});
        await remote.CallAsync("save_print_template",upload);
        await remote.CallAsync("save_print_template",upload);
        var imported=await templates.GetAsync(templateId);
        await templates.SaveMappingAsync(templateId,imported.Version,TemplateIntakeTests.GoodMapping("quotation",JsonSerializer.Deserialize<TemplateStructure>(imported.StructureJson)!),true);
        var trialRequest=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{templateId,version=(await templates.GetAsync(templateId)).Version}});
        var options=new JsonSerializerOptions(JsonSerializerDefaults.Web);
        async Task<JsonElement> GenerateTrial()=>JsonSerializer.SerializeToElement(await remote.CallAsync("generate_template_trials",trialRequest),options);
        var firstTrial=await GenerateTrial();
        Assert.Equal("ready",firstTrial.GetProperty("status").GetString());
        Assert.Equal(firstTrial.GetProperty("id").GetGuid(),(await GenerateTrial()).GetProperty("id").GetGuid());
        Assert.Single(await trials.ListAsync(templateId));
        var artifactId=firstTrial.GetProperty("artifacts")[0].GetProperty("id").GetGuid();
        var inspected=JsonSerializer.SerializeToElement(await remote.CallAsync("read_template_trial",JsonSerializer.SerializeToElement(new{templateId,artifactId})),options);
        Assert.Equal(JsonValueKind.Object,inspected.GetProperty("structure").ValueKind);

        Assert.Contains("100.00",Text((await remote.DownloadOutputAsync(remoteId,false)).Data));
        await sql.ExecuteAsync("UPDATE print_template_trials SET engine='unsupported-engine' WHERE template_id=@Id",new{template.Id});
        await Assert.ThrowsAsync<RuleViolation>(()=>prints.GenerateAsync(new(new("quotation",quote.Id,quote.Revision),quote.Version,template.PublishedId!.Value,Guid.NewGuid())));
    });
    [Theory][InlineData("docx")][InlineData("xlsx")]
    public void Business_output_uses_its_explicit_banner_and_does_not_recalculate_money(string format)
    {
        var source=TemplateIntakeTests.Sample("quotation",format);var mapping=TemplateIntakeTests.GoodMapping("quotation",new OfficeTemplateInspector().Inspect("file."+format,source));
        var sample=TemplateTrialData.Samples("quotation")[0];var data=new OfficeRenderData(sample.Fields,sample.Items,"报价草稿 · R3 · 未发布");data.Fields["quotation.total"]="99.01";data.Items[0]["item.line_total"]="99.01";
        var office=new OfficeTemplateRenderer().Render(format,"quotation",source,mapping,data);var text=Text(office);Assert.Contains(data.Banner,text);Assert.DoesNotContain(TemplateTrialData.Watermark,text);Assert.Contains("99.01",text);Assert.DoesNotContain("SAMPLE_PRIVATE",text);
        PermissionCatalog.Validate([new("template.use",DataScope.All),new("shipment.print",DataScope.Delivery)]);PermissionCatalog.Validate([new("shipment.print",DataScope.Owner)]);
    }
    [PostgreSqlFact]
    public Task Quote_outputs_freeze_prices_are_idempotent_and_recheck_every_download()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await GrantAll(ws,user);await new SigningPartyService(current,db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="测试出具公司"}},Guid.NewGuid());var sales=new SalesService(current,db);var renderer=new ControlledOfficeRenderer();var service=new DocumentPrintService(current,db,renderer);var templates=new TemplateService(current,db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(current,db,renderer);
        var template=await Publish(templates,trials,"quotation","docx");var category=new Category{Name="仪器"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="PRINT-C",Name="冻结客户",Addresses=[new(){Label="仓库",Line="测试路1号",Recipient="收货人",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);var product=new Product{Code="PRINT-P",Name="冻结产品",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=100}]);
        var draft=new QuoteDraft{CustomerId=customer.Id,NegotiatedGross=900.01m,DiscountReason="整单优惠",Terms="保密商务条款",Lines=[new(){ProductId=product.Id,Quantity=10,UnitPrice=100,TaxRate=13}]};await sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await sales.QuoteAsync(draft.Id);var target=new PrintTarget("quotation",q.Id,q.Revision);var command=new GenerateDocumentOutput(target,q.Version,template.PublishedId!.Value,Guid.NewGuid());
        await sql.ExecuteAsync("UPDATE print_template_trials SET converter='legacy-pdf-converter' WHERE id=(SELECT trial_id FROM print_template_publications WHERE id=@id)",new{id=template.PublishedId});
        var output=await service.GenerateAsync(command);Assert.Equal(output,await service.GenerateAsync(command));Assert.Equal(1,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs"));Assert.True(await sql.ExecuteScalarAsync<bool>("SELECT office_file_id IS NOT NULL AND pdf_file_id IS NULL AND pdf_hash='' FROM document_outputs WHERE id=@output",new{output}));await Assert.ThrowsAsync<RuleViolation>(()=>service.DownloadAsync(output,true));var original=(await service.DownloadAsync(output,false)).Data;Assert.DoesNotContain("报价草稿",Text(original));Assert.Contains("900.01",Text(original));Assert.Equal(q.Version,(await sales.QuoteAsync(q.Id)).Version);Assert.Equal("draft",(await sales.QuoteAsync(q.Id)).Status);
        // Existing PDF artifacts remain readable under the current schema.
        var legacyPdf=Encoding.UTF8.GetBytes("%PDF-1.7 historical-output");var stored=await db.Files.WriteAsync(new MemoryStream(legacyPdf));
        await sql.ExecuteAsync("INSERT INTO stored_files(id,company_id,name,content_type,size,sha256,created_by) SELECT @Id,company_id,'historical.pdf','application/pdf',@Size,@Sha256,id FROM users WHERE id=@user;UPDATE document_outputs SET pdf_file_id=@Id,pdf_hash=@Sha256 WHERE id=@output",new{stored.Id,stored.Size,stored.Sha256,user,output});
        await db.MigrateAsync();Assert.Equal(legacyPdf,(await service.DownloadAsync(output,true)).Data);Assert.Equal(original,(await service.DownloadAsync(output,false)).Data);
        await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid(),"复核通过"),"review");q=await sales.QuoteAsync(q.Id);await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await sales.QuoteAsync(q.Id);var formal=await service.GenerateAsync(command with{Version=q.Version,Key=Guid.NewGuid()});Assert.DoesNotContain("报价草稿",Text((await service.DownloadAsync(formal,false)).Data));Assert.DoesNotContain("报价单 · R1",Text((await service.DownloadAsync(formal,false)).Data));
        var p=await ws.ProductAsync(product.Id);await ws.SetDefaultSkuPricesAsync(p.Id,p.Version,[new(){UnitPrice=777}]);p=await ws.ProductAsync(p.Id);p.Name="新产品名称";await ws.SaveProductAsync(p);Assert.Equal(original,(await service.DownloadAsync(output,false)).Data);Assert.Contains("冻结产品",Text((await service.DownloadAsync(formal,false)).Data));
        var readerRole=new RoleInfo{Name="可看报价不可看金额",Grants=[new("template.use",DataScope.All),new("quotation.view",DataScope.All),new("quotation.print",DataScope.All)]};await ws.SaveRoleAsync(readerRole);var reader=new UserEdit{Login="print-reader",Name="受限",Password="long-test-password",Roles=[readerRole.Id]};await ws.SaveUserAsync(reader);var denied=new DocumentPrintService(new FixedUser(reader.Id),db,renderer);await Assert.ThrowsAsync<RuleViolation>(()=>denied.GetAsync(target));await Assert.ThrowsAsync<RuleViolation>(()=>denied.DownloadAsync(output,true));await Assert.ThrowsAsync<RuleViolation>(()=>denied.RecordPrintAsync(output));await Assert.ThrowsAsync<RuleViolation>(()=>denied.GetOutputAsync(output));
        // A mismatched per-function scope cannot borrow the all-data scope of another permission.
        readerRole=(await ws.RolesAsync()).Single(r=>r.Id==readerRole.Id);readerRole.Grants.Add(new("quotation.amount.read",DataScope.Owner));await ws.SaveRoleAsync(readerRole);await Assert.ThrowsAsync<RuleViolation>(()=>denied.DownloadAsync(output,false));
        await trials.DisableAsync(template.Id,(await templates.GetAsync(template.Id)).Version);Assert.Empty((await service.GetAsync(target)).Templates);await Assert.ThrowsAsync<RuleViolation>(()=>service.GenerateAsync(command with{Version=q.Version,Key=Guid.NewGuid()}));Assert.Equal(original,(await service.DownloadAsync(output,false)).Data);
        // Old published files remain immutable when a newer business revision is created.
        await sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"revise");var next=await sales.QuoteAsync(q.Id);Assert.Equal(2,next.Revision);Assert.Empty((await service.GetAsync(new("quotation",q.Id,next.Revision))).Outputs);Assert.Equal(2,(await service.GetAsync(target)).Outputs.Count);Assert.Equal(original,(await service.DownloadAsync(output,false)).Data);
        var otherCompany=Guid.NewGuid();var otherUser=Guid.NewGuid();var otherRole=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@otherCompany,'其他');INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@otherUser,@otherCompany,'other','其他','unused');INSERT INTO roles(id,company_id,name) VALUES(@otherRole,@otherCompany,'打印');INSERT INTO role_grants SELECT @otherCompany,@otherRole,code,CASE WHEN scoped THEN 'All' ELSE 'All' END FROM permissions;INSERT INTO user_roles VALUES(@otherCompany,@otherUser,@otherRole)",new{otherCompany,otherUser,otherRole});var other=new DocumentPrintService(new FixedUser(otherUser),db,renderer);await Assert.ThrowsAsync<RuleViolation>(()=>other.DownloadAsync(output,true));await Assert.ThrowsAsync<RuleViolation>(()=>other.GetAsync(target));await Assert.ThrowsAsync<RuleViolation>(()=>other.GetOutputAsync(output));
        await service.RecordPrintAsync(output);var events=await ws.AuditAsync();Assert.Contains(events,e=>e.Action=="document.output.print_requested");Assert.All(events,e=>Assert.DoesNotContain("900.01",e.Details));
    });
    [PostgreSqlFact]
    public Task Shipment_printing_uses_only_this_batch_and_stale_or_revoked_jobs_never_publish()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await GrantAll(ws,user);await new SigningPartyService(current,db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="测试出具公司"}},Guid.NewGuid());var sales=new SalesService(current,db);var shipments=new ShipmentService(current,db);var renderer=new ControlledOfficeRenderer();var templates=new TemplateService(current,db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(current,db,renderer);var template=await Publish(templates,trials,"shipment","xlsx");
        var cat=new Category{Name="仪器"};await ws.SaveCategoryAsync(cat);var customer=new Customer{Code="C",Name="发货客户",Addresses=[new(){Label="厂",Line="地址",Recipient="仓库员",DefaultShipping=true}]};await ws.SaveCustomerAsync(customer);var product=new Product{Code="P",Name="发货型号",CategoryId=cat.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){UnitPrice=987654.32m}]);var orderDraft=new OrderDraft{CustomerId=customer.Id,Terms="秘密价格条款",Lines=[new(){ProductId=product.Id,Quantity=10,UnitPrice=987654.32m}]};await sales.SaveDirectOrderAsync(orderDraft,Guid.NewGuid());var order=await sales.OrderAsync(orderDraft.Id);await sales.SaveDeliveryAsync(new(order.Id,order.Version,Guid.NewGuid(),"仓库员","123","地址","PO","交付说明",order.Lines.ToDictionary(l=>l.Id,l=>BusinessDate.Today)));order=await sales.OrderAsync(order.Id);await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
        var role=new RoleInfo{Name="仅打印交付",Grants=[new("template.use",DataScope.All),new("order.view",DataScope.Delivery),new("shipment.view",DataScope.Delivery),new("shipment.print",DataScope.Delivery)]};await ws.SaveRoleAsync(role);var warehouse=new UserEdit{Login="warehouse",Name="仓库",Password="long-test-password",Roles=[role.Id]};await ws.SaveUserAsync(warehouse);await shipments.AssignAsync(new(order.Id,order.Version,Guid.NewGuid(),[warehouse.Id],"交付"));
        var service=new DocumentPrintService(new FixedUser(warehouse.Id),db,renderer);var first=new ShipmentDraft{OrderId=order.Id,Recipient="仓库员",Phone="123",Address="地址",Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=4}]};await shipments.SaveAsync(first,Guid.NewGuid());var sh=await shipments.GetAsync(first.Id);var target=new PrintTarget("shipment",sh.Id);var cmd=new GenerateDocumentOutput(target,sh.Version,template.PublishedId!.Value,Guid.NewGuid());var draftOutput=await service.GenerateAsync(cmd);var beforeShipping=Text((await service.DownloadAsync(draftOutput,false)).Data);Assert.Empty((await service.GetOutputAsync(draftOutput)).SourceBanner);Assert.DoesNotContain("备货草稿",beforeShipping);Assert.DoesNotContain("未实际发货",beforeShipping);Assert.DoesNotContain("本批实际发货",beforeShipping);Assert.False((await service.GetOutputAsync(draftOutput)).HasLegacyPrintBanner);
        // Historic outputs keep their bytes; identify the old saved banner so the UI can direct users to regenerate.
        await sql.ExecuteAsync("UPDATE document_outputs SET snapshot_json=jsonb_set(snapshot_json::jsonb,'{Banner}',to_jsonb(@banner::text))::text WHERE id=@id",new{id=draftOutput,banner="备货草稿 · 未实际发货"});
        Assert.True((await service.GetOutputAsync(draftOutput)).HasLegacyPrintBanner);Assert.Equal(beforeShipping,Text((await service.DownloadAsync(draftOutput,false)).Data));
        var replacement=await service.GenerateAsync(cmd with{Key=Guid.NewGuid()});Assert.False((await service.GetOutputAsync(replacement)).HasLegacyPrintBanner);Assert.DoesNotContain("备货草稿",Text((await service.DownloadAsync(replacement,false)).Data));
        Assert.Equal("draft",(await shipments.GetAsync(sh.Id)).Status);Assert.Null((await shipments.GetAsync(sh.Id)).ShippedDate);Assert.Equal(0,(await shipments.ProgressAsync(order.Id)).Lines[0].ShippedQuantity);
        await shipments.ActAsync(new(sh.Id,sh.Version,Guid.NewGuid(),BusinessDate.Today),"post");sh=await shipments.GetAsync(sh.Id);var firstOutput=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});var bytes=(await service.DownloadAsync(firstOutput,false)).Data;var structure=new OfficeTemplateInspector().Inspect("filled.xlsx",bytes);Assert.Contains(structure.Nodes,n=>n.Text=="4");Assert.DoesNotContain("987654",Text(bytes));Assert.DoesNotContain("秘密价格",Text(bytes));var snapshot=await sql.ExecuteScalarAsync<string>("SELECT snapshot_json FROM document_outputs WHERE id=@id",new{id=firstOutput});Assert.DoesNotContain("unit_price",snapshot);Assert.DoesNotContain("987654",snapshot);using(var captured=JsonDocument.Parse(snapshot!)){var fields=captured.RootElement.GetProperty("Fields");Assert.Equal("仓库员",fields.GetProperty("shipment.recipient").GetString());Assert.Equal("123",fields.GetProperty("shipment.phone").GetString());}
        await shipments.CorrectAsync(new(sh.Id,sh.Version,Guid.NewGuid(),"未实际发出",true,new(){{sh.Lines[0].Id,1}}));sh=await shipments.GetAsync(sh.Id);var corrected=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});Assert.Contains(new OfficeTemplateInspector().Inspect("filled.xlsx",(await service.DownloadAsync(corrected,false)).Data).Nodes,n=>n.Text=="3");Assert.Equal(bytes,(await service.DownloadAsync(firstOutput,false)).Data);
        // Titles are non-monetary source data. New output sees edits; historical files and snapshots stay frozen.
        async Task<string> SavedTitle(Guid output){using var saved=JsonDocument.Parse((await sql.ExecuteScalarAsync<string>("SELECT snapshot_json FROM document_outputs WHERE id=@output",new{output}))!);return saved.RootElement.GetProperty("Fields").GetProperty("shipment.title").GetString()!;}
        Assert.Equal("发货客户 · 发货型号",await SavedTitle(firstOutput));
        await sql.ExecuteAsync("UPDATE orders SET title='修改后的项目标题' WHERE id=@Id",order);
        var renamed=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});Assert.Equal("修改后的项目标题",await SavedTitle(renamed));
        Assert.Equal("发货客户 · 发货型号",await SavedTitle(firstOutput));Assert.Equal(bytes,(await service.DownloadAsync(firstOutput,false)).Data);
        renderer.During=async()=>{await sql.ExecuteAsync("UPDATE orders SET title='生成期间再次修改' WHERE id=@Id",order);};
        var renamedDuring=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});renderer.During=null;
        Assert.Equal("superseded",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==renamedDuring).State);
        // Data changes during rendering: no partial output is exposed.
        var once=false;renderer.During=async()=>{if(once)return;once=true;var s=await shipments.GetAsync(sh.Id);await shipments.CorrectAsync(new(s.Id,s.Version,Guid.NewGuid(),"再次核对",true,new(){{s.Lines[0].Id,1}}));};var stale=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});renderer.During=null;Assert.Equal("superseded",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==stale).State);await Assert.ThrowsAsync<RuleViolation>(()=>service.DownloadAsync(stale,true));
        sh=await shipments.GetAsync(sh.Id);renderer.During=async()=>{await trials.DisableAsync(template.Id,(await templates.GetAsync(template.Id)).Version);};var disabled=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});renderer.During=null;Assert.Equal("superseded",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==disabled).State);Assert.Equal(bytes,(await service.DownloadAsync(firstOutput,false)).Data);
        var t=await templates.GetAsync(template.Id);var ready=(await trials.ListAsync(t.Id)).First();await trials.PublishAsync(new(t.Id,t.Version,ready.Id,true,true,true));
        renderer.Fail=true;var failed=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});renderer.Fail=false;Assert.Equal("failed",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==failed).State);
        using(var c=new CancellationTokenSource()){c.Cancel();var cancelled=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()},c.Token);Assert.Equal("failed",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==cancelled).State);}
        renderer.During=async()=>{await sql.ExecuteAsync("UPDATE document_outputs SET deadline=now()-interval '1 second' WHERE state='running'");await service.RecoverAsync(target);};var expired=await service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()});renderer.During=null;Assert.Equal("failed",(await service.GetAsync(target)).Outputs.Single(x=>x.Id==expired).State);
        // Losing assignment during IO revokes the late write and every old download, even without changing the grant.
        renderer.During=async()=>{var o=await sales.OrderAsync(order.Id);await shipments.AssignAsync(new(o.Id,o.Version,Guid.NewGuid(),[],"交付移交"));};await Assert.ThrowsAsync<RuleViolation>(()=>service.GenerateAsync(cmd with{Version=sh.Version,Key=Guid.NewGuid()}));await Assert.ThrowsAsync<RuleViolation>(()=>service.DownloadAsync(firstOutput,false));Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs WHERE state<>'ready' AND (office_file_id IS NOT NULL OR pdf_file_id IS NOT NULL)"));
    });
    [PostgreSqlFact] public Task Issuer_setup_is_required_and_new_outputs_snapshot_the_default_subject_without_altering_old_files()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);var renderer=new ControlledOfficeRenderer();var print=new DocumentPrintService(f.User,f.Db,renderer);var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trial=new TemplateTrialService(f.User,f.Db,renderer);var template=await Publish(templates,trial,"quotation","docx");
        var draft=f.Quote();await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await f.Sales.QuoteAsync(draft.Id);var target=new PrintTarget("quotation",q.Id,q.Revision);var workspace=await print.GetAsync(target);Assert.False(workspace.CanGenerate);Assert.Contains("我方主体",workspace.GenerationHint);
        var command=new GenerateDocumentOutput(target,q.Version,template.PublishedId!.Value,Guid.NewGuid());await Assert.ThrowsAsync<RuleViolation>(()=>print.GenerateAsync(command));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_outputs"));
        var parties=new SigningPartyService(f.User,f.Db);var party=new SigningParty{Label="默认出具公司",Default=true,Profile=new(){Name="原出具公司"}};await parties.SaveAsync(party,Guid.NewGuid());var output=await print.GenerateAsync(command);var original=(await print.DownloadAsync(output,false)).Data;
        Assert.Contains("原出具公司",Text(original));party=Assert.Single(await parties.ListAsync(true));party.Profile=party.Profile with{Name="新出具公司"};await parties.SaveAsync(party,Guid.NewGuid());
        var later=await print.GenerateAsync(command with{Key=Guid.NewGuid()});Assert.Contains("新出具公司",Text((await print.DownloadAsync(later,false)).Data));Assert.Equal(original,(await print.DownloadAsync(output,false)).Data);Assert.Null(await f.Sql.ExecuteScalarAsync<Guid?>("SELECT pdf_file_id FROM document_outputs WHERE id=@id",new{id=later}));
        // Simulate a historical output that already has a PDF; new generation still creates Office only.
        var legacyPdf=System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 legacy output fixture");var attachments=new AttachmentService(f.User,f.Db);
        var file=await attachments.UploadAsync(new(new("quotation",q.Id,q.VersionId),q.Version,Guid.NewGuid(),"其他","旧输出原件",true,true),"legacy.pdf",new MemoryStream(legacyPdf));
        await f.Sql.ExecuteAsync("UPDATE document_outputs SET pdf_file_id=(SELECT file_id FROM document_attachments WHERE id=@file),pdf_hash=@hash WHERE id=@id",new{file,hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(legacyPdf)),id=output});
        var legacy=(await print.GetAsync(target)).Outputs.Single(o=>o.Id==output);Assert.True(legacy.HasOffice);Assert.True(legacy.HasPdf);Assert.False((await print.GetAsync(target)).Outputs.Single(o=>o.Id==later).HasPdf);
        var preview=await print.DownloadAsync(output,true,preview:true);Assert.Equal("application/pdf",preview.ContentType);Assert.Equal(legacyPdf,preview.Data);
    });
    [PostgreSqlFact]
    public Task Quote_print_uses_the_owner_contact_snapshot_and_keeps_customer_contact_separate()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        await SetContact(f,"13800000001","handler@example.test");
        var draft=f.Quote();await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var q=await f.Sales.QuoteAsync(draft.Id);
        Assert.Equal("13800000001",q.HandlerPhone);Assert.Equal("handler@example.test",q.HandlerEmail);
        var source=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("quotation",q.Id,q.Revision)));
        Assert.Equal("13800000001",source.Data.Fields["handler.phone"]);Assert.Equal("handler@example.test",source.Data.Fields["handler.email"]);
        // 客户侧联系人没有资料时保持为空，不用经办人手机号补位。
        Assert.Equal("",source.Data.Fields["quotation.contact_phone"]);Assert.Equal("",source.Data.Fields["quotation.contact_email"]);
        await SetContact(f,"13800000002","changed@example.test");
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"issue");q=await f.Sales.QuoteAsync(q.Id);
        await f.Sales.ActAsync(new(q.Id,q.Version,Guid.NewGuid()),"revise");var revised=await f.Sales.QuoteAsync(q.Id);
        Assert.Equal(2,revised.Revision);Assert.Equal("13800000002",revised.HandlerPhone);
        var first=await f.Sales.QuoteAsync(q.Id,1);Assert.Equal("13800000001",first.HandlerPhone);Assert.Equal("handler@example.test",first.HandlerEmail);
    });
    [PostgreSqlFact]
    public Task Contract_print_uses_the_owner_contact_snapshot_at_creation()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        await SetContact(f,"13800000003","contract@example.test");
        var orderDraft=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,Quantity=1,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(orderDraft,Guid.NewGuid());var order=await f.Sales.OrderAsync(orderDraft.Id);await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
        var contracts=new ContractService(f.User,f.Db);var draft=new ContractDraft{OrderId=order.Id,Title="经办人合同",Terms="约定",Payments=[new(){Label="全款",Percentage=100}]};
        await contracts.SaveAsync(draft,Guid.NewGuid());var c=await contracts.GetAsync(draft.Id);
        Assert.Equal("13800000003",c.HandlerPhone);Assert.Equal("contract@example.test",c.HandlerEmail);
        var source=await f.Db.RunAsync(async db=>await DocumentPrintService.Source(db,await db.ActorAsync(await f.User.GetIdAsync()),new("contract",c.Id,c.Revision)));
        Assert.Equal("13800000003",source.Data.Fields["handler.phone"]);Assert.Equal("contract@example.test",source.Data.Fields["handler.email"]);
        Assert.Equal("",source.Data.Fields.GetValueOrDefault("contract.contact_phone"));
    });
    static async Task SetContact(RemainingRolloutTests.Fixture f,string phone,string email)
    {
        var user=Assert.Single(await f.Workspace.UsersAsync(),u=>u.Login=="admin");
        await f.Workspace.SaveUserAsync(new(){Id=user.Id,Version=user.Version,Login=user.Login,Name=user.Name,Roles=user.Roles,Phone=phone,Email=email});
    }
    internal static async Task GrantAll(WorkspaceService ws,Guid user)
    {var role=new RoleInfo{Name="打印验收",Grants=PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var u=(await ws.UsersAsync()).Single(x=>x.Id==user);await ws.SaveUserAsync(new(){Id=user,Login=u.Login,Name=u.Name,Version=u.Version,Roles=u.Roles.Append(role.Id).ToArray()});}
    // 预置角色按前缀通配授权，所以"当前账号不该有某项权限"的用例必须先把该项从所有角色上摘掉，否则预设会替它开门。
    internal static async Task<IReadOnlyList<Guid>> Strip(WorkspaceService ws,string permission)
    {var touched=new List<Guid>();foreach(var role in (await ws.RolesAsync()).Where(r=>r.Grants.Any(g=>g.Permission==permission))){role.Grants.RemoveAll(g=>g.Permission==permission);await ws.SaveRoleAsync(role);touched.Add(role.Id);}return touched;}
    internal static async Task Restore(WorkspaceService ws,IReadOnlyList<Guid> roles,string permission)
    {foreach(var role in (await ws.RolesAsync()).Where(r=>roles.Contains(r.Id))){role.Grants.Add(new Grant(permission,DataScope.All));await ws.SaveRoleAsync(role);}}
    internal static async Task<PrintTemplate> Publish(TemplateService templates,TemplateTrialService trials,string kind,string format)
    {var bytes=TemplateIntakeTests.Sample(kind,format);var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),kind,"正式打印模板"),"sample."+format,new MemoryStream(bytes));var t=await templates.GetAsync(id);await templates.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),true);t=await templates.GetAsync(id);await trials.GenerateAsync(id,t.Version);t=await templates.GetAsync(id);await trials.PublishAsync(new(id,t.Version,(await trials.ListAsync(id))[0].Id,true,true,true));return await templates.GetAsync(id);}
    internal static string Text(byte[] bytes){using var zip=new ZipArchive(new MemoryStream(bytes));return string.Join("\n",zip.Entries.Where(e=>e.FullName.EndsWith(".xml")).Select(e=>{using var reader=new StreamReader(e.Open());return reader.ReadToEnd();}));}
    sealed class Analyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken t)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
