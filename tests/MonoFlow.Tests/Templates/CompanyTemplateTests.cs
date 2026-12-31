using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
using Dapper;
using Npgsql;
using System.Text.Json;
namespace MonoFlow.Tests;

public sealed class CompanyTemplateTests
{
    static string Root=>Path.GetFullPath("../../../../../docs/打印模板",AppContext.BaseDirectory);
    public static TheoryData<string,string> Templates=>new()
    {
        {"shipment","终端用户标准发货清单.docx"},{"quotation","终端用户报价模板.xlsx"},
        {"contract","零星配件合同模板.docx"},{"contract","整套超声系统合同模板.docx"},
        {"contract","技术服务合同模板.docx"},{"contract","租赁合同模板.docx"}
    };
    [Theory,MemberData(nameof(Templates))]
    public void Prepared_company_templates_bind_without_model_and_render_all_scenarios(string kind,string filename)
    {
        var bytes=File.ReadAllBytes(Path.Combine(Root,filename));var inspector=new OfficeTemplateInspector();
        var structure=inspector.Inspect(filename,bytes);Assert.Empty(structure.Blockers);
        var mapping=TemplatePlaceholders.Read(kind,structure);Assert.NotNull(mapping);mapping.Validate(kind,structure,true);
        var output=Environment.GetEnvironmentVariable("MONOFLOW_TEMPLATE_QA_DIR");
        foreach(var sample in TemplateTrialData.Samples(kind))
        {
            var rendered=new OfficeTemplateRenderer().Render(Path.GetExtension(filename)[1..],kind,bytes,mapping,sample);
            var filled=inspector.Inspect(filename,rendered);
            Assert.DoesNotContain(filled.Nodes,n=>n.Text.Contains("{{")||n.Text.Contains("}}"));
            Assert.Contains(filled.Nodes,n=>n.Text.Contains("TEST-000001"));
            if(output is not null){var folder=Path.Combine(output,sample.Scenario);Directory.CreateDirectory(folder);File.WriteAllBytes(Path.Combine(folder,filename),rendered);}
        }
    }
    [Fact]
    public void Quotation_long_wrapped_content_grows_without_changing_short_row_heights()
    {
        var bytes=File.ReadAllBytes(Path.Combine(Root,"终端用户报价模板.xlsx"));
        var mapping=TemplatePlaceholders.Read("quotation",new OfficeTemplateInspector().Inspect("quote.xlsx",bytes))!;
        double Height(byte[] data,int row)
        {
            using var zip=new System.IO.Compression.ZipArchive(new MemoryStream(data));
            using var stream=zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            System.Xml.Linq.XNamespace ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            return (double)System.Xml.Linq.XDocument.Load(stream).Descendants(ns+"row").Single(x=>(int)x.Attribute("r")! ==row).Attribute("ht")!;
        }
        var samples=TemplateTrialData.Samples("quotation").ToArray();
        byte[] Render(string scenario)=>new OfficeTemplateRenderer().Render("xlsx","quotation",bytes,mapping,samples.Single(s=>s.Scenario==scenario));
        var shortOutput=Render("single");var longOutput=Render("long");
        Assert.Equal(Height(bytes,5),Height(shortOutput,5));
        Assert.True(Height(longOutput,1)>Height(shortOutput,1));
        Assert.True(Height(longOutput,5)>Height(shortOutput,5));
    }
    [Fact]
    public void Markers_are_typed_fields_not_expressions_and_do_not_complete_review()
    {
        TemplateStructure Structure(string text)=>new(){Nodes=[new("p1","第一段",text,"")]};
        Assert.Null(TemplatePlaceholders.Read("contract",Structure("普通合同")));
        foreach(var text in new[]{"{{unknown.field}}","{{customer.name}}{{document.number}}","{{customer.name","{{item.quantity}}"})
            Assert.Throws<RuleViolation>(()=>TemplatePlaceholders.Read("contract",Structure(text)));
        var s=Structure("甲方：{{customer.name}}");var mapping=TemplatePlaceholders.Read("contract",s)!;
        Assert.Equal("甲方：客户",mapping.Bindings.Single().Resolve("",new Dictionary<string,string>{{"customer.name","客户"}}));
        Assert.Throws<RuleViolation>(()=>mapping.Validate("contract",s,true));
    }

