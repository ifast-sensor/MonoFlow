using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<DocumentFlowDefinition?> ActiveFlowAsync(Guid company,string kind);
    Task<DocumentFlowDefinition?> FlowDraftAsync(Guid company,string kind);
    Task<DocumentFlowDefinition?> FlowDefinitionAsync(Guid company,Guid id);
    Task SaveFlowDraftAsync(Actor actor,DocumentFlowDefinition definition);
    Task PublishFlowAsync(Actor actor,DocumentFlowDefinition definition);
    Task EnsureDefaultFlowAsync(Guid company,DocumentFlowDefinition definition);
    Task<DocumentFlowInstance?> FlowInstanceAsync(Guid company,DocumentFlowTarget target);
    Task CreateFlowInstanceAsync(Actor actor,DocumentFlowTarget target,DocumentFlowDefinition definition,string stage);
    Task CompleteFlowActionAsync(Actor actor,DocumentFlowTarget target,DocumentFlowInstance instance,DocumentFlowTransition transition,string note,bool touchDocument);
    Task<IReadOnlyList<DocumentFlowEvent>> FlowEventsAsync(Guid company,Guid instance);
    Task<IReadOnlySet<Guid>> FlowActorRolesAsync(Actor actor);
    Task<T> PreviewDocumentActionAsync<T>(Func<Task<T>> work);
}
public sealed partial class DocumentFlowService(ICurrentUser current,IUnitOfWork database)
{
    readonly BusinessExecutor run=new(current,database);
    internal static DocumentFlowDefinition Copy(DocumentFlowDefinition input)=>JsonSerializer.Deserialize<DocumentFlowDefinition>(JsonSerializer.Serialize(input))!;
    public Task<DocumentFlowDefinition> GetDraftAsync(string kind)=>run.Query(async(db,a)=>
    {
        a.Require("business.setting");var draft=await db.FlowDraftAsync(a.CompanyId,kind);
        if(draft is not null)return draft;
        var result=Copy(await ActiveWithinAsync(db,a.CompanyId,kind));result.Id=Guid.Empty;result.Version=0;result.State="draft";result.Active=false;return result;
    });
    public Task<DocumentFlowDefinition> GetPublishedAsync(string kind)=>run.Query((db,a)=>{if(!a.Has("business.setting"))a.Require(kind+".view");return ActiveWithinAsync(db,a.CompanyId,kind);});
    public Task<IReadOnlyList<RoleInfo>> RolesAsync()=>run.Query((db,a)=>{a.Require("business.setting");return db.RolesAsync(a.CompanyId);});
    public Task<Guid> SaveDraftAsync(DocumentFlowDefinition input,Guid key)=>run.Write(async(db,a)=>
    {
        a.Require("business.setting");var snapshot=Copy(input);snapshot.ValidateDraft();Normalize(snapshot);await ValidateRoles(db,a,snapshot,false);
        return await BusinessExecutor.Once(db,a,"flow.draft.save",key,snapshot,async()=>{snapshot.State="draft";snapshot.Active=false;await db.SaveFlowDraftAsync(a,snapshot);return snapshot.Id;});
    });
    public Task<Guid> PublishAsync(DocumentFlowDefinition input,Guid key)=>run.Write(async(db,a)=>
    {
        a.Require("business.setting");var snapshot=Copy(input);snapshot.Validate();Normalize(snapshot);await ValidateRoles(db,a,snapshot,true);
        return await BusinessExecutor.Once(db,a,"flow.publish",key,snapshot,async()=>{await db.PublishFlowAsync(a,snapshot);return snapshot.Id;});
    });
    internal static async Task<DocumentFlowDefinition> ActiveWithinAsync(IWorkspace db,Guid company,string kind)
    {
        var definition=await db.ActiveFlowAsync(company,kind)??DocumentFlowDefinition.Default(kind);
        if(definition.Id==Guid.Empty)definition.Id=StableId(company+"/"+kind+"/default");definition.Validate();return definition;
    }
    public static Guid StableId(string value)=>Guid.Parse(Convert.ToHexString(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.UTF8.GetBytes(value))));
    static void Normalize(DocumentFlowDefinition d)
    {
        foreach(var s in d.Stages){s.Label=s.Label.Trim();s.NextHint=s.NextHint?.Trim()??"";}
        foreach(var t in d.Transitions){t.Label=t.Label.Trim();if(!t.Condition.StartsWith("amount_"))t.Amount=null;}
    }
    static async Task ValidateRoles(IWorkspace db,Actor a,DocumentFlowDefinition d,bool publish)
    {
        var available=await db.RolesAsync(a.CompanyId);
        if(d.Transitions.Any(t=>t.RoleId is Guid id&&!available.Any(r=>r.Id==id)))throw new RuleViolation("办理角色不存在或不属于本公司。");
        if(publish&&d.Transitions.Any(t=>t.Action=="advance"&&!available.Any(r=>r.Id==t.RoleId&&r.Grants.Any(g=>g.Permission=="document.flow.act"))))throw new RuleViolation("审核办理角色须具有办理自定义审核与阶段流转权限。");
    }
}
