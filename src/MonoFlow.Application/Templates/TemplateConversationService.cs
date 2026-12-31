using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class TemplateConversationService(ICurrentUser current,IUnitOfWork database)
{
    readonly BusinessExecutor run=new(current,database);
    static void Access(Actor a)=>a.Require("template.manage");
    public Task<IReadOnlyList<AgentConversation>> ListAsync(Guid templateId,bool includeArchived=false)=>run.Read(async(db,a)=>
    {
        Access(a);_=await db.TemplateAsync(a.CompanyId,templateId)??throw new RuleViolation("模板不存在或不可访问。");
        var active=await db.AgentConversationsAsync(a,templateId:templateId);
        if(!includeArchived)return active;
        var archived=await db.AgentConversationsAsync(a,archived:true,templateId:templateId);
        return active.Concat(archived).OrderBy(c=>c.Archived).ThenByDescending(c=>c.LastActivityAt).ToArray();
    });
    public Task<Guid> GetOrCreateAsync(Guid templateId)=>OpenAsync(templateId,false);
    public Task<Guid> CreateAsync(Guid templateId)=>OpenAsync(templateId,true);
    Task<Guid> OpenAsync(Guid templateId,bool startNew)=>run.Write(async(db,a)=>
    {
        Access(a);var template=await db.TemplateAsync(a.CompanyId,templateId)??throw new RuleViolation("模板不存在或不可访问。");
        if(!startNew){var existing=(await db.AgentConversationsAsync(a,templateId:templateId)).FirstOrDefault();if(existing is not null)return existing.Id;}
        var id=Guid.NewGuid();await db.CreateAgentConversationAsync(a,id,Guid.NewGuid().ToString("N"),templateId,"模板校对 · "+template.Name);return id;
    });
    public Task<IReadOnlyList<TemplatePatchProposal>> PatchesAsync(Guid conversation)=>run.Read(async(db,a)=>
    {
        Access(a);var c=await db.AgentConversationAsync(a,conversation)??throw new RuleViolation("会话不存在或不可访问。");if(c.TemplateId is null)throw new RuleViolation("该会话不是模板校对会话。");
        return await db.TemplatePatchesAsync(a,conversation);
    });
    public Task MarkAppliedAsync(Guid patch)=>run.Write(async(db,a)=>{Access(a);await db.MarkTemplatePatchAppliedAsync(a,patch);return true;});
}
