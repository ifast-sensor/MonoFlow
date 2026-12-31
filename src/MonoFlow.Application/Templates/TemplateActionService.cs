using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// Commands share the page services' transaction methods; approval owns the transaction and retry boundary.
public sealed record TemplateAction(Guid Id,long Version,string Action,Guid? ConversationId,Guid Key,
    Guid? PatchId=null,Guid? TrialId=null,string Language="",long DefaultRevision=0,
    bool LayoutChecked=false,bool FieldsChecked=false,bool SamplesCleared=false);
internal static class TemplateActionService
{
    internal static async Task<PrintTemplate> Read(IWorkspace db,Actor a,TemplateAction cmd)
    {
        a.Require("template.manage");
        return await db.TemplateAsync(a.CompanyId,cmd.Id)??throw new RuleViolation("模板不存在或不可访问。");
    }
    internal static async Task Save(IWorkspace db,Actor a,TemplateAction cmd)
    {
        var t=await Read(db,a,cmd);BusinessExecutor.Version(t.Version,cmd.Version);
        switch(cmd.Action)
        {
            case "apply_patch":
                var patch=await Patch(db,a,cmd,t);
                await ApplyPatch(db,a,t,patch);
                await db.MarkTemplatePatchAppliedAsync(a,cmd.PatchId!.Value);break;
            case "complete":
                if(t.MappingJson.Length==0)throw new RuleViolation("模板尚无字段映射。");
                await TemplateService.SaveMappingWithinAsync(db,a,t,JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!,true);break;
            case "publish":
                await TemplateTrialService.PublishWithinAsync(db,a,new(t.Id,t.Version,cmd.TrialId??throw new RuleViolation("缺少试打记录。"),cmd.LayoutChecked,cmd.FieldsChecked,cmd.SamplesCleared),TemplateTrialService.EngineVersion);break;
            case "disable":await TemplateTrialService.DisableWithinAsync(db,a,t.Id,t.Version);break;
            case "cleanup_trials":await TemplateTrialService.CleanupWithinAsync(db,a,t.Id,t.Version);break;
            case "set_default":
                await TemplateDefaultService.SaveWithinAsync(db,a,new(){Kind=t.Kind,Language=cmd.Language,PublicationId=t.PublishedId??throw new RuleViolation("模板尚未发布。"),Revision=cmd.DefaultRevision},cmd.Key);break;
            default:throw new RuleViolation("模板操作无效。");
        }
    }
    internal static async Task ApplyPatch(IWorkspace db,Actor a,PrintTemplate t,TemplatePatch patch)
    {
        if(patch.Version!=t.Version||patch.RevisionId!=t.RevisionId)throw new RuleViolation("模板版本已变化，请重新核对。","version_conflict");
        var structure=JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!;
        var mapping=t.MappingJson.Length==0?TemplateMapping.Empty(structure):JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!;
        await TemplateService.SaveMappingWithinAsync(db,a,t,TemplatePatchRules.Apply(patch,structure,t.Kind,mapping),false);
    }
    static async Task<TemplatePatch> Patch(IWorkspace db,Actor a,TemplateAction cmd,PrintTemplate t)
    {
        if(cmd.ConversationId is not Guid conversation)throw new RuleViolation("请在原会话读取此补丁。");
        var c=await db.AgentConversationAsync(a,conversation)??throw new RuleViolation("会话不可访问。");
        if(c.TemplateId is Guid bound&&bound!=t.Id)throw new RuleViolation("当前会话只允许修改绑定的模板。");
        var proposal=(await db.TemplatePatchesAsync(a,conversation)).SingleOrDefault(p=>p.Id==cmd.PatchId&&p.TemplateId==t.Id)??throw new RuleViolation("补丁不属于当前会话和模板。");
        if(proposal.AppliedAt is not null)throw new RuleViolation("补丁已应用，请读取当前模板。");
        var patch=JsonSerializer.Deserialize<TemplatePatch>(proposal.PatchJson)!;
        if(patch.RevisionId!=t.RevisionId||patch.Version!=t.Version)throw new RuleViolation("模板版本已变化，请基于当前映射准备补丁。");
        return patch;
    }
    internal static async Task<AgentMaintenancePreview> Preview(IWorkspace db,Actor a,TemplateAction cmd)
    {
        var t=await Read(db,a,cmd);
        async Task<JsonElement> Snapshot()
        {
            var current=await Read(db,a,cmd);
            var structure=JsonSerializer.Deserialize<TemplateStructure>(current.StructureJson)!;
            var mapping=current.MappingJson.Length==0?TemplateMapping.Empty(structure):JsonSerializer.Deserialize<TemplateMapping>(current.MappingJson)!;
            var trials=await db.TemplateTrialsAsync(a.CompanyId,t.Id);
            var rule=cmd.Action=="set_default"?await db.TemplateDefaultAsync(a.CompanyId,t.Kind,cmd.Language):null;
            return JsonSerializer.SerializeToElement(new{kind=t.Kind,action=cmd.Action,state=current.State,bindings=mapping.Bindings,loops=mapping.Loops,
                trialId=cmd.TrialId,trialRecords=cmd.Action=="cleanup_trials"?trials.Select(x=>x.Id).ToArray():[],
                published=current.PublishedId is not null,
                language=cmd.Language,defaultPublication=rule?.PublicationId},new JsonSerializerOptions{PropertyNamingPolicy=JsonNamingPolicy.CamelCase});
        }
        var before=await Snapshot();var after=await db.PreviewAgentOperationsAsync(a,Guid.Empty,async()=>{await Save(db,a,cmd);return await Snapshot();});
        return new("template","update",t.Id,t.Version,t.Name,before,after);
    }
}
