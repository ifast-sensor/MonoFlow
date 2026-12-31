using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    const string TrialSelect="SELECT t.id,t.template_id,t.revision_id,t.mapping_id,t.source_hash,t.engine,t.converter,t.status,t.error,t.created_at,t.deadline,p.id AS publication_id FROM print_template_trials t JOIN print_templates owner ON owner.company_id=t.company_id AND owner.id=t.template_id AND owner.deleted_at IS NULL LEFT JOIN print_template_publications p ON p.company_id=t.company_id AND p.trial_id=t.id";
    public async Task<IReadOnlyList<TemplateTrial>> TemplateTrialsAsync(Guid company,Guid templateId)
    {
        var rows=await Query<TemplateTrial>(TrialSelect+" WHERE t.company_id=@company AND t.template_id=@templateId ORDER BY t.created_at DESC,t.id DESC LIMIT 100",new{company,templateId});
        foreach(var t in rows)t.Artifacts=(await TrialArtifacts(company,t.Id)).ToList();return rows;
    }
    public async Task<TemplateTrial?> TemplateTrialAsync(Guid company,Guid id)
    {var t=await One<TemplateTrial>(TrialSelect+" WHERE t.company_id=@company AND t.id=@id",new{company,id});if(t is not null)t.Artifacts=(await TrialArtifacts(company,id)).ToList();return t;}
    Task<IReadOnlyList<TemplateTrialArtifact>> TrialArtifacts(Guid company,Guid id)=>Query<TemplateTrialArtifact>("SELECT id,scenario,format,sha256,size FROM print_template_trial_files_read WHERE company_id=@company AND trial_id=@id ORDER BY scenario,format",new{company,id});
    public async Task StartTemplateTrialAsync(Actor a,PrintTemplate t,TemplateTrial trial)
    {
        Changed(await Execute("UPDATE print_templates SET version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,t.Id,t.Version}));
        await Execute("INSERT INTO print_template_trials(id,company_id,template_id,revision_id,mapping_id,source_hash,engine,converter,status,deadline,created_by) VALUES(@Id,@CompanyId,@TemplateId,@RevisionId,@MappingId,@SourceHash,@Engine,@Converter,'running',now()+interval '4 minutes',@by)",new{trial.Id,a.CompanyId,trial.TemplateId,trial.RevisionId,trial.MappingId,trial.SourceHash,trial.Engine,trial.Converter,by=a.Id});
        await Audit(a,"template.trial",t.Id,"开始三组模板试打");
    }
    public async Task<bool> FinishTemplateTrialAsync(Actor a,TemplateTrial t,IReadOnlyList<TemplateTrialArtifact> artifacts,string error)
    {
        if(error.Length==0&&(artifacts.Count!=3||artifacts.Any(f=>f.Format is not ("docx" or "xlsx"))||artifacts.Select(f=>f.Format).Distinct().Count()!=1||new[]{"single","multiple","long"}.Any(s=>artifacts.Count(f=>f.Scenario==s)!=1)))throw new RuleViolation("试打产物不完整。");
        var rows=await Execute("UPDATE print_template_trials SET status=@status,error=@error,finished_at=now() WHERE company_id=@CompanyId AND id=@Id AND status='running' AND deadline>now()",new{a.CompanyId,t.Id,status=error.Length==0?"ready":"failed",error});if(rows==0)return false;
        foreach(var f in artifacts){var fileId=await fileService.UploadAsync(a,f.Scenario+"."+f.Format,OfficeContentType(f.Format),f.Data,f.Sha256);await Execute("INSERT INTO print_template_trial_files(id,company_id,trial_id,scenario,format,file_id) VALUES(@Id,@CompanyId,@trial,@Scenario,@Format,@fileId)",new{f.Id,fileId,a.CompanyId,trial=t.Id,f.Scenario,f.Format});}
        await Audit(a,"template.trial.finished",t.TemplateId,error.Length==0?"三组试打已生成，待人工核对":"试打未完成");return true;
    }
    public Task RecoverTemplateTrialsAsync(Actor a,Guid templateId)=>Execute("UPDATE print_template_trials SET status='failed',error='试打中断或超时，请重试。',finished_at=now() WHERE company_id=@CompanyId AND template_id=@templateId AND status='running' AND deadline<=now()",new{a.CompanyId,templateId});
    public async Task CleanTemplateTrialsAsync(Actor a,PrintTemplate template,IReadOnlyList<Guid> trialIds)
    {
        Changed(await Execute("UPDATE print_templates SET version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,template.Id,template.Version}));
        var args=new{a.CompanyId,templateId=template.Id,ids=trialIds.ToArray()};
        var eligible=await Query<Guid>("SELECT t.id FROM print_template_trials t WHERE t.company_id=@CompanyId AND t.template_id=@templateId AND t.id=ANY(@ids) AND t.status<>'running' AND NOT EXISTS(SELECT 1 FROM print_template_publications p WHERE p.company_id=t.company_id AND p.trial_id=t.id) FOR UPDATE OF t",args);
        if(eligible.Count!=trialIds.Count)throw new RuleViolation("试打记录已变化，请刷新后再清理。");
        await Execute("DELETE FROM print_template_trial_files WHERE company_id=@CompanyId AND trial_id=ANY(@ids)",args);
        await Execute("DELETE FROM print_template_trials WHERE company_id=@CompanyId AND template_id=@templateId AND id=ANY(@ids)",args);
        // Stored blobs are reclaimed by the existing unreferenced-file cleanup service.
        await Audit(a,"template.trials.cleanup",template.Id,$"清理 {trialIds.Count} 组未发布旧样张");
    }
    public async Task<TemplateFile?> TemplateTrialFileAsync(Guid company,Guid artifactId,bool contents=true)
    {
        var f=await ReadFile(One<TemplateTrialArtifact>("SELECT f.id,f.scenario,f.format,f.sha256,f.size,f.file_id FROM print_template_trial_files_read f JOIN print_template_trials t ON t.company_id=f.company_id AND t.id=f.trial_id JOIN print_templates owner ON owner.company_id=t.company_id AND owner.id=t.template_id AND owner.deleted_at IS NULL WHERE f.company_id=@company AND f.id=@artifactId AND t.status='ready'",new{company,artifactId}),contents);
        return f is null?null:new("测试样张-"+TemplateTrialData.Label(f.Scenario)+"."+f.Format,f.Format=="pdf"?"application/pdf":f.Format=="docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",f.Data,f.FileId);
    }
    public async Task PublishTemplateAsync(Actor a,PrintTemplate t,TemplateTrial trial)
    {
        var publicationId=trial.PublicationId??Guid.NewGuid();
        if(trial.PublicationId is null)await Execute("INSERT INTO print_template_publications(id,company_id,template_id,trial_id,layout_checked,fields_checked,samples_cleared,created_by) VALUES(@publicationId,@CompanyId,@Id,@trial,true,true,true,@by)",new{publicationId,a.CompanyId,t.Id,trial=trial.Id,by=a.Id});
        Changed(await Execute("UPDATE print_templates SET published_id=@publicationId,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{publicationId,a.CompanyId,t.Id,t.Version}));await Audit(a,"template.publish",t.Id,"人工核对三组样张后发布模板版本");
    }
    public async Task DisableTemplateAsync(Actor a,PrintTemplate t)
    {Changed(await Execute("UPDATE print_templates SET published_id=NULL,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,t.Id,t.Version}));await Audit(a,"template.disable",t.Id,"停用模板，保留历史发布与试打文件");}
}
