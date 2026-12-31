using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;

namespace MonoFlow.Web;

public static class AgentProposalPresentation
{
 internal static AgentProposal DisplayStep(AgentOperationsPlan plan,AgentOperationStep step,string pendingNumber)
 {
  var created=plan.Steps.Where(s=>s.Proposal.Operation is "create" or "convert" or "archive_import").Select(s=>s.ResultId).ToHashSet();
  JsonNode? node;
  try{node=JsonNode.Parse(step.Proposal.PreviewJson);}catch(JsonException){return step.Proposal;}
  if(node is not JsonObject)return step.Proposal;
  bool Created(string key)=>node[key] is JsonValue value&&value.TryGetValue<Guid>(out var id)&&created.Contains(id);
  if(!created.Contains(step.ResultId)&&!Created("OrderId")&&!Created("Id"))return step.Proposal;
  var copy=JsonSerializer.Deserialize<AgentProposal>(JsonSerializer.Serialize(step.Proposal))!;
  if(node["Number"] is not null)node["Number"]=pendingNumber;
  if(node["OrderNumber"] is not null)node["OrderNumber"]=pendingNumber;
  copy.PreviewJson=node.ToJsonString();
  return copy;
 }
 public static string RenderContext(AgentProposal proposal)=>$"card:{proposal.Id}:{proposal.Hash}:{proposal.State}";
 public static bool CanReview(AgentProposal proposal)=>proposal.IsOpenForReview();
 public static bool IsChange(AgentProposal proposal)=>proposal.Operation is "rename" or "update" or "specifications" or "specification_delete" or "prices" or "parameters" or "share";
 public static string State(AgentProposal proposal,string completed="已完成")=>proposal.State switch{
  "confirmed"=>completed,"cancelled"=>"已取消","superseded"=>"已替换","pending" when !proposal.IsOpenForReview()=>"已过期",
  "pending"=>proposal.ApprovalReady?"待核对确认":"已准备，尚未提交",_=>"已失效"
 };
 public static string Action(AgentProposal p)=>p.Operation switch{
  "action" when p.Kind!="automation"=>ActionLabel(p),
  "invoice"=>p.Kind=="order"?"订单开票":"合同开票","receipt"=>p.Kind=="order"?"订单回款":"合同回款","archive_import"=>"历史合同归档","rename"=>"重命名文件","batch"=>"组合操作","records" when p.Kind=="deletion"=>"删除记录","copy"=>"复制单据","remove" when p.Kind=="knowledge"=>"移除知识资料","specifications"=>SpecificationTitle(p),"specification_delete"=>"删除销售 SKU","prices"=>"SKU 阶梯价变更","parameters"=>"技术参数变更",
  "comment"=>"保存单据备注","attachment_remove"=>"移除单据附件","attachment_replace"=>"替换凭证","attachment_cleanup"=>"清理旧凭证文件","attachment_receipt"=>"标记签收凭证","delivery"=>"更新订单交付资料",
  "share"=>"协作与交接","attachment"=>"关联文档原件","body_output"=>"选用合同正文","convert"=>"转为订单",
  "advance_release"=>"批准销售先行发货", "overage_release"=>"批准订单超发", "order_link"=>"关联已有发货到订单",
  "update" when IsCorrectionPreview(p)=> "纠正录入",
  "update" when p.Kind=="order"&&IsOrderAdjustment(p)=>"调整订单资料",
  "create"=>p.Kind switch{"product_brand"=>"新增厂商／品牌","signing_party"=>"新增签约主体","customer"=>"新增客户","product"=>"新增产品","category"=>"新建分类","parameter"=>"新增参数定义","quotation"=>"新增报价草稿","order"=>"新增订单草稿","contract"=>"新增合同草稿","shipment"=>"新建发货单",_=>Kind(p.Kind)},
  "update"=>p.Kind switch{"quotation"=>"修改报价草稿","order"=>"修改直接订单草稿","contract"=>"修改合同草稿","shipment"=>"修改待发货单","customer"=>"客户资料变更","category"=>"修改分类","product"=>"型号资料变更","product_brand"=>"厂商／品牌变更","signing_party"=>"签约主体变更","parameter"=>"参数定义变更",_=>Kind(p.Kind)},
  _=>Kind(p.Kind)
 };
 static string ActionLabel(AgentProposal proposal)
 {
  try{using var doc=JsonDocument.Parse(proposal.PreviewJson);if(doc.RootElement.ValueKind==JsonValueKind.Object&&doc.RootElement.TryGetProperty("ActionLabel",out var label)&&label.ValueKind==JsonValueKind.String&&label.GetString() is {Length:>0} text)return text;}
  catch(JsonException){}
  return Kind(proposal.Kind);
 }
 internal static string SpecificationTitle(IReadOnlyList<AgentChangePresentation.Group> groups)
 {
  if(!groups.Any(g=>g.Action=="新增"))return "销售规格变更";
  return groups.All(g=>g.Action=="新增")?"新增销售规格":"新增及变更销售规格";
 }
 static string SpecificationTitle(AgentProposal proposal)
 {
  try
  {
   using var json=JsonDocument.Parse(proposal.PreviewJson);
   var root=json.RootElement;
   if(root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("Before",out var before)&&root.TryGetProperty("After",out var after))
    return SpecificationTitle(AgentChangePresentation.Groups(before,after,"",key=>key,value=>value.ToString()));
  }
  catch(JsonException){ /* Older receipts can lack the full preview. */ }
  return "销售规格变更";
 }
 static bool IsCorrectionPreview(AgentProposal proposal)
 {
  try{return MonoFlow.Application.AgentService.IsDocumentCorrection(proposal);}
  catch(JsonException){return false;}
 }
 static bool IsOrderAdjustment(AgentProposal p)
 {
  try{using var json=System.Text.Json.JsonDocument.Parse(p.PreviewJson);return json.RootElement.ValueKind==System.Text.Json.JsonValueKind.Object&&json.RootElement.TryGetProperty("AdjustmentReason",out var reason)&&reason.ValueKind==System.Text.Json.JsonValueKind.String;}
  catch(System.Text.Json.JsonException){return false;}
 }
 public static string Kind(string kind)=>kind switch{"file"=>"文件","excel"=>"Excel 修改","word"=>"Word 修改","pdf"=>"PDF 修改","loan"=>"租借台账","artifact"=>"小易产物草稿","customer_activity"=>"沟通记录","workitem"=>"商务待办","delivery"=>"交付事项","template"=>"打印模板","automation"=>"自动化任务","product_alias"=>"产品别名","quotation"=>"报价","order"=>"订单","contract"=>"合同","shipment"=>"发货","customer"=>"客户","product"=>"产品","product_brand"=>"厂商／品牌","category"=>"分类","parameter"=>"参数定义","signing_party"=>"签约主体","knowledge"=>"资料",_=>"操作"};
}
