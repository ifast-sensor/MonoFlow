using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    const string TemplateSelect="t.id,t.company_id,t.name,t.kind,t.version,t.state,t.job_id,t.published_id,r.id AS revision_id,r.revision,r.filename,r.format,r.size,r.sha256";
    const string TemplateFrom="FROM print_templates t JOIN print_template_revisions_read r ON r.company_id=t.company_id AND r.template_id=t.id AND r.revision=t.current_revision AND t.deleted_at IS NULL";
    public Task<PageResult<PrintTemplate>> TemplatesPageAsync(Guid company,string kind,ListQuery query)=>PageAsync<PrintTemplate>(TemplateSelect,TemplateFrom,"t.company_id=@company AND t.kind=@kind","t.created_at DESC,t.id",new{company,kind},query);
    public Task<IReadOnlyList<PrintTemplate>> TemplatesAsync(Guid company,string kind)=>Query<PrintTemplate>($"SELECT {TemplateSelect} {TemplateFrom} WHERE t.company_id=@company AND t.kind=@kind ORDER BY t.created_at DESC,t.id LIMIT 200",new{company,kind});
    public Task<PrintTemplate?> TemplateAsync(Guid company,Guid id,Guid? revisionId=null)=>One<PrintTemplate>($"""
        SELECT {TemplateSelect},r.structure_json,COALESCE(m.mapping_json,'') AS mapping_json,m.id AS mapping_id,j.deadline,COALESCE(j.error_code,'') AS error_code,
        v.name AS model_name,v.revision AS model_revision,j.policy_revision
        FROM print_templates t JOIN print_template_revisions_read r ON r.company_id=t.company_id AND r.template_id=t.id
        LEFT JOIN LATERAL(SELECT id,mapping_json FROM print_template_mappings WHERE company_id=t.company_id AND revision_id=r.id ORDER BY created_at DESC,id DESC LIMIT 1)m ON true
        LEFT JOIN print_template_analysis_jobs j ON j.company_id=t.company_id AND j.id=t.job_id AND j.revision_id=r.id
        LEFT JOIN model_endpoint_versions v ON v.company_id=j.company_id AND v.id=j.model_version_id
        WHERE t.company_id=@company AND t.id=@id AND t.deleted_at IS NULL AND ((@revisionId::uuid IS NULL AND r.revision=t.current_revision) OR r.id=@revisionId)
        """,new{company,id,revisionId});
    public Task<IReadOnlyList<PrintTemplate>> TemplateRevisionsAsync(Guid company,Guid id)=>Query<PrintTemplate>($"SELECT {TemplateSelect} FROM print_templates t JOIN print_template_revisions_read r ON r.company_id=t.company_id AND r.template_id=t.id WHERE t.company_id=@company AND t.id=@id AND t.deleted_at IS NULL ORDER BY r.revision DESC",new{company,id});
    public async Task<TemplateUsage> TemplateUsageAsync(Guid company,Guid id)=> (await One<TemplateUsage>("""
        SELECT (SELECT count(*)::int FROM document_outputs o JOIN print_template_publications p ON p.company_id=o.company_id AND p.id=o.publication_id WHERE p.company_id=@company AND p.template_id=@id) AS output_count,
        EXISTS(SELECT 1 FROM print_template_publications WHERE company_id=@company AND template_id=@id) AS published
        """,new{company,id}))!;
    public async Task DeleteTemplateAsync(Actor a,PrintTemplate template,bool preserveHistory)
    {
        var args=new{a.CompanyId,template.Id,template.Version};
        Changed(await Execute("UPDATE print_templates SET deleted_at=now(),published_id=NULL,job_id=NULL,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND deleted_at IS NULL",args));
        await Execute("DELETE FROM template_defaults WHERE company_id=@CompanyId AND publication_id IN(SELECT id FROM print_template_publications WHERE company_id=@CompanyId AND template_id=@Id)",args);
        // Late model/render results must not restore a deleted template or upload new files.
        await Execute("UPDATE print_template_analysis_jobs SET status='superseded',finished_at=now() WHERE company_id=@CompanyId AND template_id=@Id AND status='running'",args);
        await Execute("UPDATE print_template_trials SET status='failed',error='模板已删除。',finished_at=now() WHERE company_id=@CompanyId AND template_id=@Id AND status='running'",args);
        if(!preserveHistory)
        {
            await Execute("DELETE FROM print_template_publications WHERE company_id=@CompanyId AND template_id=@Id",args);
            await Execute("DELETE FROM print_template_trial_files WHERE company_id=@CompanyId AND trial_id IN(SELECT id FROM print_template_trials WHERE company_id=@CompanyId AND template_id=@Id)",args);
            await Execute("DELETE FROM print_template_trials WHERE company_id=@CompanyId AND template_id=@Id",args);
            await Execute("DELETE FROM print_template_analysis_jobs WHERE company_id=@CompanyId AND template_id=@Id",args);
            await Execute("DELETE FROM print_template_mappings WHERE company_id=@CompanyId AND revision_id IN(SELECT id FROM print_template_revisions WHERE company_id=@CompanyId AND template_id=@Id)",args);
            await Execute("DELETE FROM print_template_revisions WHERE company_id=@CompanyId AND template_id=@Id",args);
        }
        // Reuse stored-file reclamation; shared blobs and document outputs remain protected.
        await Audit(a,"template.delete",template.Id,preserveHistory?"删除模板入口并取消默认设置，保留历史单据依赖的版本":"删除未使用模板并取消默认设置，清理原件和样张引用");
    }
    public async Task<TemplateFile?> TemplateFileAsync(Guid company,Guid revisionId,bool contents=true)
    {
        var file=await ReadFile(One<TemplateFileRow>("SELECT r.filename,r.format,r.file_id FROM print_template_revisions_read r JOIN print_templates t ON t.company_id=r.company_id AND t.id=r.template_id AND t.deleted_at IS NULL WHERE r.company_id=@company AND r.id=@revisionId",new{company,revisionId}),contents);
        return file is null?null:new(file.Filename,file.Format=="docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",file.Data,file.FileId);
    }
    public async Task RenameTemplateAsync(Actor a,PrintTemplate t,string name)
    {
        Changed(await Execute("UPDATE print_templates SET name=@name,version=version+1 WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,t.Id,t.Version,name}));
        await Audit(a,"template.rename",t.Id,"更新模板名称");
    }
    public async Task AddTemplateRevisionAsync(Actor a,TemplateUpload cmd,Guid revisionId,string filename,byte[] bytes,string structure,string sha256)
    {
        var revision=1;
        if(cmd.Version==0)await Execute("INSERT INTO print_templates(id,company_id,name,kind,current_revision,created_by) VALUES(@Id,@CompanyId,@Name,@Kind,1,@by)",new{cmd.Id,a.CompanyId,cmd.Name,cmd.Kind,by=a.Id});
        else
        {
            await Execute("UPDATE print_template_analysis_jobs SET status='superseded',finished_at=now() WHERE company_id=@CompanyId AND id=(SELECT job_id FROM print_templates WHERE company_id=@CompanyId AND id=@Id) AND status='running'",new{a.CompanyId,cmd.Id});
            revision=await One<int>("UPDATE print_templates SET name=@Name,version=version+1,current_revision=current_revision+1,state='uploaded',job_id=NULL WHERE company_id=@CompanyId AND id=@Id AND version=@Version RETURNING current_revision",new{a.CompanyId,cmd.Id,cmd.Version,cmd.Name});if(revision==0)throw new RuleViolation("模板已更新，请刷新。");
        }
        var fileId=await fileService.UploadAsync(a,filename,OfficeContentType(Path.GetExtension(filename).TrimStart('.').ToLowerInvariant()),bytes,sha256);
        await Execute("INSERT INTO print_template_revisions(id,company_id,template_id,revision,file_id,format,structure_json,created_by) VALUES(@revisionId,@CompanyId,@Id,@revision,@fileId,@format,@structure,@by)",new{revisionId,fileId,a.CompanyId,cmd.Id,revision,format=Path.GetExtension(filename).TrimStart('.').ToLowerInvariant(),structure,by=a.Id});
        await Audit(a,"template.upload",cmd.Id,"保存模板原件修订");
    }
    public Task UpgradeTemplateStructureAsync(Actor a,Guid revisionId,string structure)
        =>Execute("UPDATE print_template_revisions SET structure_json=@structure WHERE company_id=@CompanyId AND id=@revisionId",new{a.CompanyId,revisionId,structure});
    public async Task SaveTemplateMappingAsync(Actor a,PrintTemplate t,string mapping,bool complete)
    {
        Changed(await Execute("UPDATE print_templates SET version=version+1,state=@state WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,t.Id,t.Version,state=complete?"reviewed":"needs_review"}));
        await AddMapping(a,t.RevisionId,mapping,complete,"manual");await Audit(a,"template.review",t.Id,"保存模板字段校对");
    }
    Task AddMapping(Actor a,Guid revision,string mapping,bool complete,string source)=>Execute("INSERT INTO print_template_mappings(id,company_id,revision_id,mapping_json,complete,source,created_by) VALUES(@id,@CompanyId,@revision,@mapping,@complete,@source,@by)",new{id=Guid.NewGuid(),a.CompanyId,revision,mapping,complete,source,by=a.Id});
    public async Task StartTemplateAnalysisAsync(Actor a,PrintTemplate t,TemplateAnalysisSnapshot s)
    {
        await Execute("INSERT INTO print_template_analysis_jobs(id,company_id,template_id,revision_id,model_version_id,policy_revision,policy_json,status,deadline,created_by) VALUES(@JobId,@CompanyId,@TemplateId,@RevisionId,@model,@policy,@json,'running',now()+make_interval(secs => @seconds),@by)",new{s.JobId,a.CompanyId,s.TemplateId,s.RevisionId,model=s.Connection.VersionId,policy=s.Policy.Revision,json=JsonSerializer.Serialize(s.Policy),seconds=s.Policy.TimeoutSeconds+30,by=a.Id});
        Changed(await Execute("UPDATE print_templates SET state='analyzing',version=version+1,job_id=@JobId WHERE company_id=@CompanyId AND id=@Id AND version=@Version",new{a.CompanyId,t.Id,t.Version,s.JobId}));await Audit(a,"template.analyze",t.Id,"开始模板字段分析");
    }
    public async Task<bool> FinishTemplateAnalysisAsync(Actor a,TemplateAnalysisSnapshot s,TemplateAnalysisResult result)
    {
        var rows=await Execute("UPDATE print_template_analysis_jobs SET status=@status,error_code=@error,finished_at=now() WHERE company_id=@CompanyId AND id=@JobId AND status='running' AND deadline>now()",new{a.CompanyId,s.JobId,status=result.Mapping is null?"failed":"succeeded",error=result.ErrorCode});
        if(rows==0)return false;
        Changed(await Execute("UPDATE print_templates SET version=version+1,state=@state WHERE company_id=@CompanyId AND id=@TemplateId AND job_id=@JobId",new{a.CompanyId,s.TemplateId,s.JobId,state=result.Mapping is null?"failed":"needs_review"}));
        if(result.Mapping is not null)await AddMapping(a,s.RevisionId,JsonSerializer.Serialize(result.Mapping),false,"agent");
        await Audit(a,"template.analyzed",s.TemplateId,"结束模板字段分析");return true;
    }
    public async Task RecoverTemplateAnalysisAsync(Actor a,Guid id)
    {
        var changed=await Execute("UPDATE print_template_analysis_jobs SET status='failed',error_code='timeout',finished_at=now() WHERE company_id=@CompanyId AND template_id=@id AND status='running' AND deadline<=now()",new{a.CompanyId,id});
        if(changed>0){await Execute("UPDATE print_templates SET state='failed',version=version+1 WHERE company_id=@CompanyId AND id=@id AND state='analyzing' AND job_id IN(SELECT id FROM print_template_analysis_jobs WHERE company_id=@CompanyId AND status='failed')",new{a.CompanyId,id});await Audit(a,"template.recover",id,"恢复中断的模板分析");}
    }
    sealed class TemplateFileRow:IStoredFileContent{public Guid FileId{get;set;}public string Filename{get;set;}="";public string Format{get;set;}="";public byte[] Data{get;set;}=[];}
}
