using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
    static async Task<(string Text,bool Prepared)> PrepareTemplateAction(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,AgentConversation c,AgentTurn turn,JsonElement args,AgentGuard guard)
    {
        CheckOptional(args,["id","action"],"patchId","trialId","language","layoutChecked","fieldsChecked","samplesCleared");
        var id=ReadReference(args.GetProperty("id"),"$.id");
        if(c.TemplateId is Guid bound&&bound!=id)throw new RuleViolation("当前会话只允许修改绑定的模板。");
        audience.RequireAll("template.manage");
        if(!guard.Templates.TryGetValue(id,out var version))throw new RuleViolation("请先读取当前模板。");
        Guid? Reference(string key)=>args.TryGetProperty(key,out var v)?ReadReference(v,"$."+key):null;
        bool Flag(string key)=>args.TryGetProperty(key,out var v)&&v.GetBoolean();
        var action=ReadText(args.GetProperty("action"),"$.action");var language=args.TryGetProperty("language",out var lang)?ReadText(lang,"$.language"):"";
        var t=await db.TemplateAsync(executor.CompanyId,id)??throw new RuleViolation("模板不存在。");
        var defaultRevision=action=="set_default"?(await db.TemplateDefaultAsync(executor.CompanyId,t.Kind,language))?.Revision??0:0;
        var cmd=new TemplateAction(id,version,action,c.Id,Guid.NewGuid(),Reference("patchId"),Reference("trialId"),language,defaultRevision,Flag("layoutChecked"),Flag("fieldsChecked"),Flag("samplesCleared"));
        var preview=await TemplateActionService.Preview(db,executor,cmd);var payload=JsonSerializer.Serialize(cmd);var json=JsonSerializer.Serialize(preview);
        const string kind="template",operation="update";
        await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=c.Id,TurnId=turn.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json})});
        return("模板操作已准备，尚未执行。",true);
    }
    static async Task ReadTemplateAction(IWorkspace db,Actor a,AgentProposal p)=>await TemplateActionService.Read(db,a,JsonSerializer.Deserialize<TemplateAction>(p.PayloadJson)!);
    static async Task<Guid> ConfirmTemplateAction(IWorkspace db,Actor a,AgentProposal p,bool record)
    {
        var cmd=JsonSerializer.Deserialize<TemplateAction>(p.PayloadJson)!;var preview=await TemplateActionService.Preview(db,a,cmd);var json=JsonSerializer.Serialize(preview);
        if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
        await TemplateActionService.Save(db,a,cmd);
        if(record){await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",cmd.Id,preview.Name);await RememberTemplates(db,a,p.ConversationId,[(await db.TemplateAsync(a.CompanyId,cmd.Id))!]);}
        return cmd.Id;
    }
}
