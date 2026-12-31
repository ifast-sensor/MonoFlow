using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
    async Task<(string Text,bool Prepared)> ExecuteTemplateLifecycleTool(Guid conversation,Guid turn,string tool,JsonElement args,CancellationToken token)
    {
        if(templateTrials is null||templates is null)throw new RuleViolation("当前环境尚未配置模板服务。");
        CheckOptional(args,tool=="read_template_trial"?["artifactId"]:tool=="revise_print_template"?["id","fileId"]:tool=="generate_template_trials"?["id"]:[],"id");
        bool? generated=null;
        if(tool is "generate_template_trials" or "revise_print_template")
        {
            var id=ReadReference(args.GetProperty("id"),"$.id");
            var t=await run.Read(async(db,a)=>{
                await TemplateToolAccess(db,a,conversation,turn);var c=await Access(db,a,conversation);
                if(c.TemplateId is Guid bound&&bound!=id)throw new RuleViolation("当前会话只允许修改绑定的模板。");
                var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;
                if(!guard.Templates.TryGetValue(id,out var version))throw new RuleViolation("请先读取当前模板。");
                var target=await db.TemplateAsync(a.CompanyId,id)??throw new RuleViolation("模板不存在。");BusinessExecutor.Version(target.Version,version);
                if(tool=="revise_print_template"){
                    var fileId=ReadReference(args.GetProperty("fileId"),"$.fileId");
                    if(!guard.Files.Contains(fileId))throw new RuleViolation("请先读取当前会话文件清单。");
                    foreach(var viewer in await Audience(db,a,c))await ConversationDocumentAccess.ReadAsync(db,viewer,conversation,fileId,[],data:false);
                }
                return target;
            });
            if(tool=="generate_template_trials")generated=await templateTrials.GenerateAsync(t.Id,t.Version,token);
            else await templates.ImportConversationAsync(conversation,ReadReference(args.GetProperty("fileId"),"$.fileId"),t.Kind,t.Name,token,t.Id,t.Version);
        }
        var current=await ReadTemplateForTurn(conversation,turn,args);
        var trials=await templateTrials.ListAsync(current.Id);
        if(tool=="read_template_trial")
        {
            var artifactId=ReadReference(args.GetProperty("artifactId"),"$.artifactId");
            var trial=trials.SingleOrDefault(t=>t.Artifacts.Any(f=>f.Id==artifactId))??throw new RuleViolation("样张不属于当前模板。");
            var file=await templateTrials.DownloadAsync(artifactId);
            var structure=templates.InspectFile(file);
            return(JsonSerializer.Serialize(new{templateId=current.Id,trialId=trial.Id,artifactId,trial.Engine,trial.RevisionId,trial.MappingId,
                currentVersion=trial.RevisionId==current.RevisionId&&trial.MappingId==current.MappingId,structure,
                downloadUrl=$"/files/template-trials/{artifactId}",evidence="生成文件的文字与结构；不等于实际分页、字体和图片已核对。"},ContextJson),false);
        }
        return await run.Read(async(db,a)=>{
            await TemplateToolAccess(db,a,conversation,turn);
            return(JsonSerializer.Serialize(new{status=generated is null||generated==true&&trials.FirstOrDefault()?.Status=="ready"?"completed":"partial",template=TemplateSummary(current),patches=(await db.TemplatePatchesAsync(a,conversation)).Where(p=>p.TemplateId==current.Id).Select(p=>new{p.Id,p.AppliedAt,p.CreatedAt}),revisions=(await db.TemplateRevisionsAsync(a.CompanyId,current.Id)).Select(t=>new{t.RevisionId,t.Revision,t.Filename,t.State}),
                trials=trials.Select(t=>new{t.Id,t.RevisionId,t.MappingId,t.Engine,t.Status,t.Error,t.PublicationId,t.CreatedAt,
                    currentVersion=t.RevisionId==current.RevisionId&&t.MappingId==current.MappingId,
                    artifacts=t.Artifacts.Select(f=>new{f.Id,f.Scenario,f.Format,f.Size,downloadUrl=$"/files/template-trials/{f.Id}"})}),
                defaults=new{chinese=await db.TemplateDefaultAsync(a.CompanyId,current.Kind,"zh-CN"),english=await db.TemplateDefaultAsync(a.CompanyId,current.Kind,"en-US")}},ContextJson),false);
        });
    }
}