    [PostgreSqlFact]
    public Task Prepared_templates_follow_upload_review_publish_and_saved_document_generation()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var priced=await f.Workspace.ProductAsync(f.Product.Id);
        await f.Workspace.SetDefaultSkuPricesAsync(priced.Id,priced.Version,[new(){Minimum=1,GrossUnitPrice=200,TaxRate=13},new(){Minimum=200,GrossUnitPrice=20,TaxRate=13}]);
        await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="测试主体",Default=true,Profile=new(){Name="示例仪器科技有限公司",Contact="商务经办人",Phone="010-00000000",Address="示例市开发区",BankName="测试银行",BankAccount="000000000001"}},Guid.NewGuid());
        var contact=new ContactSnapshot(null,"合同联系人","13800000000","");
        List<QuoteLineInput> Lines()=>[new(){ProductId=f.Product.Id,Quantity=1,GrossUnitPrice=200,TaxRate=13},new(){ProductId=f.Product.Id,Quantity=200,GrossUnitPrice=20,TaxRate=13}];
        var quote=new QuoteDraft{CustomerId=f.Customer.Id,Title="客户 · 超声测量配件",Contact=contact,PriceBasis=PricingCalculator.Inclusive,Terms="含税报价；供货及验收按双方确认的规格执行。",Lines=Lines()};await f.Sales.SaveQuoteAsync(quote,Guid.NewGuid());var q=await f.Sales.QuoteAsync(quote.Id);Assert.Equal(4200,q.Gross);
        var order=new OrderDraft{CustomerId=f.Customer.Id,Title=quote.Title,Contact=contact,PriceBasis=PricingCalculator.Inclusive,Lines=Lines()};await f.Sales.SaveDirectOrderAsync(order,Guid.NewGuid());var o=await f.Sales.OrderAsync(order.Id);await f.Sales.ConfirmAsync(new(o.Id,o.Version,Guid.NewGuid()));
        var contracts=new ContractService(f.User,f.Db);var contract=new ContractDraft{OrderId=o.Id,Title="客户 · 超声测量产品合同",Contact=contact,Terms="规格、服务范围及验收要求按双方书面确认执行。",Payments=[new(){Label="合同款",Trigger="约定日期",DueDate=BusinessDate.Today.AddDays(7),Amount=4200}]};await contracts.SaveAsync(contract,Guid.NewGuid());var c=await contracts.GetAsync(contract.Id);
        var rental=new ContractDraft{IndependentRental=true,CustomerId=f.Customer.Id,Title="客户 · 超声监测设备租赁合同",Contact=contact,EffectiveFrom=BusinessDate.Today,EffectiveTo=BusinessDate.Today.AddMonths(3),Amount=4200,Payments=[new(){Label="租金",Trigger="约定日期",DueDate=BusinessDate.Today.AddDays(7),Amount=4200}],Terms="租赁设备交付、使用场地和归还要求按双方书面确认执行。",Lines=[new(){ProductId=f.Product.Id,Quantity=2}]};await contracts.SaveAsync(rental,Guid.NewGuid());var r=await contracts.GetAsync(rental.Id);
        var ships=new ShipmentService(f.User,f.Db);var shipment=new ShipmentDraft{OrderId=o.Id,Recipient="收货联系人",Phone="13800000000",Address="浙江省桐乡市测试路2589号",Lines=o.Lines.Select(l=>new ShipmentLineDraft{OrderItemId=l.Id,Quantity=l.Quantity}).ToList()};await ships.SaveAsync(shipment,Guid.NewGuid());var s=await ships.GetAsync(shipment.Id);
        var renderer=new OfficeTemplateRenderer();var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new NoModelAnalyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);var prints=new DocumentPrintService(f.User,f.Db,renderer);
        foreach(var row in Templates)
        {
            var kind=(string)row[0];var name=(string)row[1];var id=Guid.NewGuid();
            await templates.UploadAsync(new(id,0,Guid.NewGuid(),kind,Path.GetFileNameWithoutExtension(name)),name,new MemoryStream(File.ReadAllBytes(Path.Combine(Root,name))));
            var t=await templates.GetAsync(id);Assert.NotNull(t.MappingId);Assert.NotEqual("reviewed",t.State);
            Assert.True(await templates.AnalyzeAsync(id,t.Version));t=await templates.GetAsync(id);
            await templates.SaveMappingAsync(id,t.Version,JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!,true);t=await templates.GetAsync(id);
            Assert.True(await trials.GenerateAsync(id,t.Version));t=await templates.GetAsync(id);await trials.PublishAsync(new(id,t.Version,(await trials.ListAsync(id))[0].Id,true,true,true));t=await templates.GetAsync(id);
            var target=kind=="quotation"?new PrintTarget(kind,q.Id,q.Revision):kind=="shipment"?new PrintTarget(kind,s.Id):new PrintTarget(kind,name.Contains("租赁")?r.Id:c.Id,1);
            var workspace=await prints.GetAsync(target);var output=await prints.GenerateAsync(new(target,workspace.Version,t.PublishedId!.Value,Guid.NewGuid()));var file=await prints.DownloadAsync(output,false);var text=DocumentPrintTests.Text(file.Data);
            Assert.DoesNotContain("{{",text);Assert.DoesNotContain("备货草稿",text);Assert.DoesNotContain("测试样张",text);Assert.Contains(workspace.Number,text);
            if(kind=="quotation"){Assert.Contains("4200.00",text);Assert.DoesNotContain("20.001",text);}
            if(Environment.GetEnvironmentVariable("MONOFLOW_TEMPLATE_QA_DIR") is {} folder){Directory.CreateDirectory(Path.Combine(folder,"saved"));File.WriteAllBytes(Path.Combine(folder,"saved",name),file.Data);}
        }
    });
    sealed class NoModelAnalyzer:ITemplateAnalyzer
    {
        public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot snapshot,CancellationToken token)=>throw new InvalidOperationException("Explicit placeholders must not call a model.");
    }

    // Explicit local acceptance run: reads existing documents and exports to a private QA directory.
    // It never migrates, publishes templates, creates outputs in the database or advances document states.
    [Fact]
    public async Task Export_existing_documents_when_local_acceptance_is_requested()
    {
        var output=Environment.GetEnvironmentVariable("MONOFLOW_ACTUAL_TEMPLATE_QA_DIR");if(output is null)return;
        var repo=Path.GetFullPath("../..",Root);
        using var config=JsonDocument.Parse(File.ReadAllText(Path.Combine(repo,"src/MonoFlow.Web/appsettings.Development.json")));
        var cs=config.RootElement.GetProperty("ConnectionStrings").GetProperty("MonoFlow").GetString()!;
        await using var db=new Database(cs);await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();
        var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE active ORDER BY (login='admin') DESC,created_at LIMIT 1");
        var sources=new Dictionary<string,DocumentPrintSource>();var missing=new List<string>();
        foreach(var kind in new[]{"quotation","contract","shipment"})
        {
            var query=kind switch{"quotation"=>"SELECT id FROM quotations ORDER BY updated_at DESC LIMIT 1","contract"=>"SELECT id FROM contracts WHERE order_id IS NOT NULL ORDER BY updated_at DESC LIMIT 1",_=>"SELECT id FROM shipments ORDER BY updated_at DESC LIMIT 1"};
            var id=await sql.ExecuteScalarAsync<Guid>(query);if(id==Guid.Empty){missing.Add(kind);continue;}
            sources[kind]=await db.RunAsync(async workspace=>await DocumentPrintService.Source(workspace,await workspace.ActorAsync(user),new(kind,id)));
        }
        Directory.CreateDirectory(output);var report=new List<object>();
        foreach(var row in Templates)
        {
            var kind=(string)row[0];var filename=(string)row[1];if(filename.Contains("租赁")||!sources.ContainsKey(kind))continue;
            var bytes=File.ReadAllBytes(Path.Combine(Root,filename));var structure=new OfficeTemplateInspector().Inspect(filename,bytes);
            var mapping=TemplatePlaceholders.Read(kind,structure)!;var source=sources[kind];
            var rendered=new OfficeTemplateRenderer().Render(Path.GetExtension(filename)[1..],kind,bytes,mapping,source.Data);
            File.WriteAllBytes(Path.Combine(output,filename),rendered);
            report.Add(new{filename,source.Number,source.Version,itemCount=source.Data.Items.Count});
        }
        File.WriteAllText(Path.Combine(output,"verification.json"),JsonSerializer.Serialize(new{generated=report,missingKinds=missing}));
    }
}
