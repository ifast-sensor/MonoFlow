using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class TemplateDeletionTests
{
    sealed class Analyzer:ITemplateAnalyzer{public Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken c)=>Task.FromResult(new TemplateAnalysisResult(null));}
    [PostgreSqlFact]public Task Unused_draft_releases_files_with_version_and_permission_checks()=>Unused(false);
    [PostgreSqlFact]public Task Unused_publication_releases_files_and_defaults_with_publish_permission()=>Unused(true);
    static Task Unused(bool publish)=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,new OfficeTemplateRenderer());
        var id=Guid.NewGuid();await templates.UploadAsync(new(id,0,Guid.NewGuid(),"quotation","可删除模板"),"source.docx",new MemoryStream(TemplateIntakeTests.Sample("quotation","docx")));
        var t=await templates.GetAsync(id);
        await templates.SaveMappingAsync(id,t.Version,TemplateIntakeTests.GoodMapping(t.Kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),true);
        t=await templates.GetAsync(id);await trials.GenerateAsync(id,t.Version);var trial=(await trials.ListAsync(id))[0];t=await templates.GetAsync(id);
        var defaults=new TemplateDefaultService(f.User,f.Db);
        if(publish){await trials.PublishAsync(new(id,t.Version,trial.Id,true,true,true));t=await templates.GetAsync(id);await defaults.SaveAsync(new(){Kind=t.Kind,Language="zh-CN",PublicationId=t.PublishedId!.Value},Guid.NewGuid());}
        var preview=await templates.PreviewDeleteAsync(id);Assert.Equal(0,preview.OutputCount);
        await Assert.ThrowsAsync<RuleViolation>(()=>templates.DeleteAsync(id,t.Version-1));Assert.NotEmpty((await templates.DownloadAsync(t.RevisionId)).Data);
        var role=new RoleInfo{Name="仅整理模板",Grants=[new("template.manage",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);
        var user=new UserEdit{Login="template-editor",Name="编辑",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);
        var editor=new TemplateService(new FixedUser(user.Id),f.Db,new OfficeTemplateInspector(),new Analyzer());
        if(publish){await Assert.ThrowsAsync<RuleViolation>(()=>editor.PreviewDeleteAsync(id));await Assert.ThrowsAsync<RuleViolation>(()=>editor.DeleteAsync(id,t.Version));await templates.DeleteAsync(id,t.Version);}
        else await editor.DeleteAsync(id,t.Version);
        Assert.DoesNotContain(await templates.ListAsync(t.Kind),x=>x.Id==id);Assert.Empty(await templates.RevisionsAsync(id));
        await Assert.ThrowsAsync<RuleViolation>(()=>templates.GetAsync(id));await Assert.ThrowsAsync<RuleViolation>(()=>templates.DownloadAsync(t.RevisionId));
        await Assert.ThrowsAsync<RuleViolation>(()=>trials.DownloadAsync(trial.Artifacts[0].Id));
        Assert.Empty(await trials.ListAsync(id));Assert.Null((await defaults.OptionsAsync(t.Kind)).Chinese);
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_revisions WHERE template_id=@id",new{id}));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_publications WHERE template_id=@id",new{id}));
        Assert.Contains(await f.Workspace.AuditAsync(),x=>x.Action=="template.delete");
    });

    [PostgreSqlFact]
    public Task Shipment_and_contract_use_the_same_deletion_and_default_rules()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);var renderer=new OfficeTemplateRenderer();
        var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);
        var defaults=new TemplateDefaultService(f.User,f.Db);
        var user=new UserEdit{Login="no-template",Name="无权限",Password="long-test-password",Roles=[]};await f.Workspace.SaveUserAsync(user);
        var denied=new TemplateService(new FixedUser(user.Id),f.Db,new OfficeTemplateInspector(),new Analyzer());
        foreach(var kind in new[]{"shipment","contract"})
        {
            var t=await DocumentPrintTests.Publish(templates,trials,kind,"docx");
            foreach(var language in new[]{"zh-CN","en-US"})await defaults.SaveAsync(new(){Kind=kind,Language=language,PublicationId=t.PublishedId!.Value},Guid.NewGuid());
            await Assert.ThrowsAsync<RuleViolation>(()=>denied.PreviewDeleteAsync(t.Id));await Assert.ThrowsAsync<RuleViolation>(()=>denied.DeleteAsync(t.Id,t.Version));
            await templates.DeleteAsync(t.Id,t.Version);Assert.Empty(await templates.ListAsync(kind));
            var options=await defaults.OptionsAsync(kind);Assert.Null(options.Chinese);Assert.Null(options.English);Assert.Empty(options.Publications);
        }
    });

    [PostgreSqlFact]
    public Task Used_template_is_removed_but_existing_document_downloads_keep_identical_bytes()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var renderer=new OfficeTemplateRenderer();var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);
        var t=await DocumentPrintTests.Publish(templates,trials,"quotation","docx");
        await new SigningPartyService(f.User,f.Db).SaveAsync(new(){Label="主体",Default=true,Profile=new(){Name="测试出具公司"}},Guid.NewGuid());
        var draft=f.Quote();await f.Sales.SaveQuoteAsync(draft,Guid.NewGuid());var quote=await f.Sales.QuoteAsync(draft.Id);
        var prints=new DocumentPrintService(f.User,f.Db,renderer);var target=new PrintTarget("quotation",quote.Id,quote.Revision);
        var command=new GenerateDocumentOutput(target,quote.Version,t.PublishedId!.Value,Guid.NewGuid());var output=await prints.GenerateAsync(command);var bytes=(await prints.DownloadAsync(output,false)).Data;
        var defaults=new TemplateDefaultService(f.User,f.Db);await defaults.SaveAsync(new(){Kind=t.Kind,Language="en-US",PublicationId=t.PublishedId.Value},Guid.NewGuid());
        Assert.Equal(1,(await templates.PreviewDeleteAsync(t.Id)).OutputCount);await templates.DeleteAsync(t.Id,t.Version);
        Assert.Empty(await templates.ListAsync(t.Kind));Assert.Empty((await defaults.OptionsAsync(t.Kind)).Publications);Assert.Null((await defaults.OptionsAsync(t.Kind)).English);
        Assert.Equal(bytes,(await prints.DownloadAsync(output,false)).Data);Assert.Single((await prints.GetAsync(target)).Outputs);
        await Assert.ThrowsAsync<RuleViolation>(()=>prints.GenerateAsync(command with{Key=Guid.NewGuid()}));
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_publications WHERE template_id=@Id",t));
        await Assert.ThrowsAsync<RuleViolation>(()=>templates.DeleteAsync(t.Id,t.Version));
    });

    [PostgreSqlFact]
    public Task Delete_during_trial_does_not_recreate_artifacts_or_template()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);var renderer=new ControlledOfficeRenderer();
        var templates=new TemplateService(f.User,f.Db,new OfficeTemplateInspector(),new Analyzer());var trials=new TemplateTrialService(f.User,f.Db,renderer);
        var t=await DocumentPrintTests.Publish(templates,trials,"shipment","docx");
        renderer.During=async()=>{renderer.During=null;var current=await templates.GetAsync(t.Id);await templates.DeleteAsync(t.Id,current.Version);};
        Assert.False(await trials.GenerateAsync(t.Id,t.Version));
        Assert.Empty(await templates.ListAsync(t.Kind));Assert.Empty(await trials.ListAsync(t.Id));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_trial_files"));
    });
}
