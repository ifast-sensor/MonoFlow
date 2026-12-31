using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 public async Task RecordCommercialCopyAsync(Actor a,string kind,Guid target,Guid source,long version)
 {
  await Execute("INSERT INTO commercial_copy_sources(company_id,kind,target_id,source_id,quotation_id,source_quotation_id,order_id,source_order_id,source_version,created_by) VALUES(@CompanyId,@kind,@target,@source,@quotation,@sourceQuotation,@order,@sourceOrder,@version,@actor)",new{a.CompanyId,kind,target,source,quotation=kind=="quotation"?(Guid?)target:null,sourceQuotation=kind=="quotation"?(Guid?)source:null,order=kind=="order"?(Guid?)target:null,sourceOrder=kind=="order"?(Guid?)source:null,version,actor=a.Id});
  await Audit(a,kind+".copy",target,System.Text.Json.JsonSerializer.Serialize(new{sourceId=source,sourceVersion=version,targetId=target}));
 }
}
