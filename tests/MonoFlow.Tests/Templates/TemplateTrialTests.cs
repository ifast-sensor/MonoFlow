using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateTrialTests
{
    [Theory][InlineData("quotation","docx")][InlineData("quotation","xlsx")][InlineData("shipment","docx")][InlineData("shipment","xlsx")]
    public void Renderer_repeats_rows_cleans_samples_and_preserves_source(string kind,string format)
    {
        var source=TemplateIntakeTests.Sample(kind,format);var copy=source.ToArray();var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("source."+format,source);var mapping=TemplateIntakeTests.GoodMapping(kind,structure);
        foreach(var data in TemplateTrialData.Samples(kind))
        {
            var bytes=new OfficeTemplateRenderer().Render(format,kind,source,mapping,data);var texts=XmlTexts(bytes);Assert.DoesNotContain("SAMPLE_PRIVATE",texts);Assert.Contains(TemplateTrialData.Watermark,texts);Assert.Contains("TEST-000001",texts);
            var filled=inspector.Inspect("filled."+format,bytes);Assert.Equal(data.Items.Count,filled.Nodes.Count(n=>n.Text.StartsWith("测试产品")));Assert.Contains(filled.Nodes,n=>n.Text==data.Fields["customer.name"]);
            if(kind=="shipment")Assert.DoesNotContain("113.00",texts);
        }
        Assert.Equal(copy,source);
    }
    [Theory]
    [InlineData("quotation","docx")][InlineData("quotation","xlsx")]
    [InlineData("shipment","docx")][InlineData("shipment","xlsx")]
    [InlineData("contract","docx")][InlineData("contract","xlsx")]
    public void Separate_product_name_satisfies_review_and_renders_without_specification(string kind,string format)
    {
        var source=TemplateIntakeTests.Sample(kind,format);
        var inspector=new OfficeTemplateInspector();var structure=inspector.Inspect("source."+format,source);
        var mapping=TemplateIntakeTests.GoodMapping(kind,structure);
        var name=mapping.Bindings.Single(b=>b.Field=="item.name");name.Field="item.product_name";
        mapping.Validate(kind,structure,true);
        Assert.Empty(TemplateFields.MissingRequired(kind,mapping.Bindings.Select(b=>b.Field)));
        foreach(var sample in TemplateTrialData.Samples(kind))
        {
            Assert.All(sample.Items,item=>{
                Assert.Equal(item["item.product_name"]+"\n"+item["item.specification"],item["item.name"]);
                Assert.DoesNotContain(item["item.sku"],item["item.product_name"]);
            });
            var rendered=new OfficeTemplateRenderer().Render(format,kind,source,mapping,sample);
            var filled=inspector.Inspect("filled."+format,rendered);
            Assert.Contains(filled.Nodes,n=>n.Text==sample.Items[0]["item.product_name"]);
            Assert.DoesNotContain(sample.Items[0]["item.specification"],XmlTexts(rendered));
        }
        name.Field="$clear";
        Assert.Contains(TemplateFields.MissingRequired(kind,mapping.Bindings.Select(b=>b.Field)),f=>f.Code=="item.name");
        Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,true));
        name.Field="item.product_name";
        mapping.Bindings.Single(b=>b.Field=="item.quantity").Field="$clear";
        Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,true));
    }
    [Fact]
    public void Excel_formatting_outside_the_used_area_does_not_overflow_mapping_or_break_rendering()
    {
        var source=TemplateIntakeTests.Sample("quotation","xlsx");
        var original=new OfficeTemplateInspector().Inspect("template.xlsx",source);
        source=Modify(source,"xl/worksheets/sheet1.xml",xml=>xml.Replace("</sheetData>",string.Concat(Enumerable.Range(100,1000).Select(i=>$"<row r='{i}'><c r='XFD{i}' s='0'/></row>"))+"</sheetData>"));
        var inspected=new OfficeTemplateInspector().Inspect("template.xlsx",source);
        Assert.Equal(original.Nodes.Select(n=>n.Key),inspected.Nodes.Select(n=>n.Key));
        Assert.Contains(inspected.Notes,n=>n.Contains("1000"));
        var mapping=TemplateIntakeTests.GoodMapping("quotation",inspected);
        var output=new OfficeTemplateRenderer().Render("xlsx","quotation",source,mapping,TemplateTrialData.Samples("quotation")[0]);
        Assert.Contains("TEST-000001",XmlTexts(output));Assert.DoesNotContain("SAMPLE_PRIVATE",XmlTexts(output));
        // A real value outside the print/content range must never be silently omitted.
        var withValue=Modify(source,"xl/worksheets/sheet1.xml",xml=>xml.Replace("<c r='XFD1099' s='0'/>","<c r='XFD1099' t='inlineStr'><is><t>OUTSIDE_VALUE</t></is></c>"));
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("template.xlsx",withValue));
    }
    [Fact]
    public void Unsafe_or_unhandled_excel_features_fail_before_conversion()
    {
        var source=TemplateIntakeTests.Sample("quotation","xlsx");var structure=new OfficeTemplateInspector().Inspect("source.xlsx",source);var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);var sample=TemplateTrialData.Samples("quotation")[1];
        foreach(var extra in new[]{"<headerFooter><oddHeader>OLD_CUSTOMER</oddHeader></headerFooter>","<mergeCells><mergeCell ref='A19:A20'/></mergeCells>","<dataValidations/>","<rowBreaks/>"})
        {var bad=Modify(source,"xl/worksheets/sheet1.xml",s=>s.Replace("</worksheet>",extra+"</worksheet>"));Assert.Throws<RuleViolation>(()=>new OfficeTemplateRenderer().Render("xlsx","quotation",bad,mapping,sample));}
        var withShared=Modify(source,"xl/sharedStrings.xml",_=>"<sst xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><si><t>UNUSED_PRIVATE</t></si></sst>");Assert.DoesNotContain("UNUSED_PRIVATE",XmlTexts(new OfficeTemplateRenderer().Render("xlsx","quotation",withShared,mapping,sample)));
        sample.Fields["customer.name"]="=WEBSERVICE(\"https://never.invalid\")";var text=XmlTexts(new OfficeTemplateRenderer().Render("xlsx","quotation",source,mapping,sample));Assert.Contains("inlineStr",text);Assert.DoesNotContain("<f>",text);
    }
    [Fact]
    public void Word_split_runs_and_metadata_are_cleaned_without_losing_layout()
    {
        var source=TemplateIntakeTests.Sample("quotation","docx");source=Modify(source,"word/document.xml",s=>s.Replace("company.name","company.</w:t></w:r><w:r><w:t>name").Replace("<w:tbl>","<w:tbl><w:tblPr><w:tblW w:w='9000' w:type='dxa'/></w:tblPr>"));source=Modify(source,"docProps/core.xml",_=>"<core>OLD_AUTHOR_PRIVATE</core>");
        var structure=new OfficeTemplateInspector().Inspect("source.docx",source);var mapping=TemplateIntakeTests.GoodMapping("quotation",structure);var text=XmlTexts(new OfficeTemplateRenderer().Render("docx","quotation",source,mapping,TemplateTrialData.Samples("quotation")[0]));Assert.DoesNotContain("OLD_AUTHOR_PRIVATE",text);Assert.DoesNotContain("company.",text);Assert.Contains("9000",text);Assert.Contains("易单测试公司",text);
    }
    [Fact]
    public void Word_fill_keeps_drawings_removes_only_cleared_rows_and_repeats_reviewed_headers()
    {
        var source=Modify(TemplateIntakeTests.Sample("shipment","docx"),"word/document.xml",s=>s
            .Replace("<w:r><w:t>company.name", "<w:bookmarkStart w:id='7' w:name='company'/><w:r><w:drawing><logo xmlns='urn:test' id='fixed-logo'/></w:drawing></w:r><w:bookmarkEnd w:id='7'/><w:r><w:t>company.name")
            .Replace("<w:tbl><w:tr>","<w:tbl><w:tr><w:tc><w:p><w:r><w:t>固定表头</w:t></w:r></w:p></w:tc></w:tr><w:tr><w:trPr><w:trHeight w:val='300' w:hRule='exact'/></w:trPr>")
            .Replace("</w:tbl>","<w:tr><w:tc><w:p><w:r><w:t>旧样张行</w:t></w:r></w:p></w:tc></w:tr><w:tr><w:tc><w:p/></w:tc></w:tr></w:tbl><w:p w:rsidR='cleared'><w:r><w:t>旧备注</w:t></w:r></w:p><w:p w:rsidR='blank'/><w:p w:rsidR='section'><w:pPr><w:sectPr/></w:pPr><w:r><w:t>旧分节备注</w:t></w:r></w:p>"));
        var structure=new OfficeTemplateInspector().Inspect("source.docx",source);var mapping=TemplateIntakeTests.GoodMapping("shipment",structure);
        foreach(var node in structure.Nodes)
        {
            var binding=mapping.Bindings.Single(b=>b.Key==node.Key);
            if(node.Text=="固定表头")binding.Field="$keep";
            if(node.Group=="word/document.xml/row/4")binding.Field="$review";
            if(node.Text.Length==0)binding.Field="$review";
        }
        mapping.RowRoles["word/document.xml/row/1"]=TemplateRoles.Header;
        var output=new OfficeTemplateRenderer().Render("docx","shipment",source,mapping,TemplateTrialData.Samples("shipment")[1]);
        using var zip=new ZipArchive(new MemoryStream(output));using var stream=zip.GetEntry("word/document.xml")!.Open();var doc=XDocument.Load(stream);
        XNamespace w="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
        Assert.Single(doc.Descendants(w+"drawing"));Assert.Single(doc.Descendants(w+"bookmarkStart"));
        Assert.Contains("fixed-logo",doc.ToString());Assert.DoesNotContain("旧样张行",doc.ToString());
        Assert.Equal(47,doc.Descendants(w+"tr").Count());Assert.Single(doc.Descendants(w+"tblHeader"));
        Assert.DoesNotContain(doc.Descendants(w+"p"),p=>(string?)p.Attribute(w+"rsidR")=="cleared");
        Assert.Contains(doc.Descendants(w+"p"),p=>(string?)p.Attribute(w+"rsidR")=="blank");
        Assert.Contains(doc.Descendants(w+"p"),p=>(string?)p.Attribute(w+"rsidR")=="section"&&p.Descendants(w+"sectPr").Any());
        Assert.All(doc.Descendants(w+"trHeight"),h=>Assert.Equal("atLeast",(string?)h.Attribute(w+"hRule")));
    }
    [Fact]
    public void Quotation_offers_our_bank_fields_and_no_field_code_repeats()
    {
        var quotation=TemplateFields.For("quotation");
        foreach(var code in new[]{"party.account_name","party.bank_name","party.bank_account","party.bank_code"})Assert.Contains(code,quotation.Select(f=>f.Code));
        Assert.All(TemplateFields.For("quotation").Concat(TemplateFields.For("contract")).Concat(TemplateFields.For("shipment")),f=>Assert.False(f.Code.StartsWith("party.")&&f.Required));
        foreach(var kind in new[]{"quotation","contract"})Assert.Contains(TemplateFields.For(kind),f=>f.Code=="handler.phone"&&!f.Required);
        foreach(var kind in new[]{"quotation","contract","shipment"}){var fields=TemplateFields.For(kind);Assert.Equal(fields.Count,fields.Select(f=>f.Code).Distinct().Count());}
    }
    [Fact]
    public void EachDocumentOffersOnlyTheFieldsItsPrintSourceFills()
    {
        // A code the print source never writes prints a blank the template author cannot predict, so each kind offers
        // only what it actually carries. Elsewhere the same code survives as a legacy binding that keeps rendering the
        // blank it always rendered, and it is never required, so an old template can still be completed.
        foreach(var kind in new[]{"quotation","contract","shipment"})
        {
            var offered=TemplateFields.For(kind).Select(f=>f.Code).ToArray();
            var retired=TemplateFields.For(kind,true).Select(f=>f.Code).Except(offered,StringComparer.Ordinal).ToArray();
            Assert.DoesNotContain(TemplateFields.For(kind,true),f=>retired.Contains(f.Code)&&f.Required);
            Assert.All(retired,code=>Assert.Contains("旧绑定",TemplateFields.For(kind,true).Single(f=>f.Code==code).Label));
            if(kind=="shipment")
            {
                Assert.Contains("document.note",offered);
                Assert.DoesNotContain("item.kind",offered);Assert.DoesNotContain("item.description",offered);
                Assert.Contains("item.kind",retired);Assert.Contains("item.description",retired);
            }
            else
            {
                Assert.Contains("item.kind",offered);Assert.Contains("item.description",offered);
                Assert.DoesNotContain("document.note",offered);Assert.Contains("document.note",retired);
            }
        }
    }
    [PostgreSqlFact]
    public Task Cleanup_keeps_acceptance_published_and_latest_sets_without_changing_template_content()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
        await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");
        var current=new FixedUser(user);var ws=new WorkspaceService(current,db);await DocumentPrintTests.GrantAll(ws,user);
        var renderer=new ControlledOfficeRenderer();var service=new TemplateService(current,db,new OfficeTemplateInspector(),new NoAnalyzer());var trials=new TemplateTrialService(current,db,renderer);
        var id=Guid.NewGuid();await service.UploadAsync(new(id,0,Guid.NewGuid(),"shipment","清理测试"),"source.docx",new MemoryStream(TemplateIntakeTests.Sample("shipment","docx")));
        var t=await service.GetAsync(id);await service.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(t.Kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),true);
        async Task<TemplateTrial> Generate(){t=await service.GetAsync(id);await trials.GenerateAsync(id,t.Version);return (await trials.ListAsync(id))[0];}
        var published=await Generate();t=await service.GetAsync(id);await trials.PublishAsync(new(id,t.Version,published.Id,true,true,true));
        t=await service.GetAsync(id);await trials.DisableAsync(id,t.Version); // Ever published remains protected after disabling.
        var obsolete=await Generate();var acceptance=await Generate();renderer.Fail=true;var latest=await Generate();
        t=await service.GetAsync(id);var before=t;
        await Assert.ThrowsAsync<RuleViolation>(()=>trials.CleanupAsync(id,t.Version-1));
        Assert.Equal(1,await trials.CleanupAsync(id,t.Version));
        var kept=await trials.ListAsync(id);Assert.Equal(3,kept.Count);
        Assert.Contains(kept,x=>x.Id==published.Id);Assert.Contains(kept,x=>x.Id==acceptance.Id);Assert.Contains(kept,x=>x.Id==latest.Id);
        await Assert.ThrowsAsync<RuleViolation>(()=>trials.DownloadAsync(obsolete.Artifacts[0].Id));
        Assert.NotEmpty((await trials.DownloadAsync(published.Artifacts[0].Id)).Data);
        Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_trial_files WHERE trial_id=@Id",obsolete));
        t=await service.GetAsync(id);Assert.Equal(before.MappingJson,t.MappingJson);Assert.Equal(before.RevisionId,t.RevisionId);Assert.Equal(before.Sha256,t.Sha256);
        Assert.Equal(0,await trials.CleanupAsync(id,t.Version));
        Assert.Contains(await ws.AuditAsync(),a=>a.Action=="template.trials.cleanup");
        var noAccess=new UserEdit{Login="no-template",Name="无模板权限",Password="long-test-password",Roles=[]};await ws.SaveUserAsync(noAccess);
        await Assert.ThrowsAsync<RuleViolation>(()=>new TemplateTrialService(new FixedUser(noAccess.Id),db,renderer).CleanupAsync(id,t.Version));
        await Assert.ThrowsAsync<RuleViolation>(()=>trials.CleanupAsync(Guid.NewGuid(),1));
    });
    [Fact]
    public void Cleanup_never_selects_running_trials()
    {
        var template=new PrintTemplate{RevisionId=Guid.NewGuid(),MappingId=Guid.NewGuid()};
        var running=new TemplateTrial{Id=Guid.NewGuid(),Status="running"};
        var latest=new TemplateTrial{Id=Guid.NewGuid(),Status="failed"};
        Assert.Empty(TemplateTrial.CleanupCandidates([latest,running],template));
    }
    [PostgreSqlFact]
    public Task Trials_bind_immutable_versions_gate_publication_and_reauthorize_outputs()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var current=new FixedUser(user);var ws=new WorkspaceService(current,db);var renderer=new ControlledOfficeRenderer();var service=new TemplateService(current,db,new OfficeTemplateInspector(),new NoAnalyzer());var trials=new TemplateTrialService(current,db,renderer);
        var role=new RoleInfo{Name="模板验收",Grants=[new("template.manage",DataScope.All)]};await ws.SaveRoleAsync(role);var admin=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=user,Login=admin.Login,Name=admin.Name,Version=admin.Version,Roles=admin.Roles.Append(role.Id).ToArray()});
        await DocumentPrintTests.Strip(ws,"template.use");await DocumentPrintTests.Strip(ws,"template.publish"); // 试打与发布权限由下文按步显式授予，不能来自预置角色。
        var source=TemplateIntakeTests.Sample("quotation","docx");var cmd=new TemplateUpload(Guid.NewGuid(),0,Guid.NewGuid(),"quotation","试打模板");await service.UploadAsync(cmd,"source.docx",new MemoryStream(source));var t=await service.GetAsync(cmd.Id);await Assert.ThrowsAsync<RuleViolation>(()=>trials.GenerateAsync(t.Id,t.Version));
        var mapping=TemplateIntakeTests.GoodMapping(t.Kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!);await service.SaveMappingAsync(t.Id,t.Version,mapping,true);t=await service.GetAsync(t.Id);
        Assert.True(await trials.GenerateAsync(t.Id,t.Version));var first=Assert.Single(await trials.ListAsync(t.Id));Assert.Equal("ready",first.Status);Assert.Equal(3,first.Artifacts.Count);Assert.All(first.Artifacts,f=>Assert.Equal("docx",f.Format));t=await service.GetAsync(t.Id);var publish=new TemplatePublish(t.Id,t.Version,first.Id,true,true,true);await Assert.ThrowsAsync<RuleViolation>(()=>trials.PublishAsync(publish));
        role=(await ws.RolesAsync()).Single(r=>r.Id==role.Id);role.Grants=role.Grants.Append(new("template.publish",DataScope.All)).Append(new("template.use",DataScope.All)).ToList();await ws.SaveRoleAsync(role);
        await Assert.ThrowsAsync<RuleViolation>(()=>trials.PublishAsync(publish with{LayoutChecked=false}));await trials.PublishAsync(publish);t=await service.GetAsync(t.Id);Assert.NotNull(t.PublishedId);var publication=t.PublishedId;
        await sql.ExecuteAsync("UPDATE print_template_trials SET converter='legacy-pdf-converter' WHERE id=@id",new{id=first.Id});await trials.PublishAsync(publish with{Version=t.Version});t=await service.GetAsync(t.Id);
        var defaults=new TemplateDefaultService(current,db);var defaultRule=new TemplateDefault{Kind="quotation",Language="zh-CN",PublicationId=publication!.Value};var defaultKey=Guid.NewGuid();await defaults.SaveAsync(defaultRule,defaultKey);await defaults.SaveAsync(defaultRule,defaultKey);Assert.Equal(publication,(await defaults.ResolveAsync("quotation","zh-CN"))!.PublicationId);Assert.Null(await defaults.ResolveAsync("quotation","en-US"));await Assert.ThrowsAsync<RuleViolation>(()=>defaults.SaveAsync(defaultRule,Guid.NewGuid()));await Assert.ThrowsAsync<RuleViolation>(()=>defaults.SaveAsync(new(){Kind="shipment",Language="zh-CN",PublicationId=publication.Value},Guid.NewGuid()));
        var bytes=(await trials.DownloadAsync(first.Artifacts.First().Id)).Data;Assert.NotEmpty(bytes);
        await service.SaveMappingAsync(t.Id,t.Version,mapping,true);t=await service.GetAsync(t.Id);Assert.Equal(publication,t.PublishedId);await Assert.ThrowsAsync<RuleViolation>(()=>trials.PublishAsync(publish with{Version=t.Version}));
        // Snapshot changed during rendering: old output is historical only.
        var once=false;renderer.During=async()=>{if(once)return;once=true;var now=await service.GetAsync(t.Id);await service.SaveMappingAsync(t.Id,now.Version,mapping,true);};await trials.GenerateAsync(t.Id,t.Version);renderer.During=null;t=await service.GetAsync(t.Id);var stale=(await trials.ListAsync(t.Id))[0];await Assert.ThrowsAsync<RuleViolation>(()=>trials.PublishAsync(new(t.Id,t.Version,stale.Id,true,true,true)));
        renderer.Fail=true;await trials.GenerateAsync(t.Id,t.Version);var failed=(await trials.ListAsync(t.Id))[0];Assert.Equal("failed",failed.Status);Assert.Empty(failed.Artifacts);renderer.Fail=false;t=await service.GetAsync(t.Id);
        using(var cancel=new CancellationTokenSource()){cancel.Cancel();await trials.GenerateAsync(t.Id,t.Version,cancel.Token);}Assert.Equal("failed",(await trials.ListAsync(t.Id))[0].Status);t=await service.GetAsync(t.Id);
        await trials.GenerateAsync(t.Id,t.Version);var ready=(await trials.ListAsync(t.Id))[0];t=await service.GetAsync(t.Id);renderer.Engine="changed-environment";await Assert.ThrowsAsync<RuleViolation>(()=>trials.PublishAsync(new(t.Id,t.Version,ready.Id,true,true,true)));renderer.Engine=new OfficeTemplateRenderer().Engine;
        await trials.DisableAsync(t.Id,t.Version);Assert.Null((await service.GetAsync(t.Id)).PublishedId);Assert.Null(await defaults.ResolveAsync("quotation","zh-CN"));Assert.Equal(bytes,(await trials.DownloadAsync(first.Artifacts.First().Id)).Data);
        var otherCompany=Guid.NewGuid();var otherUser=Guid.NewGuid();var otherRole=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@otherCompany,'其他公司');INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@otherUser,@otherCompany,'other','其他','unused');INSERT INTO roles(id,company_id,name) VALUES(@otherRole,@otherCompany,'模板');INSERT INTO role_grants VALUES(@otherCompany,@otherRole,'template.manage','All');INSERT INTO user_roles VALUES(@otherCompany,@otherUser,@otherRole)",new{otherCompany,otherUser,otherRole});var other=new TemplateTrialService(new FixedUser(otherUser),db,renderer);Assert.Empty(await other.ListAsync(t.Id));await Assert.ThrowsAsync<RuleViolation>(()=>other.DownloadAsync(first.Artifacts[0].Id));
        // A timed-out task cannot be resurrected by a late rendering result.
        t=await service.GetAsync(t.Id);var expired=false;renderer.During=async()=>{if(expired)return;expired=true;await sql.ExecuteAsync("UPDATE print_template_trials SET deadline=now()-interval '1 second' WHERE status='running'");await trials.RecoverAsync(t.Id);};Assert.False(await trials.GenerateAsync(t.Id,t.Version));Assert.Equal("failed",(await trials.ListAsync(t.Id))[0].Status);Assert.Empty((await trials.ListAsync(t.Id))[0].Artifacts);
        // Revocation during IO must not store the late result or allow subsequent downloads.
        t=await service.GetAsync(t.Id);renderer.During=()=>sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='template.manage'");await Assert.ThrowsAsync<RuleViolation>(()=>trials.GenerateAsync(t.Id,t.Version));await Assert.ThrowsAsync<RuleViolation>(()=>trials.DownloadAsync(first.Artifacts[0].Id));
        Assert.All(await ws.AuditAsync(),a=>Assert.DoesNotContain("SAMPLE_PRIVATE",a.Details));
    });
    [PostgreSqlFact]
    public Task Default_options_keep_kind_language_and_published_revision_separate()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
        await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");
        var current=new FixedUser(user);var ws=new WorkspaceService(current,db);
        var role=new RoleInfo{Name="默认模板验收",Grants=[new("template.manage",DataScope.All),new("template.publish",DataScope.All),new("template.use",DataScope.All)]};
        await ws.SaveRoleAsync(role);var admin=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=user,Login=admin.Login,Name=admin.Name,Version=admin.Version,Roles=admin.Roles.Append(role.Id).ToArray()});
        var service=new TemplateService(current,db,new OfficeTemplateInspector(),new NoAnalyzer());
        var trials=new TemplateTrialService(current,db,new OfficeTemplateRenderer());var defaults=new TemplateDefaultService(current,db);
        foreach(var kind in new[]{"quotation","shipment","contract"})
        {
            var source=TemplateIntakeTests.Sample(kind,"docx");var id=Guid.NewGuid();
            await service.UploadAsync(new(id,0,Guid.NewGuid(),kind,"默认模板"),"source.docx",new MemoryStream(source));
            var t=await service.GetAsync(id);Assert.Empty((await defaults.OptionsAsync(kind)).Publications);
            await service.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),true);
            t=await service.GetAsync(id);await trials.GenerateAsync(id,t.Version);var trial=Assert.Single(await trials.ListAsync(id));t=await service.GetAsync(id);
            await trials.PublishAsync(new(id,t.Version,trial.Id,true,true,true));t=await service.GetAsync(id);
            var publication=t.PublishedId!.Value;var options=await defaults.OptionsAsync(kind);Assert.Null(options.Chinese);Assert.Null(options.English);
            Assert.Equal(publication,Assert.Single(options.Publications).Id);
            await defaults.SaveAsync(new(){Kind=kind,Language="zh-CN",PublicationId=publication},Guid.NewGuid());
            options=await defaults.OptionsAsync(kind);Assert.Equal(publication,options.Chinese!.PublicationId);Assert.Null(options.English);
            await defaults.SaveAsync(new(){Kind=kind,Language="en-US",PublicationId=publication},Guid.NewGuid());
            await service.UploadAsync(new(id,t.Version,Guid.NewGuid(),kind,t.Name),"revision2.docx",new MemoryStream(Modify(source,"word/document.xml",xml=>xml.Replace("SAMPLE_PRIVATE","UPDATED_SAMPLE"))));
            Assert.Equal(2,(await service.GetAsync(id)).Revision);options=await defaults.OptionsAsync(kind);
            Assert.Equal(1,Assert.Single(options.Publications).Revision);Assert.Equal(publication,options.Chinese!.PublicationId);Assert.Equal(publication,options.English!.PublicationId);
        }
        var quotes=await defaults.OptionsAsync("quotation");var shipments=await defaults.OptionsAsync("shipment");
        Assert.NotEqual(quotes.Chinese!.PublicationId,shipments.Chinese!.PublicationId);
        await DocumentPrintTests.Strip(ws,"template.publish"); // 收回发布权限要覆盖所有角色，含预置的业务数据管理员。
        Assert.Single((await defaults.OptionsAsync("shipment")).Publications);
        await Assert.ThrowsAsync<RuleViolation>(()=>defaults.SaveAsync(shipments.Chinese!,Guid.NewGuid()));
    });
    static string XmlTexts(byte[] bytes){using var zip=new ZipArchive(new MemoryStream(bytes));return string.Join("\n",zip.Entries.Where(e=>e.FullName.EndsWith(".xml")).Select(e=>{using var reader=new StreamReader(e.Open());return reader.ReadToEnd();}));}
    static byte[] Modify(byte[] bytes,string part,Func<string,string> change){using var ms=new MemoryStream();ms.Write(bytes);using(var zip=new ZipArchive(ms,ZipArchiveMode.Update,true)){var entry=zip.GetEntry(part);var text="";if(entry is not null){using(var reader=new StreamReader(entry.Open()))text=reader.ReadToEnd();entry.Delete();}using var writer=new StreamWriter(zip.CreateEntry(part).Open());writer.Write(change(text));}return ms.ToArray();}
    sealed class NoAnalyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken c)=>Task.FromResult(new TemplateAnalysisResult(null));}
}
