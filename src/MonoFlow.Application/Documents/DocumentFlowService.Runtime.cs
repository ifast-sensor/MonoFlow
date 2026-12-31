using MonoFlow.Domain;
namespace MonoFlow.Application;

internal sealed record FlowSubject(DocumentFlowTarget Target,string Number,long Version,string Status,ResourceAuthorization Authorization,Guid? OrderId,decimal? Amount,bool NeedsReview,bool Reviewed,string Delivery,string Receipt,bool Corrected)
{
 public IReadOnlyList<SalesLine> SalesLines{get;init;}=[];
 public string Title{get;init;}="";
 public string CustomerName{get;init;}="";
 public bool DirectArchive{get;init;}
 public Guid[]? ShipmentOrderIds{get;init;}
 public Contract? Contract{get;init;}
 public ResourceAccess Access=>Authorization.Access!;
}
internal sealed record FlowActionPlan(FlowSubject Subject,DocumentFlowDefinition Definition,DocumentFlowInstance Instance,DocumentFlowTransition Transition);
public sealed partial class DocumentFlowService
{
    // 精简状态回执沿用同一流程与权限计算，不读取历史事件或重复组装单据详情。
    internal static async Task<(long Version,object State)> BusinessStateWithinAsync(IWorkspace db,Actor a,FlowSubject subject)
    {
        var target=subject.Target;var (definition,instance)=await ResolveWithinAsync(db,a,subject,false);
        var actions=target.Kind=="shipment"||subject.Authorization.Can(a,target.Kind+".amount.read")?await AvailableActions(db,a,subject,definition,instance):[];
        return(subject.Version,new{businessStatus=subject.Status,subject.Version,subject.NeedsReview,subject.Reviewed,workflow=new{definition.Id,definition.Revision,instanceVersion=instance.Version,currentStage=definition.Stages.Single(s=>s.Key==instance.Stage).Label},availableActions=actions.Select(t=>new{t.Key,t.Code,t.Label,t.FromLabel,t.ToLabel,t.Effect,t.RequiredFields,t.Suggested})});
    }
    public Task<DocumentFlowView> GetForDocumentAsync(DocumentFlowTarget target)=>run.Query((db,a)=>ViewWithinAsync(db,a,target));
    public Task<IReadOnlyList<DocumentFlowAvailableAction>> GetAvailableActionsAsync(DocumentFlowTarget target)=>run.Query(async(db,a)=>await GetAvailableActionsWithinAsync(db,a,target));
    internal static async Task<FlowSubject> SubjectAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        // 单据加载与金额门控统一交给各业务服务的 Load，避免流程、页面和小易各写一套。
        if(target.Kind is "quotation" or "order")
        {
            var order=target.Kind=="order";var d=await SalesService.Load(db,a,target.Id,order,includeAmounts:true);int? revision=null;
            if(target.VersionId is Guid requested&&requested!=d.VersionId&&!order)
            {
                var revisions=await db.QuoteRevisionsAsync(a.CompanyId,d.Id);revision=(revisions.SingleOrDefault(v=>v.Id==requested)??throw new RuleViolation("单据修订版不存在。")).Revision;
                d=await SalesService.Load(db,a,target.Id,false,revision,includeAmounts:true);
            }
            return new(new(target.Kind,d.Id,order?null:d.VersionId),d.Number,d.Version,d.Status,ResourceAuthorization.For(target.Kind,d.Access),null,d.Gross,d.NeedsReview,d.ReviewedBy is not null,d.DeliveryStatus,d.ReceiptStatus,false){SalesLines=d.Lines,Title=d.DisplayTitle,CustomerName=d.CustomerName};
        }
        if(target.Kind=="contract")
        {
            var c=await ContractService.Load(db,a,target.Id,includeAmounts:true);
            if(target.VersionId is Guid requested&&requested!=c.VersionId)
            {
                var revisions=await db.ContractRevisionsAsync(a.CompanyId,c.Id);var revision=(revisions.SingleOrDefault(v=>v.Id==requested)??throw new RuleViolation("合同修订版不存在。")).Revision;
                c=await ContractService.Load(db,a,target.Id,revision,includeAmounts:true);
            }
            return new(new("contract",c.Id,c.VersionId),c.Number,c.Version,c.Status,ResourceAuthorization.For(c),c.OrderId,c.Amount,false,false,"","",false){DirectArchive=c.DirectArchive,Contract=c,Title=c.Title,CustomerName=c.CustomerName};
        }
        if(target.Kind=="shipment")
        {
            var s=await ShipmentService.Load(db,a,target.Id);return new(new("shipment",s.Id),s.Number,s.Version,s.Status,ResourceAuthorization.For(s),s.OrderId,null,false,false,"","",s.FullyCorrected){ShipmentOrderIds=s.OrderIds(),Title=s.Title,CustomerName=s.CustomerName};
        }
        throw new RuleViolation("单据类型无效。");
    }
    internal static async Task<DocumentFlowView> ViewWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        var subject=await SubjectAsync(db,a,target);var (definition,instance)=await ResolveWithinAsync(db,a,subject,false);
        var events=instance.Id==Guid.Empty?Array.Empty<DocumentFlowEvent>():await db.FlowEventsAsync(a.CompanyId,instance.Id);
        if(subject.Target.Kind!="shipment"&&!subject.Authorization.Can(a,subject.Target.Kind+".amount.read"))
            events=events.Select(e=>e with{Note=""}).ToArray();
        var blocked=new List<DocumentFlowBlockedAction>();
        var actions=await AvailableActions(db,a,subject,definition,instance,blocked);
        return new(subject.Target,definition,instance,events,actions){BlockedActions=blocked};
    }
    public static async Task<IReadOnlyList<DocumentFlowAvailableAction>> GetAvailableActionsWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        var subject=await SubjectAsync(db,a,target);var (definition,instance)=await ResolveWithinAsync(db,a,subject,false);
        return await AvailableActions(db,a,subject,definition,instance);
    }
    static async Task<IReadOnlyList<DocumentFlowAvailableAction>> AvailableActions(IWorkspace db,Actor a,FlowSubject subject,DocumentFlowDefinition definition,DocumentFlowInstance instance,List<DocumentFlowBlockedAction>? blocked=null)
    {
        if(subject.DirectArchive)return [];
        var roles=definition.Transitions.Any(t=>t.RoleId.HasValue)?await db.FlowActorRolesAsync(a):new HashSet<Guid>();
        var actions=new List<DocumentFlowAvailableAction>();
        var current=subject.Target.Kind is "order" or "shipment"?subject:await SubjectAsync(db,a,new(subject.Target.Kind,subject.Target.Id));
        if(current.Target.VersionId==subject.Target.VersionId)
        foreach(var t in definition.Transitions.Where(t=>t.From==instance.Stage))
        {
            if(!await Allowed(db,a,subject,t,roles))continue;
            var from=definition.Stages.Single(s=>s.Key==t.From);var to=definition.Stages.Single(s=>s.Key==t.To);
            if(await ActionIssueAsync(db,a,subject,t,to) is {} reason){
                blocked?.Add(new(t.Key,t.Action,reason));
                continue;
            }
            var action=t.Action=="advance"?null:DocumentActionCatalog.Get(subject.Target.Kind,t.Action);
            actions.Add(new(t.Key,t.Action,definition.ActionLabel(t),t.From,t.To,definition.StageLabel(from),definition.StageLabel(to),action?.Effect??"记录审核或退回，不改变单据业务状态。",action?.Fields??["note"]){DefinitionId=definition.Id,FlowVersion=instance.Version,Suggested=t.Action=="advance"&&!to.Editable || action?.Suggested==true&&(t.Action!="close"||subject.Delivery is "fulfilled" or "delivery_ended"&&subject.Receipt=="received")});
        }
        return actions;
    }
    static async Task<string?> ActionIssueAsync(IWorkspace db,Actor actor,FlowSubject subject,DocumentFlowTransition transition,DocumentFlowStage to)
    {
        if(subject.Contract is {} contract)
            return ContractService.SourceOrderActionIssue(contract,transition.Action,transition.Action=="advance"&&!to.Editable);
        if(subject.Target.Kind=="order" && transition.Action=="confirm" && await db.ApprovedContractLinesChangedAsync(actor.CompanyId,subject.Target.Id))
            return "订单明细与已批准的合同不一致，请核对订单，或修订并重新批准合同后再确认订单。";
        return null;
    }

    internal static async Task<(DocumentFlowDefinition Definition,DocumentFlowInstance Instance)> ResolveWithinAsync(IWorkspace db,Actor a,FlowSubject subject,bool create)
    {
        var instance=await db.FlowInstanceAsync(a.CompanyId,subject.Target);
        if(instance is not null)
        {
            var stored=await db.FlowDefinitionAsync(a.CompanyId,instance.DefinitionId)??throw new RuleViolation("本单据流程版本无法读取，请联系管理员。");stored.Validate();
            var stage=stored.Stages.SingleOrDefault(s=>s.Key==instance.Stage)??throw new RuleViolation("单据当前阶段无效。");
            if(stage.Status!=subject.Status)throw new RuleViolation("流程阶段与单据业务状态不一致，请联系管理员。");
            instance=await SynchronizeFacts(db,a,subject,stored,instance,create);return(stored,instance);
        }
        var definition=await ActiveWithinAsync(db,a.CompanyId,subject.Target.Kind);
        var initial=subject.Status=="draft"?definition.Stages.Single(s=>s.Key==definition.Start):definition.Stages.FirstOrDefault(s=>s.Status==subject.Status)??throw new RuleViolation("流程中缺少单据当前业务状态，无法初始化。");
        if(create)
        {
            await db.EnsureDefaultFlowAsync(a.CompanyId,definition);await db.CreateFlowInstanceAsync(a,subject.Target,definition,initial.Key);
            instance=await db.FlowInstanceAsync(a.CompanyId,subject.Target);
        }
        instance??=new(){Stage=initial.Key,DefinitionId=definition.Id};instance=await SynchronizeFacts(db,a,subject,definition,instance,create);return(definition,instance);
    }
    static async Task<DocumentFlowInstance> SynchronizeFacts(IWorkspace db,Actor a,FlowSubject subject,DocumentFlowDefinition definition,DocumentFlowInstance instance,bool persist)
    {
        // Only real delivery facts can trigger this built-in observation; it never runs business actions.
        for(var i=0;i<definition.Stages.Count;i++)
        {
            var t=definition.Transitions.SingleOrDefault(t=>t.From==instance.Stage&&t.Action.StartsWith("observe_"));
            var observed=t?.Condition switch{"delivery_started"=>subject.Delivery is "partial" or "fulfilled" or "delivery_ended","delivery_ended"=>subject.Delivery=="delivery_ended","fully_corrected"=>subject.Corrected,_=>false};
            if(t is null || !observed)break;
            if(persist&&instance.Id!=Guid.Empty){await db.CompleteFlowActionAsync(a,subject.Target,instance,t,"按真实业务数量更新阶段。",false);instance=(await db.FlowInstanceAsync(a.CompanyId,subject.Target))!;}
            else instance=new(){Id=instance.Id,DefinitionId=instance.DefinitionId,Version=instance.Version+1,Stage=t.To};
        }
        return instance;
    }

    internal static async Task SynchronizeOrderWithinAsync(IWorkspace db,Actor a,Guid id)
    {
        var subject=await SubjectAsync(db,a,new("order",id));await ResolveWithinAsync(db,a,subject,true);
    }
    internal static async Task InitializeWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        var subject=await SubjectAsync(db,a,target);await ResolveWithinAsync(db,a,subject,true);
    }
    internal static async Task EnsureTerminalWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        var s=await SubjectAsync(db,a,target);var(d,i)=await ResolveWithinAsync(db,a,s,false);if(!d.Stages.Single(stage=>stage.Key==i.Stage).Terminal)throw new RuleViolation("请先完成本单据配置的审核阶段。");
    }
    internal static async Task EnsureEditableWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target)
    {
        var subject=await SubjectAsync(db,a,target);var (definition,instance)=await ResolveWithinAsync(db,a,subject,false);
        if(!definition.Stages.Single(s=>s.Key==instance.Stage).Editable)throw new RuleViolation("当前流程阶段不允许修改商业内容，请先办理退回。");
    }
    internal static async Task<FlowActionPlan> ValidateActionWithinAsync(IWorkspace db,Actor a,DocumentFlowTarget target,string action,string? transition=null,long? flowVersion=null,Guid? definitionId=null)
    {
        var subject=await SubjectAsync(db,a,target);var (definition,instance)=await ResolveWithinAsync(db,a,subject,true);
        if(flowVersion.HasValue && flowVersion!=instance.Version || definitionId.HasValue && definitionId!=definition.Id)throw new RuleViolation("单据流程已变化，请重新核对。","flow_conflict");
        var roles=await db.FlowActorRolesAsync(a);var candidates=new List<DocumentFlowTransition>();
        foreach(var t in definition.Transitions.Where(t=>t.From==instance.Stage&&t.Action==action&&(transition is null||t.Key==transition)))
            if(await Allowed(db,a,subject,t,roles))candidates.Add(t);
        if(candidates.Count!=1)throw new RuleViolation(candidates.Count==0?"当前阶段、权限或条件不允许此操作。":"此操作有多个流转，请选择具体的办理操作。","flow_conflict");
        var selected=candidates[0];
        if(await ActionIssueAsync(db,a,subject,selected,definition.Stages.Single(s=>s.Key==selected.To)) is {} issue)throw new RuleViolation(issue,"state_conflict");
        return new(subject,definition,instance,selected);
    }
    internal static Task CompleteActionWithinAsync(IWorkspace db,Actor a,FlowActionPlan plan,string note="",bool touchDocument=false)=>db.CompleteFlowActionAsync(a,plan.Subject.Target,plan.Instance,plan.Transition,note,touchDocument);
    internal static async Task<Guid> AdvanceWithinAsync(IWorkspace db,Actor a,DocumentActionCommand command)
    {
        var subject=await SubjectAsync(db,a,new(command.Kind,command.Id));
        return await BusinessExecutor.Once(db,a,"flow.advance",command.Key,command,async()=>
        {
            if(command.Kind=="contract" && subject.OrderId is Guid order)await db.LockOrderAsync(a.CompanyId,order);
            BusinessExecutor.Version(subject.Version,command.Version);var plan=await ValidateActionWithinAsync(db,a,subject.Target,"advance",command.Transition,command.FlowVersion,command.DefinitionId);
            Rules.Required(command.Note,"办理说明",1000);await CompleteActionWithinAsync(db,a,plan,command.Note,true);return subject.Target.Id;
        });
    }
    // 可见性必须与执行端使用同一组权限，避免按钮出现后才被拒绝。
    internal static IReadOnlyList<string> ActionPermissions(string kind,string action,string status)
    {
        var permissions=new List<string>{action=="advance"?"document.flow.act":DocumentActionCatalog.Get(kind,action).Permission};
        if(kind!="shipment")permissions.Add(kind+".amount.read");
        if(kind=="order"&&action=="replace"&&status=="confirmed")permissions.Add("order.cancel");
        if(kind=="contract"&&(action is "sign" or "terminate"))permissions.Add("contract.attachment.read");
        return permissions;
    }
    static async Task<bool> Allowed(IWorkspace db,Actor a,FlowSubject s,DocumentFlowTransition t,IReadOnlySet<Guid> roles)
    {
        if(t.Action.StartsWith("observe_"))return false;
        if(s.Target.Kind=="shipment"&&t.Action=="return"&&(await db.ShipmentAsync(a.CompanyId,s.Target.Id))?.LoanId is not null)return false;
        if(t.RoleId is Guid role&&!roles.Contains(role))return false;
        foreach(var permission in ActionPermissions(s.Target.Kind,t.Action,s.Status))
            if(!s.Authorization.Can(a,permission))return false;
        if(t.Action!="advance" && !DocumentActionCatalog.Get(s.Target.Kind,t.Action).Before.Contains(s.Status))return false;
        if(t.Action=="review"&&(!s.NeedsReview||s.Reviewed))return false;
        if(s.Corrected && t.Action=="receive")return false;
        return t.Condition switch {
            "always"=>true,"amount_at_least"=>s.Amount.HasValue&&s.Amount>=t.Amount,"amount_below"=>s.Amount.HasValue&&s.Amount<t.Amount,
            "signed_contract" when s.ShipmentOrderIds is {} orders=>await ShipmentService.AllOrdersSigned(db,a.CompanyId,orders),
            "signed_contract"=>await db.HasEffectiveSignedContractAsync(a.CompanyId,s.OrderId??s.Target.Id),
            "delivery_complete"=>s.Delivery is "fulfilled" or "delivery_ended","received"=>s.Receipt=="received",_=>false};
    }
}
