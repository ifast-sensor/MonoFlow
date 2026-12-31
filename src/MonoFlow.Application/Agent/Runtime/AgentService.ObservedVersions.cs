using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // 使用授权查询时读到的版本，不能临时读取新版本绕过并发冲突。
 static long ObservedVersion(AgentGuard guard,string kind,Guid id)
 {
  var version=kind switch{
   "quotation" or "order"=>guard.CommercialEdits.GetValueOrDefault(kind+"/"+id),
   "contract"=>guard.ContractEdits.GetValueOrDefault(id),
   "shipment"=>guard.ShipmentEdits.GetValueOrDefault(id),
   "loan"=>guard.LoanEdits.GetValueOrDefault(id),
   _=>guard.MasterEdits.GetValueOrDefault(kind+"/"+id)
  };
  if(version<1)throw new RuleViolation("请先读取目标的当前详情，再准备修改。","state_conflict");
  return version;
 }
 static string SpecificationKey(Guid product,Guid specification)=>$"specification/{product}/{specification}";
 // 同一产品版本累积各页 SKU；产品已变更时，清除旧规格版本，要求重新读取。
 static void RememberSpecifications(AgentGuard guard,Guid product,long productVersion,IEnumerable<ProductSpecification> specifications)
 {
  if(guard.MasterEdits.GetValueOrDefault("product/"+product)>productVersion)return;
  var prefix=$"specification/{product}/";var replace=guard.MasterEdits.GetValueOrDefault("product/"+product)!=productVersion;
  foreach(var key in guard.MasterEdits.Keys.Where(k=>replace&&k.StartsWith(prefix,StringComparison.Ordinal)).ToArray())guard.MasterEdits.Remove(key);
  guard.Products.Add(product);guard.MasterEdits["product/"+product]=productVersion;
  foreach(var s in specifications)guard.MasterEdits[SpecificationKey(product,s.Id)]=Math.Max(guard.MasterEdits.GetValueOrDefault(SpecificationKey(product,s.Id)),s.Version);
 }
 static long ObservedSpecificationVersion(AgentGuard guard,Guid product,Guid specification)
 {
  var version=guard.MasterEdits.GetValueOrDefault(SpecificationKey(product,specification));
  if(version<1)throw new RuleViolation("请先读取该型号的规格详情，再选择或修改规格。","state_conflict");
  return version;
 }
}
