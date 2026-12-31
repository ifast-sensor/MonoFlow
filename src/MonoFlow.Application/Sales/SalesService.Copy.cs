using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed record CopyCommercial(string Kind,Guid Id,long Version,Guid Key);
public sealed partial class SalesService
{
 public Task<Guid> CopyAsync(CopyCommercial cmd)=>Write((db,a)=>CopyWithinAsync(db,a,cmd));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> CopyWithinAsync(IWorkspace db,Actor a,CopyCommercial cmd)
 {
  if(cmd.Kind is not("quotation" or "order"))throw new RuleViolation("复制来源类型无效。");var source=await Load(db,a,cmd.Id,cmd.Kind=="order");ResourceAuthorization.For(cmd.Kind,source.Access).Require(a,cmd.Kind+".amount.read");
  return await BusinessExecutor.Once(db,a,cmd.Kind+".copy",cmd.Key,cmd,async()=>{BusinessExecutor.Version(source.Version,cmd.Version);var draft=Draft(source,cmd.Kind);draft.Id=Guid.NewGuid();draft.Version=0;draft.Date=BusinessDate.Today;draft.Lines.ForEach(l=>l.Id=Guid.NewGuid());if(draft is QuoteDraft quotation){quotation.ValidUntil=BusinessDate.Today.AddDays(30);var result=await SaveQuoteWithinAsync(db,a,quotation,cmd.Key);await db.RecordCommercialCopyAsync(a,cmd.Kind,result,source.Id,source.Version);return result;}var order=(OrderDraft)draft;order.CustomerPoDate=null;var orderResult=await SaveOrderWithinAsync(db,a,order,cmd.Key);await db.RecordCommercialCopyAsync(a,cmd.Kind,orderResult,source.Id,source.Version);return orderResult;});
 }
}

public partial interface IWorkspace{Task RecordCommercialCopyAsync(Actor a,string kind,Guid target,Guid source,long version);}
