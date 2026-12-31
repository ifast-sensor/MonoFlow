namespace MonoFlow.Domain;

public sealed class DocumentFlowStage
{
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Status { get; set; } = "draft";
    public string NextHint { get; set; } = "";
    public bool Editable { get; set; }
    public bool Terminal { get; set; }
    public bool Branch { get; set; }
}
public sealed class DocumentFlowTransition
{
    public string Key { get; set; } = "";
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Label { get; set; } = "";
    public string Action { get; set; } = "advance";
    public Guid? RoleId { get; set; }
    public string Condition { get; set; } = "always";
    public decimal? Amount { get; set; }
}
public sealed class DocumentFlowDefinition
{
    public Guid Id { get; set; }
    public string Kind { get; set; } = "quotation";
    public long Revision { get; set; }
    public long Version { get; set; }
    public string State { get; set; } = "draft";
    public string Start { get; set; } = "draft";
    public bool Active { get; set; }
    public List<DocumentFlowStage> Stages { get; set; } = [];
    public List<DocumentFlowTransition> Transitions { get; set; } = [];
    public void Validate()=>Validate(true);
    public void ValidateDraft()=>Validate(false);
    void Validate(bool publish)
    {
        _ = Default(Kind);
        if (Revision < 0 || Version < 0 || Stages is null || Transitions is null || Stages.Count is < 2 or > 30 || Transitions.Count > 100 || publish && Transitions.Count < 1
            || Stages.Any(s => s is null) || Transitions.Any(t => t is null)) throw new RuleViolation("请配置 2～30 个阶段和 1～100 条流转。");
        if(Stages.Select(s=>s.Key).Distinct().Count()!=Stages.Count || Transitions.Select(t=>t.Key).Distinct().Count()!=Transitions.Count || !Stages.Any(s=>s.Key==Start)) throw new RuleViolation("阶段和流转编号须唯一，起始阶段必须存在。");
        foreach(var stage in Stages)
        {
            if(!System.Text.RegularExpressions.Regex.IsMatch(stage.Key,"^[a-zA-Z][a-zA-Z0-9_-]{0,39}$")) throw new RuleViolation("阶段编号须为字母开头的短标识。");
            Rules.Required(stage.Label,"阶段名称",40);Rules.Length(stage.NextHint,160);
            if(!DocumentActionCatalog.Statuses(Kind).Contains(stage.Status)) throw new RuleViolation("阶段绑定的业务状态无效。");
            if(stage.Editable && stage.Status!="draft") throw new RuleViolation("只有草稿业务状态的阶段可以编辑商业内容。");
        }
        if(Stages.Single(s=>s.Key==Start).Status!="draft" || Stages.Single(s=>s.Key==Start).Branch) throw new RuleViolation("新单据的起始阶段必须是主线草稿阶段。");
        foreach(var transition in Transitions)
        {
            Rules.Required(transition.Key,"流转编号",80);Rules.Required(transition.Label,"操作名称",40);
            if(!publish)continue;
            var from=Stages.SingleOrDefault(s=>s.Key==transition.From);var to=Stages.SingleOrDefault(s=>s.Key==transition.To);
            if(from is null || to is null) throw new RuleViolation("流转的起始和目标阶段必须存在。");
            if(transition.Action=="advance")
            {
                if(from.Key==to.Key || from.Status!=to.Status || transition.RoleId is null || from.Terminal) throw new RuleViolation("审核流转须指定办理角色，不能改变业务状态或从结束阶段继续办理。");
            }
            else
            {
                var action=DocumentActionCatalog.Get(Kind,transition.Action);
                if(!action.Before.Contains(from.Status) || (action.After!="same" && action.After!=to.Status) || (action.After=="same" && from.Status!=to.Status)) throw new RuleViolation("流转绑定的业务动作与前后业务状态不一致。");
                if(transition.Action=="revise"&&transition.To!=Start)throw new RuleViolation("新建修订版须进入新单据的起始阶段。");
            }
            if(transition.Condition is not("always" or "amount_at_least" or "amount_below" or "signed_contract" or "delivery_complete" or "received" or "delivery_started" or "delivery_ended" or "fully_corrected")) throw new RuleViolation("流转条件无效。");
            if(transition.Condition.StartsWith("amount_")&&Kind=="shipment")throw new RuleViolation("发货单流程不支持金额条件。");
            if(transition.Condition.StartsWith("amount_") && (transition.Amount is null || transition.Amount<0)) throw new RuleViolation("金额条件须填写非负金额。");
            if(transition.Condition is "delivery_complete" or "received" or "delivery_started" or "delivery_ended" && Kind!="order") throw new RuleViolation("交付条件仅适用于销售订单。");
            if(transition.Condition=="fully_corrected"&&Kind!="shipment")throw new RuleViolation("全部冲正条件仅适用于发货单。");
            if(transition.Action.StartsWith("observe_")&&(transition.RoleId.HasValue||transition.From==transition.To||transition.Condition!=(transition.Action switch{"observe_delivery"=>"delivery_started","observe_end"=>"delivery_ended","observe_correction"=>"fully_corrected",_=>""})))throw new RuleViolation("事实观察阶段须绑定对应的真实业务条件，不能手动办理。");
            if(transition.Condition=="signed_contract" && Kind is not("order" or "shipment")) throw new RuleViolation("签署合同条件仅适用于订单和发货单。");
        }
        if(!publish)return;
        foreach(var stage in Stages)
        {
            var seen=new HashSet<string>();var cursor=stage.Key;
            while(true){if(!seen.Add(cursor))throw new RuleViolation("事实观察流转不能形成循环。");var next=Transitions.Where(t=>t.From==cursor&&t.Action.StartsWith("observe_")).ToArray();if(next.Length>1)throw new RuleViolation("每个阶段最多绑定一个自动事实观察流转。");if(next.Length==0)break;cursor=next[0].To;}
        }
        var reached=new HashSet<string>{Start};
        for(var i=0;i<Stages.Count;i++)foreach(var t in Transitions.Where(t=>reached.Contains(t.From)))reached.Add(t.To);
        if(Stages.Any(s=>!reached.Contains(s.Key)) || !Stages.Any(s=>s.Terminal && reached.Contains(s.Key))) throw new RuleViolation("所有阶段须可从起始阶段到达，并至少有一个可到达的结束阶段。");
        var finish=Stages.Where(s=>s.Terminal).Select(s=>s.Key).ToHashSet();
        for(var i=0;i<Stages.Count;i++)foreach(var t in Transitions.Where(t=>finish.Contains(t.To)))finish.Add(t.From);
        if(Stages.Any(s=>!finish.Contains(s.Key))) throw new RuleViolation("每个阶段都须存在通往结束阶段的路径。");
    }
    // Translate only legacy default captions; custom stages and persisted business states stay intact.
    public string StageLabel(DocumentFlowStage stage)=>Kind=="shipment"?stage.Status switch{
        "draft" when stage.Label is "草稿" or "发货草稿"=>Shipment.StatusLabel("draft"),
        "cancelled" when stage.Label=="草稿已取消"=>Shipment.StatusLabel("cancelled"),_=>stage.Label}:stage.Label;
    public string ActionLabel(DocumentFlowTransition action)=>Kind=="shipment"&&action.Action=="cancel"&&action.Label=="取消发货草稿"?"取消发货单":action.Label;
    public static DocumentFlowDefinition Default(string kind)
    {
        var definition=new DocumentFlowDefinition {Kind=kind,State="published"};
        var stages=kind switch {
            "quotation"=>new[]{("draft","草稿",false),("issued","已发布",false),("accepted","客户已接受",false),("declined","客户已拒绝",true),("void","已作废",true)},
            "order"=>[("draft","草稿",false),("confirmed","已确认",false),("delivery","交付处理",false),("closed","已关闭",false),("cancelled","已取消",true)],
            "contract"=>[("draft","草稿",false),("approved","已批准",false),("signed","已签署",false),("archived","已归档",false),("cancelled","已取消",true),("terminated","已解除",true)],
            "shipment"=>[("draft","待发货",false),("posted","已发货",false),("received","已签收",false),("cancelled","已取消",true)],
            _=>throw new RuleViolation("不支持的单据流程。")};
        definition.Stages=stages.Select(s=>new DocumentFlowStage{Key=s.Item1,Label=s.Item2,Status=s.Item1=="delivery"?"confirmed":s.Item1,Editable=s.Item1=="draft",Branch=s.Item3,Terminal=s.Item1 is "accepted" or "declined" or "void" or "closed" or "cancelled" or "archived" or "terminated" or "received"}).ToList();
        if(kind=="order")definition.Stages.Add(new(){Key="delivery_ended",Label="剩余交付已终止",Status="confirmed",Branch=true});
        if(kind=="shipment")definition.Stages.Add(new(){Key="corrected",Label="已全部冲正",Status="posted",Branch=true,Terminal=true});
        foreach(var action in DocumentActionCatalog.For(kind).Where(a=>!a.Code.StartsWith("observe_")))foreach(var before in action.Before.Where(status=>definition.Stages.Any(s=>s.Key==status)))
        {
            var after=action.After=="same"?before:action.After;
            if(!definition.Stages.Any(s=>s.Status==after))continue;
            definition.Transitions.Add(new(){Key=action.Code+"_"+before,From=before,To=after,Action=action.Code,Label=action.Label});
        }
        if(kind=="order") { definition.Transitions.Add(new(){Key="observe_delivery",From="confirmed",To="delivery",Action="observe_delivery",Label="进入交付处理",Condition="delivery_started"});foreach(var action in DocumentActionCatalog.For(kind).Where(a=>a.Before.Contains("confirmed")&&!a.Code.StartsWith("observe_")))definition.Transitions.Add(new(){Key=action.Code+"_delivery",From="delivery",To=action.After=="same"?"delivery":action.After,Action=action.Code,Label=action.Label}); }
        if(kind=="order") {definition.Transitions.Add(new(){Key="observe_end",From="delivery",To="delivery_ended",Action="observe_end",Label="剩余交付已终止",Condition="delivery_ended"});foreach(var action in DocumentActionCatalog.For(kind).Where(a=>a.Before.Contains("confirmed")&&!a.Code.StartsWith("observe_")))definition.Transitions.Add(new(){Key=action.Code+"_delivery_ended",From="delivery_ended",To=action.After=="same"?"delivery_ended":action.After,Action=action.Code,Label=action.Label});}
        if(kind=="shipment")definition.Transitions.Add(new(){Key="observe_correction",From="posted",To="corrected",Action="observe_correction",Label="已全部冲正",Condition="fully_corrected"});
        return definition;
    }
}
public sealed record DocumentFlowTarget(string Kind,Guid Id,Guid? VersionId=null);
public sealed class DocumentFlowInstance
{
    public Guid Id{get;set;}public Guid DefinitionId{get;set;}public long Version{get;set;}public string Stage{get;set;}="";
}
public sealed record DocumentFlowEvent(string From,string To,string Action,string Label,string Note,string Actor,DateTime At);
public sealed record DocumentFlowAvailableAction(string Key,string Code,string Label,string From,string To,string FromLabel,string ToLabel,string Effect,IReadOnlyList<string> RequiredFields){public Guid DefinitionId{get;init;}public long FlowVersion{get;init;}public bool Suggested{get;init;}};
public sealed record DocumentFlowBlockedAction(string Key,string Code,string Reason);
public sealed record DocumentFlowView(DocumentFlowTarget Target,DocumentFlowDefinition Definition,DocumentFlowInstance Instance,IReadOnlyList<DocumentFlowEvent> Events,IReadOnlyList<DocumentFlowAvailableAction> Actions)
{
    public IReadOnlyList<DocumentFlowBlockedAction> BlockedActions{get;init;}=[];
}
public sealed record DocumentActionCommand(string Kind,Guid Id,long Version,Guid Key,string Transition,string Note="",DateOnly? Date=null,Guid? FileId=null)
{
    public long? FlowVersion{get;init;}public Guid? DefinitionId{get;init;}public bool Checked{get;init;}public Dictionary<Guid,decimal> Quantities{get;init;}=[];
}
public sealed record DocumentActionPreview(string Kind,Guid Id,string Number,long Version,string Action,string Before,string After,string Note,DateOnly? Date,Guid? FileId,long? OrderVersion,string Effect)
{
    public string Title{get;init;}="";public string CustomerName{get;init;}="";
    public long? LoanVersion{get;init;}
    public Guid? OrderId{get;init;}
    public Guid? LoanId{get;init;}
    public string ActionLabel{get;init;}="";public string Transition{get;init;}="";public Guid DefinitionId{get;init;}public long FlowVersion{get;init;}public string FromStage{get;init;}="";public string ToStage{get;init;}="";
    public IReadOnlyList<DocumentActionLine> Quantities{get;init;}=[];public string EvidenceName{get;init;}="";public string EvidenceHash{get;init;}="";
}
public sealed record DocumentActionQuantity(Guid Id,string Code,string Name,string Unit,decimal Available){public string SpecificationJson{get;init;}="{}";}
public sealed record DocumentActionMaterials(IReadOnlyList<DocumentAttachment> Files,IReadOnlyList<DocumentActionQuantity> Lines);

public sealed record DocumentActionLine(string Code,string Name,string Unit,decimal Quantity){public string SpecificationJson{get;init;}="{}";}
