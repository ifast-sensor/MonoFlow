using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class SalesService
{
    public Task<Guid> SaveDirectOrderAsync(OrderDraft input,Guid key)=>Write((db,a)=>SaveOrderWithinAsync(db,a,input,key));
    public Task<Guid> SaveOrderDraftAsync(OrderDraft input,Guid key)=>Write((db,a)=>SaveOrderWithinAsync(db,a,input,key));
    internal static async Task<Guid> SaveOrderWithinAsync(IWorkspace db,Actor a,OrderDraft input,Guid key)
    {
        var old=await db.OrderAsync(a.CompanyId,input.Id);var access=old?.Access??DocumentOwners.Access(a,input.OwnerId);
        if(old is null)input.OwnerId=(await DocumentOwners.ResolveAsync(db,a,input.OwnerId)).Id;
        else{DocumentOwners.EnsureUnchanged(input.OwnerId,old.OwnerId);input.OwnerId??=old.OwnerId;}
        ResourceAuthorization.For("order",access).Require(a,"order.view","order.write","order.amount.read");
        return await Once(db,a,"order.save",key,input,async()=>
        {
            if(old?.Status=="confirmed")
            {
                await db.LockOrderAsync(a.CompanyId,old.Id);
                old=await Load(db,a,old.Id,true);
                var adjusted=await ValidateOrderAdjustment(db,a,old,input);
                var impact=await OrderAdjustmentImpact(db,a,old,input,adjusted,saving:true);
                await db.CaptureOrderSnapshotAsync(a,old,"existing");
                var contact=await DocumentContactService.Resolve(db,a,old.CustomerId,input.Contact,old.BusinessContact);
                await db.SaveOrderAdjustmentAsync(a,old,input,contact,adjusted,impact.Shipments);return old.Id;
            }
            if(old is not null&&old.Status=="draft")await DocumentFlowService.EnsureEditableWithinAsync(db,a,new("order",old.Id));
            ValidateCommercialDraft(input,old,"order");
            if(old is not null&&OnlyContact(input,old))
            {
                var contact=await DocumentContactService.Resolve(db,a,old.CustomerId,input.Contact,old.BusinessContact);
                await db.SaveBusinessContactAsync("orders",a.CompanyId,old.Id,contact);
                await db.TouchOrderContactAsync(a,old);return old.Id;
            }
            var (customer,lines,totals,review)=await BuildCommercial(db,a,input,old,access,"order");
            await db.SaveDirectOrderAsync(a,input,customer,lines,totals,review,old);await DocumentFlowService.InitializeWithinAsync(db,a,new("order",input.Id));await db.SaveBillingAsync("orders",a.CompanyId,input.Id,BillingSnapshot.Resolve(customer,input.Billing,old?.Billing),input.CustomerPoDate);return input.Id;
        });
    }
    public Task<Guid> ReviewOrderAsync(SalesAction cmd)=>Write((db,a)=>ReviewOrderWithinAsync(db,a,cmd));
    internal static async Task<Guid> ReviewOrderWithinAsync(IWorkspace db,Actor a,SalesAction cmd)
    {
        var o=await Load(db,a,cmd.Id,true);ResourceAuthorization.For("order",o.Access).Require(a,"order.discount.approve","order.amount.read");
        return await Once(db,a,"order.review",cmd.Key,cmd,async()=>
        {
            Version(o,cmd.Version);State(o,"draft");var flow=await DocumentFlowService.ValidateActionWithinAsync(db,a,new("order",o.Id),"review",cmd.FlowTransition);
            if(!o.NeedsReview)throw new RuleViolation("当前订单无需优惠复核。");
            var note=Rules.Required(cmd.Note,"复核说明",1000);
            await db.ReviewOrderAsync(a,o,note);await DocumentFlowService.CompleteActionWithinAsync(db,a,flow,note);return o.Id;
        });
    }
}
