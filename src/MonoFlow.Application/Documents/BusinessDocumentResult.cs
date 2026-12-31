using MonoFlow.Domain;
namespace MonoFlow.Application;

// Read back the committed document under the executing user's current access. Both Agent entry points use this.
internal sealed record BusinessDocumentResult(Guid Id,string Number,long Version,object? BusinessState,IReadOnlyList<object> Lines)
{
    internal static async Task<BusinessDocumentResult> ReadAsync(IWorkspace db,Actor actor,string kind,Guid id,IReadOnlyList<Actor>? audience=null)
    {
        var target=new DocumentFlowTarget(kind,id);
        var subject=await DocumentFlowService.SubjectAsync(db,actor,target);
        var state=await DocumentFlowService.BusinessStateWithinAsync(db,actor,subject);
        IReadOnlyList<object> lines=[];
        if(kind is "quotation" or "order")
        {
            lines=subject.SalesLines.Select(line=>(object)new{id=line.Id,productId=line.ProductId,specificationId=LineSpecification.Read(line.SpecificationJson).SpecificationId,quantity=line.Quantity}).ToArray();
        }
        // 组合预演与单据详情共用可见范围，状态动作按执行人计算。
        var visible=audience is null||subject.Authorization.CanAll(audience,kind=="shipment"?"shipment.view":kind+".amount.read");
        return new(id,subject.Number,subject.Version,visible?state.State:null,lines);
    }
}
