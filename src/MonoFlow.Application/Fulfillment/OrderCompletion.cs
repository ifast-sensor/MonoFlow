using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record OrderEndCommand(Guid Id,long Version,Guid Key,string Reason,bool CompletionChecked=false){public string? FlowTransition{get;init;}}
public sealed class OrderEndChecks
{
    public int DraftShipments{get;set;}
    public bool HasEffectiveSupplement{get;set;}
    public int UnreceivedShipments{get;set;}
    public int ActiveContracts{get;set;}
    public int PendingContracts{get;set;}
    public int OpenWorkItems{get;set;}
    public bool HasSettlementRecords{get;set;}
    public bool HasSignedContract{get;set;}
    public IReadOnlyList<string> Blockers(SalesDocument order,string action)
    {
        var errors=new List<string>();
        if(action=="cancel")
        {
            if(order.Status is not ("draft" or "confirmed"))errors.Add("仅草稿或已确认订单可以取消。");
            if(HasEffectiveSupplement||order.Lines.Any(l=>l.FulfilledQuantity>0))errors.Add("已有有效发货或服务完成记录，不能取消订单；部分履约的终止须另行办理。");
            if(HasSettlementRecords)errors.Add("订单已有回款或开票记录，请先核对并冲销有效记录。");
            if(HasSignedContract)errors.Add("存在已签署合同（含历史版本），不能直接取消订单。");
            else if(ActiveContracts>0)errors.Add("请先由有权限的人员取消未签署合同，再取消订单。");
        }
        else if(action=="close")
        {
            if(order.Status!="confirmed")errors.Add("仅已确认订单可以关闭。");
            if(order.Lines.Count==0||order.Lines.Any(l=>l.RemainingQuantity!=0))errors.Add("订单尚有未交付实物或未完成服务，不能关闭；部分履约的终止须另行办理。");
            if(UnreceivedShipments>0)errors.Add("存在有有效数量但尚未签收的发货单，请完成签收。");
            if(PendingContracts>0)errors.Add("存在待处理合同版本，请完成合同签署或办理未签合同取消。");
        }
        else throw new RuleViolation("未知订单操作。");
        if(OpenWorkItems>0)errors.Add("订单或关联合同仍有未完成商务待办，请由执行人完成或由管理人员取消。");
        if(DraftShipments>0)errors.Add("存在待发货单，请分别处理或取消后重试。");
        return errors;
    }
}
public partial interface IWorkspace
{
    Task<OrderEndChecks> OrderEndChecksAsync(Guid company,Guid order);
    Task EndOrderAsync(Actor actor,SalesDocument order,OrderEndCommand command,string status);
    Task CancelContractAsync(Actor actor,Contract contract,string reason);
}
public sealed partial class SalesService
{
    public Task<IReadOnlyList<string>> OrderEndBlockersAsync(Guid id,string action)=>Read(async(db,a)=>
    {
        if(action is not ("cancel" or "close"))throw new RuleViolation("未知订单操作。");
        var o=await Load(db,a,id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order."+action,"order.amount.read");
        return (await db.OrderEndChecksAsync(a.CompanyId,id)).Blockers(o,action);
    });
    public Task<Guid> EndOrderAsync(OrderEndCommand cmd,string action)=>Write((db,a)=>EndOrderWithinAsync(db,a,cmd,action));
    internal static async Task<Guid> EndOrderWithinAsync(IWorkspace db,Actor a,OrderEndCommand cmd,string action)
    {
        if(action is not ("cancel" or "close"))throw new RuleViolation("未知订单操作。");
        await db.LockOrderAsync(a.CompanyId,cmd.Id);var o=await Load(db,a,cmd.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order."+action,"order.amount.read");
        return await Once(db,a,"order."+action,cmd.Key,cmd,async()=>
        {
            Version(o,cmd.Version);var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),action,cmd.FlowTransition);var reason=Rules.Required(cmd.Reason,action=="cancel"?"取消原因":"关闭说明",1000);
            var blockers=(await db.OrderEndChecksAsync(a.CompanyId,o.Id)).Blockers(o,action);
            if(blockers.Count>0)throw new RuleViolation(string.Join(" ",blockers));
            if(action=="close"&&!cmd.CompletionChecked)throw new RuleViolation("请确认已核对收款、验收与线下待办，没有未结事项。");
            await db.EndOrderAsync(a,o,cmd with{Reason=reason},action=="cancel"?"cancelled":"closed");await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,reason);return o.Id;
        });
    }
}
