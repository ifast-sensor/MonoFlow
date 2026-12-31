using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
    sealed class FlowDefinitionRow{public Guid Id{get;set;}public string Kind{get;set;}="";public long Revision{get;set;}public long Version{get;set;}public string State{get;set;}="";public bool Active{get;set;}public string Payload{get;set;}="";}
    async Task<DocumentFlowDefinition?> ReadFlow(string sql,object args)
    {
        var row=await One<FlowDefinitionRow>(sql,args);if(row is null)return null;
        DocumentFlowDefinition d;try{d=JsonSerializer.Deserialize<DocumentFlowDefinition>(row.Payload)??throw new RuleViolation("流程配置无法读取。");}catch(JsonException){throw new RuleViolation("流程配置无法读取。");}
        d.Id=row.Id;d.Kind=row.Kind;d.Revision=row.Revision;d.Version=row.Version;d.State=row.State;d.Active=row.Active;return d;
    }
    const string FlowColumns="id,kind,revision,version,state,active,payload::text";
    public Task<DocumentFlowDefinition?> ActiveFlowAsync(Guid company,string kind)=>ReadFlow($"SELECT {FlowColumns} FROM document_flow_definitions WHERE company_id=@company AND kind=@kind AND active",new{company,kind});
    public Task<DocumentFlowDefinition?> FlowDraftAsync(Guid company,string kind)=>ReadFlow($"SELECT {FlowColumns} FROM document_flow_definitions WHERE company_id=@company AND kind=@kind AND state='draft'",new{company,kind});
    public Task<DocumentFlowDefinition?> FlowDefinitionAsync(Guid company,Guid id)=>ReadFlow($"SELECT {FlowColumns} FROM document_flow_definitions WHERE company_id=@company AND id=@id",new{company,id});
    public async Task EnsureDefaultFlowAsync(Guid company,DocumentFlowDefinition d)
    {
        await Execute("INSERT INTO document_flow_definitions(id,company_id,kind,revision,state,active,payload) VALUES(@Id,@company,@Kind,@Revision,'published',true,@payload::jsonb) ON CONFLICT DO NOTHING",new{d.Id,company,d.Kind,d.Revision,payload=JsonSerializer.Serialize(d)});
    }
    public async Task SaveFlowDraftAsync(Actor a,DocumentFlowDefinition d)
    {
        var revision=await One<long>("SELECT COALESCE(max(revision),0) FROM document_flow_definitions WHERE company_id=@CompanyId AND kind=@Kind AND active",new{a.CompanyId,d.Kind});
        if(revision!=d.Revision)throw new RuleViolation("已启用的流程版本已变化，请刷新配置后重试。");
        if(d.Id==Guid.Empty)
        {
            d.Id=Guid.NewGuid();Changed(await Execute("INSERT INTO document_flow_definitions(id,company_id,kind,revision,state,active,payload,updated_by) VALUES(@Id,@CompanyId,@Kind,@Revision,'draft',false,@payload::jsonb,@by) ON CONFLICT DO NOTHING",new{d.Id,a.CompanyId,d.Kind,d.Revision,payload=JsonSerializer.Serialize(d),by=a.Id}));
        }
        else Changed(await Execute("UPDATE document_flow_definitions SET payload=@payload::jsonb,version=version+1,updated_by=@by,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND state='draft'",new{d.Id,a.CompanyId,d.Version,payload=JsonSerializer.Serialize(d),by=a.Id}));
        await Audit(a,"flow.draft.save",d.Id,JsonSerializer.Serialize(new{d.Kind,d.Version}));
    }
    public async Task PublishFlowAsync(Actor a,DocumentFlowDefinition d)
    {
        await SaveFlowDraftAsync(a,d);
        var revision=await One<long>("SELECT COALESCE(max(revision),0)+1 FROM document_flow_definitions WHERE company_id=@CompanyId AND kind=@Kind AND state='published'",new{a.CompanyId,d.Kind});
        await Execute("UPDATE document_flow_definitions SET active=false WHERE company_id=@CompanyId AND kind=@Kind AND active",new{a.CompanyId,d.Kind});
        var draft=d.Id;d.Id=Guid.NewGuid();d.Revision=revision;d.Version=1;d.State="published";d.Active=true;
        await Execute("INSERT INTO document_flow_definitions(id,company_id,kind,revision,state,active,payload,updated_by) VALUES(@Id,@CompanyId,@Kind,@Revision,'published',true,@payload::jsonb,@by)",new{d.Id,a.CompanyId,d.Kind,d.Revision,payload=JsonSerializer.Serialize(d),by=a.Id});
        await Execute("DELETE FROM document_flow_definitions WHERE company_id=@CompanyId AND id=@draft AND state='draft'",new{a.CompanyId,draft});
        await Audit(a,"flow.publish",d.Id,JsonSerializer.Serialize(new{d.Kind,d.Revision}));
    }
    public Task<DocumentFlowInstance?> FlowInstanceAsync(Guid company,DocumentFlowTarget t)=>One<DocumentFlowInstance>("SELECT id,definition_id,version,stage FROM document_flow_instances WHERE company_id=@company AND kind=@Kind AND document_id=@Id AND document_version_id IS NOT DISTINCT FROM @VersionId",new{company,t.Kind,t.Id,t.VersionId});
    public async Task CreateFlowInstanceAsync(Actor a,DocumentFlowTarget t,DocumentFlowDefinition d,string stage)
    {
        var instanceId=DocumentFlowService.StableId(a.CompanyId+"/"+t.Kind+"/"+t.Id+"/"+t.VersionId);
        await Execute("INSERT INTO document_flow_instances(id,company_id,kind,document_id,document_version_id,definition_id,stage) VALUES(@instanceId,@CompanyId,@Kind,@documentId,@VersionId,@definition,@stage) ON CONFLICT DO NOTHING",new{instanceId,a.CompanyId,t.Kind,documentId=t.Id,t.VersionId,definition=d.Id,stage});
    }
    public async Task CompleteFlowActionAsync(Actor a,DocumentFlowTarget target,DocumentFlowInstance instance,DocumentFlowTransition transition,string note,bool touchDocument)
    {
        Changed(await Execute("UPDATE document_flow_instances SET stage=@To,version=version+1,updated_at=now() WHERE company_id=@CompanyId AND id=@Id AND version=@Version AND stage=@From",new{a.CompanyId,instance.Id,instance.Version,transition.To,transition.From}));
        await Execute("INSERT INTO document_flow_events(company_id,instance_id,from_stage,to_stage,action,label,note,actor_id) VALUES(@CompanyId,@Id,@From,@To,@Action,@Label,@note,@actor)",new{a.CompanyId,instance.Id,transition.From,transition.To,transition.Action,transition.Label,note,actor=a.Id});
        if(touchDocument)
        {
            var table=target.Kind switch{"quotation"=>"quotations","order"=>"orders","contract"=>"contracts","shipment"=>"shipments",_=>throw new RuleViolation("单据类型无效。")};
            Changed(await Execute($"UPDATE {table} SET version=version+1,updated_by=@actor,updated_at=now() WHERE company_id=@CompanyId AND id=@Id",new{a.CompanyId,target.Id,actor=a.Id}));
        }
        if(touchDocument)await Event(a,target.Kind+".flow.changed",target.Id,Guid.Empty);
        await Audit(a,"flow.action",target.Id,JsonSerializer.Serialize(new{target.Kind,instance.DefinitionId,transition.Key,transition.From,transition.To}));
    }
    public Task<IReadOnlyList<DocumentFlowEvent>> FlowEventsAsync(Guid company,Guid instance)=>Query<DocumentFlowEvent>("SELECT from_stage AS \"From\",to_stage AS \"To\",action,label,note,COALESCE(u.name,'升级初始化') AS actor,e.at FROM document_flow_events e LEFT JOIN users u ON u.company_id=e.company_id AND u.id=e.actor_id WHERE e.company_id=@company AND e.instance_id=@instance ORDER BY e.id",new{company,instance});
    public async Task<IReadOnlySet<Guid>> FlowActorRolesAsync(Actor a)=>(await Query<Guid>("SELECT role_id FROM user_roles WHERE company_id=@CompanyId AND user_id=@Id",new{a.CompanyId,a.Id})).ToHashSet();
    public async Task<T> PreviewDocumentActionAsync<T>(Func<Task<T>> work)
    {
        await Execute("SAVEPOINT document_action_preview");
        try{return await work();}finally{await Execute("ROLLBACK TO SAVEPOINT document_action_preview; RELEASE SAVEPOINT document_action_preview");}
    }
}
