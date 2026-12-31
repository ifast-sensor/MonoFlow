using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class TemplateTrialService(ICurrentUser current,IUnitOfWork database,IOfficeTemplateRenderer renderer)
{
    public const string EngineVersion="openxml-fill-v5";
    readonly BusinessExecutor run=new(current,database);
    static void Access(Actor a)=>a.Require("template.manage");
    public Task<IReadOnlyList<TemplateTrial>> ListAsync(Guid id)=>run.Read((db,a)=>{Access(a);return db.TemplateTrialsAsync(a.CompanyId,id);});
    public Task<TemplateFile> DownloadAsync(Guid id,bool contents=true)=>run.Read(async(db,a)=>{Access(a);return await db.TemplateTrialFileAsync(a.CompanyId,id,contents)??throw new RuleViolation("样张不存在或不可访问。");});
    public Task RecoverAsync(Guid id)=>run.Write(async(db,a)=>{Access(a);await db.RecoverTemplateTrialsAsync(a,id);return true;});
    public Task<int> CleanupAsync(Guid id,long version)=>run.Write((db,a)=>CleanupWithinAsync(db,a,id,version));
    internal static async Task<int> CleanupWithinAsync(IWorkspace db,Actor a,Guid id,long version)
    {
        Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(t.Version,version);
        var old=TemplateTrial.CleanupCandidates(await db.TemplateTrialsAsync(a.CompanyId,id),t);
        if(old.Count>0)await db.CleanTemplateTrialsAsync(a,t,old.Select(x=>x.Id).ToArray());
        return old.Count;
    }
    public Task<bool> GenerateAsync(Guid id,long version,CancellationToken token=default)=>GenerateAsync(id,version,token,null,null);
    internal async Task<bool> GenerateAsync(Guid id,long version,CancellationToken token,Guid? jobId,Func<IWorkspace,Actor,Guid,bool,Task>? reserved)
    {
        var start=await run.Write<(TemplateTrialSnapshot? Snapshot,bool Ready)>(async(db,a)=>
        {
            Access(a);var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");if(jobId is Guid previousId && (await db.TemplateTrialsAsync(a.CompanyId,id)).FirstOrDefault(x=>x.Id==previousId) is {} previous)
            {
                if(reserved is not null)await reserved(db,a,previous.Id,true);
                return (null,previous.Status=="ready");
            }
            BusinessExecutor.Version(t.Version,version);
            if(t.State!="reviewed"||t.MappingId is null)throw new RuleViolation("请先完成字段校对。");
            await db.RecoverTemplateTrialsAsync(a,id);var trials=await db.TemplateTrialsAsync(a.CompanyId,id);
            if(trials.Any(x=>x.Status=="running"))throw new RuleViolation("已有试打正在执行，请稍后刷新。");
            if(trials.Count>=100)throw new RuleViolation("此模板已达到 100 组试打记录，请清理旧样张后重试；发布过的样张会保留。");
            var trial=new TemplateTrial{Id=jobId??Guid.NewGuid(),TemplateId=id,RevisionId=t.RevisionId,MappingId=t.MappingId.Value,SourceHash=t.Sha256,Engine=renderer.Engine,Converter=renderer.Engine};
            await db.StartTemplateTrialAsync(a,t,trial);
            if(reserved is not null)await reserved(db,a,trial.Id,false);
            return (new TemplateTrialSnapshot(a.CompanyId,t,trial,(await db.TemplateFileAsync(a.CompanyId,t.RevisionId))!.Data),false);
        });
        if(start.Snapshot is not {} snapshot)return start.Ready;
        var artifacts=new List<TemplateTrialArtifact>();var error="";
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var mapping=JsonSerializer.Deserialize<TemplateMapping>(snapshot.Template.MappingJson)!;
            foreach(var sample in TemplateTrialData.Samples(snapshot.Template.Kind,mapping))
            {
                timeout.Token.ThrowIfCancellationRequested();var office=renderer.Render(snapshot.Template.Format,snapshot.Template.Kind,snapshot.Source,mapping,sample);
                artifacts.Add(Artifact(sample.Scenario,snapshot.Template.Format,office));
                timeout.Token.ThrowIfCancellationRequested();
                if(artifacts.Sum(x=>x.Size)>60*1024*1024)throw new RuleViolation("试打产物超过 60 MB，请简化原件。");
            }
        }
        catch(OperationCanceledException){error=token.IsCancellationRequested?"试打已取消，可以重试。":"试打超时，请简化原件后重试。";}
        catch(RuleViolation ex){error=ex.Message;}
        // Recheck authorization before persisting generated files; abandoned jobs expire on refresh.
        return await run.Write(async(db,a)=>{Access(a);if(a.CompanyId!=snapshot.CompanyId)throw new RuleViolation("模板不可访问。");return await db.FinishTemplateTrialAsync(a,snapshot.Trial,error.Length==0?artifacts:[],error);});
    }
    static TemplateTrialArtifact Artifact(string scenario,string format,byte[] bytes)
    {
        if(bytes.Length==0||bytes.Length>GeneratedFileLimits.MaximumBytes)throw new RuleViolation("试打文件为空或超过 20 MB。");
        if(format is not ("docx" or "xlsx"))throw new RuleViolation("模板仅支持 Word 和 Excel。");
        return new(){Scenario=scenario,Format=format,Data=bytes,Size=bytes.LongLength,Sha256=Convert.ToHexString(SHA256.HashData(bytes))};
    }
    public Task PublishAsync(TemplatePublish cmd)=>run.Write(async(db,a)=>{await PublishWithinAsync(db,a,cmd,renderer.Engine);return true;});
    internal static async Task PublishWithinAsync(IWorkspace db,Actor a,TemplatePublish cmd,string engine)
    {
        Access(a);a.Require("template.publish");var t=await db.TemplateAsync(a.CompanyId,cmd.TemplateId)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(t.Version,cmd.Version);
        var trial=await db.TemplateTrialAsync(a.CompanyId,cmd.TrialId)??throw new RuleViolation("试打记录不存在。");
        if(t.State!="reviewed"||trial.TemplateId!=t.Id||trial.RevisionId!=t.RevisionId||trial.MappingId!=t.MappingId||trial.SourceHash!=t.Sha256||trial.Status!="ready")throw new RuleViolation("试打与当前已校对版本不一致，请重新试打。");
        if(trial.Engine!=engine)throw new RuleViolation("生成引擎已经变化，请重新试打。");
        if(new[]{"single","multiple","long"}.Any(s=>trial.Artifacts.Count(f=>f.Scenario==s&&f.Format==t.Format)!=1))throw new RuleViolation("三组 Word / Excel 样张不完整，请重新试打。");
        if(!cmd.LayoutChecked||!cmd.FieldsChecked||!cmd.SamplesCleared)throw new RuleViolation("请查看三组样张并完成发布核对。");
        await db.PublishTemplateAsync(a,t,trial);
    }
    public Task DisableAsync(Guid id,long version)=>run.Write(async(db,a)=>{await DisableWithinAsync(db,a,id,version);return true;});
    internal static async Task DisableWithinAsync(IWorkspace db,Actor a,Guid id,long version){Access(a);a.Require("template.publish");var t=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(t.Version,version);await db.DisableTemplateAsync(a,t);}
}
