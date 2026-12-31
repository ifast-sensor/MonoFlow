using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class TemplateIntakeTests
{
    [Theory]
    [InlineData("quotation","docx")][InlineData("quotation","xlsx")][InlineData("shipment","docx")][InlineData("shipment","xlsx")]
    public void Both_document_kinds_accept_both_formats_and_require_valid_bindings(string kind,string format)
    {
        var structure=new OfficeTemplateInspector().Inspect("sample."+format,Sample(kind,format));Assert.Empty(structure.Blockers);
        var mapping=GoodMapping(kind,structure);mapping.Validate(kind,structure,true);
        // A fixed value cannot substitute for a required dynamic field.
        var first=mapping.Bindings[0];var bound=first.Field;first.Field="$keep";
        Assert.Contains("缺少必需字段",Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,true)).Message);
        first.Field=bound;mapping.Validate(kind,structure,true);
        mapping.RepeatGroup="";Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,true));
        mapping.RepeatGroup="injected-row";Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,false));
        mapping=GoodMapping(kind,structure);mapping.Bindings[0].Field="execute.sql";Assert.Throws<RuleViolation>(()=>mapping.Validate(kind,structure,false));
    }
    [Fact]
    public void AMappingFromAnOlderGrammarNamesBothParsersAndAsksForANewRevision()
    {
        var structure=new OfficeTemplateInspector().Inspect("sample.docx",Sample("shipment","docx"));
        var mapping=TemplateMapping.Empty(structure);
        Assert.Equal(TemplateStructure.CurrentParser,mapping.Parser);
        Assert.Equal(TemplateStructure.CurrentParserRevision,structure.ParserRevision);
        // Grammar drift: the same source now yields different positions, so generation must ask for a re-upload instead of a page reload.
        mapping.Parser=TemplateStructure.ParserPrefix+"3";
        var drifted=new TemplateStructure{Parser=TemplateStructure.ParserPrefix+"5"};
        drifted.Nodes.AddRange(structure.Nodes.Select(n=>n with{Key="other-"+n.Key}));
        var error=Assert.Throws<RuleViolation>(()=>mapping.Validate("shipment",drifted,true));
        Assert.Contains("openxml-structure-v3",error.Message);
        Assert.Contains("openxml-structure-v5",error.Message);
        Assert.Contains("重新上传",error.Message);
        Assert.DoesNotContain("请重新加载",error.Message);
        // Layout facts only exist for grammars that actually record them.
        Assert.False(new TemplateStructure{Parser=TemplateStructure.ParserPrefix+"3",PageWidth=8306}.HasLayout);
        Assert.True(new TemplateStructure{Parser=TemplateStructure.ParserPrefix+"4",PageWidth=8306}.HasLayout);
    }
    [Theory]
    [InlineData("docx")][InlineData("xlsx")]
    public void Legacy_unchecked_fixed_content_completes_without_reconfirmation(string format)
    {
        var structure=new OfficeTemplateInspector().Inspect("sample."+format,Sample("quotation",format));
        var mapping=GoodMapping("quotation",structure);
        var fixedBinding=mapping.Bindings.First(b=>b.Field=="$clear"&&structure.Nodes.Single(n=>n.Key==b.Key).Formula is null);
        fixedBinding.Field="$keep";
        var legacy=System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(mapping))!;
        foreach(var binding in legacy["Bindings"]!.AsArray())binding!["Checked"]=false;
        var restored=legacy.Deserialize<TemplateMapping>()!;
        restored.Validate("quotation",structure,true);
        Assert.Equal("$keep",restored.Bindings.Single(b=>b.Key==fixedBinding.Key).Field);
        Assert.DoesNotContain("Checked",JsonSerializer.Serialize(restored));
        var context=JsonSerializer.Serialize(TemplateReadContext.Create("quotation",structure,restored));
        Assert.DoesNotContain("fixedToConfirm",context);Assert.DoesNotContain("\"checked\"",context);
    }
    [Theory]
    [InlineData("macro")][InlineData("external")][InlineData("path")][InlineData("dtd")][InlineData("duplicate")][InlineData("bomb")]
    public void Unsafe_packages_are_rejected_before_model_calls(string attack)
    {
        var entries=Entries("quotation","docx");
        switch(attack)
        {
            case "macro":entries.Add(("word/vbaProject.bin","bytes"));break;
            case "external":entries.Add(("word/_rels/document.xml.rels","<Relationships><Relationship Id='x' TargetMode='External' Target='http://private/secret'/></Relationships>"));break;
            case "path":entries.Add(("../secret.xml","bad"));break;
            case "dtd":entries.Add(("word/_rels/document.xml.rels","<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///private/secret'>]><x>&e;</x>"));break;
            case "duplicate":entries.Add(entries[0]);break;
            case "bomb":entries.Add(("word/large.xml",new string('x',17*1024*1024)));break;
        }
        Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("sample.docx",Zip(entries)));
    }
    [Fact]
    public void Hidden_formula_and_comments_block_completion_without_execution()
    {
        var entries=Entries("shipment","xlsx");entries=entries.Select(e=>(e.Name,e.Text.Replace("name='Main'","name='Main' state='hidden'").Replace("<v>","<f>WEBSERVICE(\"https://example.invalid\")</f><v>"))).ToList();entries.Add(("xl/comments1.xml","<comments/>"));
        // Insert a formula even when fixture cells contain inline strings only.
        entries=entries.Select(e=>(e.Item1,e.Item2.Replace("<is>","<f>1+1</f><is>"))).ToList();
        var structure=new OfficeTemplateInspector().Inspect("sample.xlsx",Zip(entries));Assert.Contains(structure.Blockers,x=>x.Contains("隐藏"));Assert.Contains(structure.Nodes,x=>x.Formula is not null);Assert.Contains(structure.Blockers,x=>x.Contains("批注"));Assert.Throws<RuleViolation>(()=>GoodMapping("shipment",structure).Validate("shipment",structure,true));
    }
    [Fact]
    public void ADocumentSavedByWordKeepsItsLayoutAndInertBrowsingLink()
    {
        // Word always writes separator-only footnote and endnote parts and marks every hyperlink External; neither may cost a real document its template.
        var bytes=Zip(WordFixture("shipment","docx"));var structure=new OfficeTemplateInspector().Inspect("word.docx",bytes);Assert.Empty(structure.Blockers);
        var mapping=GoodMapping("shipment",structure);mapping.Validate("shipment",structure,true);
        var output=new OfficeTemplateRenderer().Render("docx","shipment",bytes,mapping,TemplateTrialData.Samples("shipment").Single(s=>s.Scenario=="multiple"));
        var text=DocumentPrintTests.Text(output);var parts=Parts(output);
        Assert.Contains("word/footnotes.xml",parts);Assert.DoesNotContain("SAMPLE_PRIVATE",text);Assert.DoesNotContain("确认邮箱",text);
        using(var rendered=new ZipArchive(new MemoryStream(output)))using(var reader=new StreamReader(rendered.GetEntry("word/_rels/document.xml.rels")!.Open()))Assert.Contains("mailto:confirm@example.test",reader.ReadToEnd());
        // The 序号 column is bound to the printed row order, so the last of 45 expanded rows reads 45.
        Assert.Contains(">1<",text);Assert.Contains(">45<",text);Assert.Equal(45,TemplateTrialData.Samples("shipment").Single(s=>s.Scenario=="multiple").Items.Count);
    }
    [Fact]
    public void ARealFootnoteOrCommentStillBlocksCompletion()
    {
        var footnotes=WordFixture("shipment","docx").Select(e=>e.Name=="word/footnotes.xml"?(e.Name,e.Text.Replace("</w:footnotes>","<w:footnote w:id='1'><w:p><w:r><w:t>旧样张脚注</w:t></w:r></w:p></w:footnote></w:footnotes>")):e).ToList();
        var structure=new OfficeTemplateInspector().Inspect("word.docx",Zip(footnotes));Assert.Contains(structure.Blockers,x=>x.Contains("脚注"));
        Assert.Throws<RuleViolation>(()=>GoodMapping("shipment",structure).Validate("shipment",structure,true));
        var comments=WordFixture("shipment","docx");comments.Add(("word/comments.xml","<w:comments xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:comment w:id='1'><w:p><w:r><w:t>旧批注</w:t></w:r></w:p></w:comment></w:comments>"));
        Assert.Contains(new OfficeTemplateInspector().Inspect("word.docx",Zip(comments)).Blockers,x=>x.Contains("批注"));
    }
    [Fact]
    public void OnlyBrowsingHyperlinksPassTheExternalRelationshipGuardAndRejectionsNameThePart()
    {
        const string Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        foreach(var (rel,marker) in new[]{($"<Relationship Id='rId7' Type='{Type}/attachedTemplate' Target='https://private.invalid/t.dotx' TargetMode='External'/>","attachedTemplate"),($"<Relationship Id='rId8' Type='{Type}/hyperlink' Target='file:///private/secret' TargetMode='External'/>","file:///private/secret"),($"<Relationship Id='rId9' Type='{Type}/image' Target='https://private.invalid/logo.png' TargetMode='External'/>","rId9")})
        {
            var entries=WordFixture("shipment","docx").Select(e=>e.Name=="word/_rels/document.xml.rels"?(e.Name,e.Text.Replace("</Relationships>",rel+"</Relationships>")):e).ToList();
            var message=Assert.Throws<RuleViolation>(()=>new OfficeTemplateInspector().Inspect("word.docx",Zip(entries))).Message;
            Assert.Contains("word/_rels/document.xml.rels",message);Assert.Contains(marker,message);
        }
    }
    [Fact]
    public void RowsReadLikeTheSheetAndRolesSeparateHeaderLoopGroupSubtotalAndSample()
    {
        var structure=new OfficeTemplateInspector().Inspect("table.docx",TableDocx(Rows));Assert.Empty(structure.Blockers);
        Assert.Equal("正文 · 表格第 1 行 · 第 2 列",structure.Nodes.Single(n=>n.Text=="名称").Location);
        Assert.Equal("正文 · 第 1 段",structure.Nodes.First(n=>n.Group.Length==0).Location);
        Assert.Equal(new[]{TemplateRoles.Header,TemplateRoles.Loop,TemplateRoles.Group,TemplateRoles.Subtotal,TemplateRoles.Sample},TemplateRows.Of(structure,"word/document.xml/row/2").Select(r=>r.Role).ToArray());
    }
    [Fact]
    public void Unresolved_text_requires_an_explicit_decision_while_empty_cells_do_not()
    {
        var structure=new OfficeTemplateInspector().Inspect("table.docx",TableDocx(Rows));
        GoodMapping("shipment",structure).Validate("shipment",structure,true);
        var fresh=TemplateMapping.Empty(structure);fresh.RepeatGroup="word/document.xml/row/2";
        foreach(var field in TemplateFields.For("shipment").Where(f=>f.Required))
            fresh.Bindings.Single(b=>structure.Nodes.Single(n=>n.Key==b.Key).Text==field.Code).Field=field.Code;
        var message=Assert.Throws<RuleViolation>(()=>fresh.Validate("shipment",structure,true)).Message;
        Assert.Contains("内容待判断",message);Assert.DoesNotContain("缺少必需字段",message);
        foreach(var b in fresh.Bindings.Where(b=>b.Field=="$review"&&!string.IsNullOrWhiteSpace(TemplateMapping.Text(structure,b.Key))))b.Field="$clear";
        Assert.Empty(fresh.Pending(structure));fresh.Validate("shipment",structure,true);
        var keep=fresh.Bindings.Single(b=>structure.Nodes.Single(n=>n.Key==b.Key).Text=="备注");keep.Field="$keep";
        fresh.Validate("shipment",structure,true);
    }
    [Fact]
    public void ARowCarryingAnImageIsNeverAcceptedAsTheDetailRow()
    {
        var rows=Rows.ToList();rows[1]=new[]{Rows[1][0],"<w:p><w:r><w:drawing/></w:r></w:p>",Rows[1][2],Rows[1][3],Rows[1][4],Rows[1][5]};
        var structure=new OfficeTemplateInspector().Inspect("table.docx",TableDocx(rows));
        Assert.Contains("word/document.xml/row/2",structure.UnrepeatableRows);
        var mapping=GoodMapping("shipment",structure);
        Assert.Contains("含图片、嵌套表格、书签或纵向合并",Assert.Throws<RuleViolation>(()=>mapping.Validate("shipment",structure,true)).Message);
    }
    static readonly string[][] Rows=[new[]{"序号","名称","规格/型号","单位","数量","备注"},new[]{"item.index","item.name","item.specification","item.unit","item.quantity",""},new[]{"一、主机类","","","","",""},new[]{"合计","","","","209",""},new[]{"1","旧产品","旧规格","台","3",""}];
    static byte[] TableDocx(IReadOnlyList<string[]> rows)
    {
        string P(string text)=>"<w:p>"+(text.Length==0?"":"<w:r><w:t>"+text+"</w:t></w:r>")+"</w:p>";
        string Cell(string value)=>"<w:tc>"+(value.StartsWith('<')?value:P(value))+"</w:tc>";
        var table="<w:tbl>"+string.Concat(rows.Select(r=>"<w:tr>"+string.Concat(r.Select(Cell))+"</w:tr>"))+"</w:tbl>";
        var head=string.Concat(TemplateFields.For("shipment").Where(f=>f.Required&&!f.Code.StartsWith("item.")).Select(f=>P(f.Code)));
        var entries=new List<(string,string)>
        {
            ("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>"),
            ("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>"),
            ("word/document.xml","<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>"+head+table+P("SAMPLE_PRIVATE 旧信息")+"<w:sectPr/></w:body></w:document>")
        };
        return Zip(entries);
    }
    [Fact]
    public async Task Model_adapter_preserves_suggestions_and_uses_framework_validation_feedback()
    {
        var secrets=new ModelSecretProtector(new EphemeralDataProtectionProvider());var company=Guid.NewGuid();var structure=new OfficeTemplateInspector().Inspect("sample.docx",Sample("quotation","docx"));
        var snapshot=new TemplateAnalysisSnapshot(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),company,new(){CompanyId=company,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext=secrets.Protect(company,"private-key"),Tools=true},new(),"quotation",structure);
        var handler=new MappingHandler();var model=new TemplateModelAnalyzer(new HttpClient(handler),secrets);var result=await model.AnalyzeAsync(snapshot,default);Assert.NotNull(result.Mapping);Assert.NotEmpty(result.Mapping.Bindings);Assert.Contains("untrusted",handler.System);Assert.DoesNotContain("private-key",handler.Body);Assert.Contains("region",handler.Body);Assert.Contains("column",handler.Body);
        handler.Mode="low";result=await model.AnalyzeAsync(snapshot,default);Assert.All(result.Mapping!.Bindings,b=>{Assert.Equal("$keep",b.Field);Assert.Equal(0.5m,b.Confidence);});
        handler.Mode="repair";handler.Calls=0;result=await model.AnalyzeAsync(snapshot,default);
        Assert.NotNull(result.Mapping);Assert.Equal(2,handler.Calls);Assert.Contains("invalid_mapping",handler.Body);Assert.Contains(structure.Nodes[0].Key,handler.Body);
        handler.Mode="invalid";handler.Calls=0;result=await model.AnalyzeAsync(snapshot,default);
        Assert.Null(result.Mapping);Assert.Equal("invalid_mapping",result.ErrorCode);Assert.InRange(handler.Calls,2,4);
        foreach(var mode in new[]{"unknown","duplicate","extra","broken","null","wrong-tool","provider"}){handler.Mode=mode;result=await model.AnalyzeAsync(snapshot,default);Assert.Null(result.Mapping);Assert.DoesNotContain("PRIVATE_PROVIDER_BODY",JsonSerializer.Serialize(result));}
        using var cancel=new CancellationTokenSource();cancel.Cancel();result=await model.AnalyzeAsync(snapshot,cancel.Token);Assert.Equal("cancelled",result.ErrorCode);
    }
    [Theory][InlineData("docx")][InlineData("xlsx")]
    public async Task Model_adapter_accepts_independent_loops_and_explicit_row_roles(string format)
    {
        var (_,structure,_)=TemplateGroupingTests.Fixture(format);
        var secrets=new ModelSecretProtector(new EphemeralDataProtectionProvider());var company=Guid.NewGuid();
        var snapshot=new TemplateAnalysisSnapshot(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),company,new(){CompanyId=company,VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="test",Ciphertext=secrets.Protect(company,"private-key"),Tools=true},new(),"quotation",structure);
        var handler=new MappingHandler{Mode="grouped"};var analyzer=new TemplateModelAnalyzer(new HttpClient(handler),secrets);
        var result=await analyzer.AnalyzeAsync(snapshot,default);
        Assert.NotNull(result.Mapping);Assert.Equal(2,result.Mapping.Loops.Count);
        Assert.All(result.Mapping.Loops.Keys,row=>Assert.Contains(result.Mapping.Bindings,b=>b.Field=="item.name"&&structure.Nodes.Single(n=>n.Key==b.Key).Group==row));
        var heading=structure.Nodes.Single(n=>n.Text=="第二分组标题");
        Assert.Equal(TemplateRoles.Group,result.Mapping.RowRoles[heading.Group]);
        Assert.Equal("$keep",result.Mapping.Bindings.Single(b=>b.Key==heading.Key).Field);
        foreach(var mode in new[]{"invalid-role","unknown-role-row"})
        {
            handler.Mode=mode;var invalid=await analyzer.AnalyzeAsync(snapshot,default);
            Assert.Null(invalid.Mapping);Assert.Equal("invalid_mapping",invalid.ErrorCode);
        }
    }
    [PostgreSqlFact]
    public Task Template_versions_authorization_and_stale_analysis_cannot_overwrite_new_files()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users LIMIT 1");var current=new FixedUser(id);var ws=new WorkspaceService(current,db);var analyzer=new StubAnalyzer();var service=new TemplateService(current,db,new OfficeTemplateInspector(),analyzer);
        await DocumentPrintTests.Strip(ws,"template.manage"); // 模板整理权限必须由下文显式授予。
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ListAsync("quotation")); // New permission is never inferred from system admin.
        var role=new RoleInfo{Name="模板整理",Grants=[new("template.manage",DataScope.All)]};await ws.SaveRoleAsync(role);var admin=(await ws.UsersAsync()).Single();await ws.SaveUserAsync(new(){Id=id,Login=admin.Login,Name=admin.Name,Version=admin.Version,Roles=admin.Roles.Append(role.Id).ToArray()});
        var bytes=Sample("quotation","docx");var cmd=new TemplateUpload(Guid.NewGuid(),0,Guid.NewGuid(),"quotation","客户模板");
        var templateId=await service.UploadAsync(cmd,"sample.docx",new MemoryStream(bytes));Assert.Equal(templateId,await service.UploadAsync(cmd,"sample.docx",new MemoryStream(bytes)));var t=await service.GetAsync(templateId);var first=t.RevisionId;Assert.Equal(bytes,(await service.DownloadAsync(first)).Data);
        var originalHash=t.Sha256;var structure=JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!;
        var mapping=GoodMapping(t.Kind,structure);await service.SaveMappingAsync(t.Id,t.Version,mapping,true);t=await service.GetAsync(t.Id);Assert.Equal("reviewed",t.State);Assert.Equal(originalHash,t.Sha256);
        var unchanged=t;
        await service.UploadAsync(cmd with{Version=t.Version,Key=Guid.NewGuid()},"same-file-renamed.docx",new MemoryStream(bytes));
        t=await service.GetAsync(t.Id);Assert.Equal(unchanged.RevisionId,t.RevisionId);Assert.Equal(unchanged.Version,t.Version);Assert.Equal(unchanged.MappingId,t.MappingId);Assert.Equal("reviewed",t.State);
        await service.UploadAsync(cmd with{Version=t.Version,Key=Guid.NewGuid(),Name="重命名模板"},"same.docx",new MemoryStream(bytes));
        t=await service.GetAsync(t.Id);Assert.Equal(unchanged.RevisionId,t.RevisionId);Assert.Equal(unchanged.MappingId,t.MappingId);Assert.Equal("重命名模板",t.Name);
        var conversations=new TemplateConversationService(current,db);
        var conversation=await conversations.GetOrCreateAsync(t.Id);
        Assert.Equal(conversation,await conversations.GetOrCreateAsync(t.Id));
        var fresh=await conversations.CreateAsync(t.Id);Assert.NotEqual(conversation,fresh);
        var agent=new AgentService(current,db,new UnusedModel());
        Assert.Empty((await agent.GetAsync(fresh)).Turns);
        await agent.ArchiveAsync(conversation);
        Assert.Single(await conversations.ListAsync(t.Id));
        Assert.Contains(await conversations.ListAsync(t.Id,true),c=>c.Id==conversation&&c.Archived);
        await agent.RestoreAsync(conversation);Assert.Equal(2,(await conversations.ListAsync(t.Id)).Count);
        var afterConversations=await service.GetAsync(t.Id);
        Assert.Equal(t.Version,afterConversations.Version);Assert.Equal(t.MappingJson,afterConversations.MappingJson);Assert.Equal(t.RevisionId,afterConversations.RevisionId);
        await Assert.ThrowsAsync<RuleViolation>(()=>conversations.CreateAsync(Guid.NewGuid()));
        var noAccess=new UserEdit{Login="no-template",Name="无模板权限",Password="long-test-password",Roles=[]};await ws.SaveUserAsync(noAccess);
        var deniedConversations=new TemplateConversationService(new FixedUser(noAccess.Id),db);
        await Assert.ThrowsAsync<RuleViolation>(()=>deniedConversations.CreateAsync(t.Id));
        await Assert.ThrowsAsync<RuleViolation>(()=>deniedConversations.ListAsync(t.Id,true));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveMappingAsync(t.Id,1,mapping,true));
        await Assert.ThrowsAsync<RuleViolation>(()=>service.AnalyzeAsync(t.Id,t.Version)); // no configured model
        var secrets=new ModelSecretProtector(new EphemeralDataProtectionProvider());var models=new ModelEndpointService(current,db,secrets,new PassingProbe());var model=new ModelEndpointEdit{Name="分析模型",BaseUrl="https://model.example/v1",Model="first",ApiKey="private"};await models.SaveAsync(model);var endpoint=await models.GetAsync(model.Id);await models.TestAsync(endpoint.Id,endpoint.Version);await models.ActivateAsync(endpoint.Id,endpoint.Version,null);
        Assert.True(await service.AnalyzeAsync(t.Id,t.Version));t=await service.GetAsync(t.Id);Assert.Equal("needs_review",t.State);var proposal=JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!;Assert.NotEmpty(proposal.Bindings);Assert.Equal(0,t.PolicyRevision);
        // Start against revision 1, upload revision 2 during model IO, then ignore the old result.
        var old=t;analyzer.During=async()=>{var currentTemplate=await service.GetAsync(old.Id);await service.UploadAsync(cmd with{Version=currentTemplate.Version,Key=Guid.NewGuid()},"new.docx",new MemoryStream(Zip(Entries("quotation","docx").Select(e=>(e.Name,e.Text.Replace("SAMPLE_PRIVATE","CHANGED_SAMPLE"))).ToList())));};Assert.False(await service.AnalyzeAsync(t.Id,t.Version));t=await service.GetAsync(t.Id);Assert.Equal(2,t.Revision);Assert.Equal("uploaded",t.State);Assert.Equal("",t.MappingJson);Assert.Equal(bytes,(await service.DownloadAsync(first)).Data);Assert.Equal(2,(await service.RevisionsAsync(t.Id)).Count);
        analyzer.During=null;analyzer.ResultError="cancelled";Assert.True(await service.AnalyzeAsync(t.Id,t.Version));t=await service.GetAsync(t.Id);Assert.Equal("failed",t.State);Assert.Equal("cancelled",t.ErrorCode);
        // An interrupted execution is recoverable after its lease; no late result may claim success.
        analyzer.ResultError="";analyzer.During=async()=>{await sql.ExecuteAsync("UPDATE print_template_analysis_jobs SET deadline=now()-interval '1 second' WHERE status='running'");await service.RecoverAsync(t.Id);};Assert.False(await service.AnalyzeAsync(t.Id,t.Version));t=await service.GetAsync(t.Id);Assert.Equal("timeout",t.ErrorCode);Assert.Equal("failed",t.State);
        var reader=new UserEdit{Login="reader",Name="受限用户",Password="long-test-password"};await ws.SaveUserAsync(reader);var denied=new TemplateService(new FixedUser(reader.Id),db,new OfficeTemplateInspector(),analyzer);await Assert.ThrowsAsync<RuleViolation>(()=>denied.DownloadAsync(first));await Assert.ThrowsAsync<RuleViolation>(()=>denied.GetAsync(t.Id));await Assert.ThrowsAsync<RuleViolation>(()=>denied.ListAsync("quotation"));
        var otherCompany=Guid.NewGuid();var otherUser=Guid.NewGuid();var otherRole=Guid.NewGuid();
        await sql.ExecuteAsync("INSERT INTO companies VALUES(@otherCompany,'其他公司'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@otherUser,@otherCompany,'othercompany','其他管理员','unused'); INSERT INTO roles(id,company_id,name) VALUES(@otherRole,@otherCompany,'模板管理员'); INSERT INTO role_grants VALUES(@otherCompany,@otherRole,'template.manage','All'); INSERT INTO user_roles VALUES(@otherCompany,@otherUser,@otherRole)",new{otherCompany,otherUser,otherRole});
        var other=new TemplateService(new FixedUser(otherUser),db,new OfficeTemplateInspector(),analyzer);Assert.Empty(await other.ListAsync("quotation"));await Assert.ThrowsAsync<RuleViolation>(()=>other.GetAsync(t.Id));await Assert.ThrowsAsync<RuleViolation>(()=>other.DownloadAsync(first));
        analyzer.During=async()=>{await sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='template.manage'");};await Assert.ThrowsAsync<RuleViolation>(()=>service.AnalyzeAsync(t.Id,t.Version));Assert.Equal("analyzing",await sql.ExecuteScalarAsync<string>("SELECT state FROM print_templates WHERE id=@Id",t));Assert.All(await ws.AuditAsync(),x=>Assert.DoesNotContain("SAMPLE_PRIVATE",x.Details));
    });
    internal static TemplateMapping GoodMapping(string kind,TemplateStructure structure)
    {
        var mapping=TemplateMapping.Empty(structure);foreach(var b in mapping.Bindings){var text=structure.Nodes.Single(n=>n.Key==b.Key).Text;b.Field=TemplateFields.For(kind).Any(f=>f.Code==text)?text:"$clear";}
        mapping.RepeatGroup=structure.Nodes.First(n=>n.Text.StartsWith("item.")).Group;return mapping;
    }
    internal static byte[] Sample(string kind,string format)=>Zip(Entries(kind,format));
    // A package shaped like one Word saves: separator-only note parts, an inert mailto hyperlink and a 序号 column beside the product fields.
    internal static List<(string Name,string Text)> WordFixture(string kind,string format)
    {
        var entries=Entries(kind,format);
        string Stub(string root,string item)=>$"<w:{root} xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:{item} w:type='separator' w:id='-1'><w:p/></w:{item}><w:{item} w:type='continuationSeparator' w:id='0'><w:p/></w:{item}></w:{root}>";
        entries.Add(("word/footnotes.xml",Stub("footnotes","footnote")));entries.Add(("word/endnotes.xml",Stub("endnotes","endnote")));
        entries.Add(("word/_rels/document.xml.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId6' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/hyperlink' Target='mailto:confirm@example.test' TargetMode='External'/></Relationships>"));
        return entries.Select(e=>(e.Name,e.Text.Replace("<w:tbl><w:tr>","<w:tbl><w:tr><w:tc><w:p><w:r><w:t>item.index</w:t></w:r></w:p></w:tc>").Replace("<w:sectPr/>","<w:p><w:hyperlink r:id='rId6' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><w:r><w:t>确认邮箱</w:t></w:r></w:hyperlink></w:p><w:sectPr/>"))).ToList();
    }
    internal static List<string> Parts(byte[] bytes){using var zip=new ZipArchive(new MemoryStream(bytes));return zip.Entries.Select(e=>e.FullName).ToList();}
    internal static List<(string Name,string Text)> Entries(string kind,string format)
    {
        var fields=TemplateFields.For(kind).Where(f=>f.Required).ToArray();var headers=fields.Where(f=>!f.Code.StartsWith("item.")).ToArray();var lines=fields.Where(f=>f.Code.StartsWith("item.")).ToArray();var entries=new List<(string,string)>();
        if(format=="docx")
        {
            entries.Add(("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>"));
            entries.Add(("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>"));
            string P(string s)=>"<w:p><w:r><w:t>"+s+"</w:t></w:r></w:p>";
            entries.Add(("word/document.xml","<w:document xmlns:w='http://schemas.openxmlformats.org/wordprocessingml/2006/main'><w:body>"+string.Concat(headers.Select(h=>P(h.Code)))+"<w:tbl><w:tr>"+string.Concat(lines.Select(l=>"<w:tc>"+P(l.Code)+"</w:tc>"))+"</w:tr></w:tbl>"+P("SAMPLE_PRIVATE 客户旧信息")+"<w:sectPr/></w:body></w:document>"));
        }
        else
        {
            entries.Add(("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/xl/workbook.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml'/><Override PartName='/xl/worksheets/sheet1.xml' ContentType='application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml'/></Types>"));
            entries.Add(("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='xl/workbook.xml'/></Relationships>"));
            entries.Add(("xl/workbook.xml","<workbook xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main' xmlns:r='http://schemas.openxmlformats.org/officeDocument/2006/relationships'><sheets><sheet name='Main' sheetId='1' r:id='rId1'/></sheets></workbook>"));
            entries.Add(("xl/_rels/workbook.xml.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Target='worksheets/sheet1.xml' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet'/></Relationships>"));
            string C(string address,string text)=>$"<c r='{address}' t='inlineStr'><is><t>{text}</t></is></c>";
            entries.Add(("xl/worksheets/sheet1.xml","<worksheet xmlns='http://schemas.openxmlformats.org/spreadsheetml/2006/main'><sheetData>"+string.Concat(headers.Select((h,i)=>$"<row r='{i+1}'>"+C("A"+(i+1),h.Code)+"</row>"))+"<row r='20'>"+string.Concat(lines.Select((l,i)=>C(((char)('A'+i))+"20",l.Code)))+"</row><row r='21'>"+C("A21","SAMPLE_PRIVATE 客户旧信息")+"</row></sheetData></worksheet>"));
        }
        return entries;
    }
    internal static byte[] Zip(List<(string Name,string Text)> entries){using var ms=new MemoryStream();using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true))foreach(var e in entries){using var writer=new StreamWriter(zip.CreateEntry(e.Name).Open());writer.Write(e.Text);}return ms.ToArray();}
    sealed class UnusedModel:IAgentModel{public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)=>throw new InvalidOperationException("Conversation management must not call a model.");}
    sealed class PassingProbe:IModelCapabilityProbe{public Task<ModelCapabilityTest> TestAsync(ModelConnection c,CancellationToken token)=>Task.FromResult(new ModelCapabilityTest{TextPassed=true,ToolsPassed=true});}
    sealed class StubAnalyzer:ITemplateAnalyzer{public Func<Task>? During;public string ResultError="";public async Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken token){if(During is not null)await During();return ResultError.Length>0?new(null,ResultError):new(GoodMapping(s.Kind,s.Structure));}}
    sealed class MappingHandler:HttpMessageHandler
    {
        public string Mode="",Body="",System="";public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken token)
        {
            token.ThrowIfCancellationRequested();Calls++;Body=await request.Content!.ReadAsStringAsync(token);using var json=JsonDocument.Parse(Body);
            if(!json.RootElement.TryGetProperty("tools",out var tools)||tools.GetArrayLength()==0)return new(HttpStatusCode.OK){Content=new StringContent("{\"choices\":[{\"finish_reason\":\"stop\",\"message\":{\"role\":\"assistant\",\"content\":\"No valid mapping.\"}}]}")};
            Assert.Equal("auto",json.RootElement.GetProperty("tool_choice").GetString());Assert.False(json.RootElement.TryGetProperty("enable_thinking",out _));Assert.False(json.RootElement.TryGetProperty("max_tokens",out _));var messages=json.RootElement.GetProperty("messages");System=messages[0].GetProperty("content").GetString()!;using var input=JsonDocument.Parse(messages[2].GetProperty("content").GetString()!);var nodes=input.RootElement.GetProperty("nodes");
            if(Mode=="provider")return new(HttpStatusCode.InternalServerError){Content=new StringContent("PRIVATE_PROVIDER_BODY")};
            var first=nodes[0].GetProperty("key").GetString()!;var bindings=nodes.EnumerateArray().Select(n=>new{key=Mode=="unknown"?"unknown":Mode=="duplicate"?first:n.GetProperty("key").GetString(),field=Mode=="invalid"||(Mode=="repair"&&Calls==1)?"item.name":"$keep",prefix="",suffix="",confidence=Mode=="low"?0.5:0.9}).ToArray();
            var args=Mode=="extra"?JsonSerializer.Serialize(new{repeatGroup="",bindings,execute="sql"}):JsonSerializer.Serialize(new{repeatGroup="",bindings});
            if(Mode is "grouped" or "invalid-role" or "unknown-role-row")
            {
                var loops=nodes.EnumerateArray().Where(n=>n.GetProperty("text").GetString()=="item.name").Select(n=>n.GetProperty("group").GetString()!).Distinct().Select((row,i)=>(row,name:$"Group {i+1}")).ToDictionary(x=>x.row,x=>x.name);
                var heading=nodes.EnumerateArray().Single(n=>n.GetProperty("text").GetString()=="第二分组标题").GetProperty("group").GetString()!;
                var rowRoles=new Dictionary<string,string>{{Mode=="unknown-role-row"?"missing-row":heading,Mode=="invalid-role"?"invalid":TemplateRoles.Group}};
                var groupedBindings=nodes.EnumerateArray().Select(n=>new{key=n.GetProperty("key").GetString(),field=n.GetProperty("text").GetString()=="item.name"?"item.name":"$keep",prefix="",suffix="",confidence=0.9});
                var schema=tools[0].GetProperty("function").GetProperty("parameters").GetProperty("properties");
                Assert.Equal(TemplateReadContext.RowRolesDescription,schema.GetProperty("rowRoles").GetProperty("description").GetString());
                Assert.Equal(TemplateReadContext.RepeatGroupsDescription,schema.GetProperty("repeatRegions").GetProperty("description").GetString());
                args=JsonSerializer.Serialize(new{repeatRegions=loops.ToDictionary(p=>p.Key,p=>new{source="group",groupName=p.Value}),rowRoles,bindings=groupedBindings});
            }
            object response=new{choices=new[]{new{finish_reason="tool_calls",message=new{tool_calls=new[]{new{id="call_1",type="function",function=new{name=Mode=="wrong-tool"?"write_order":"propose_mapping",arguments=Mode=="null"?null:args}}}}}}};
            return new(HttpStatusCode.OK){Content=new StringContent(Mode=="broken"?"[]":JsonSerializer.Serialize(response))};
        }
    }
}
