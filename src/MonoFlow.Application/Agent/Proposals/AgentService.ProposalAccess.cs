using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 // 确认入口复用工具目录的操作授权，不维护第二套角色权限表。
 // 回款确认同时核对当前合同范围。保存时再次校验权限、版本和业务条件。
 internal static string ProposalPreparationTool(string kind,string operation)=>(kind,operation) switch{
  ("operations",_)=>"prepare_operations",
  (_,"share")=>"prepare_sharing",(_,"comment")=>"prepare_document_comment",
  (_,"attachment")=>"prepare_file_attachment",(_,"action") when kind is "order" or "quotation" or "contract" or "shipment"=>"prepare_business_action",
  (_,"attachment_remove" or "attachment_replace" or "attachment_cleanup" or "attachment_receipt")=>"prepare_attachment_action",
  (_,"copy")=>"prepare_copy_document",
  ("product","prices")=>"prepare_sku_prices",("product","specifications")=>"prepare_product_specifications",
  ("product","specification_delete")=>"prepare_sku_delete",("product","parameters")=>"prepare_product_parameters",
  ("product","image")=>"prepare_product_image",
  ("category",_)=>"prepare_product_category",("parameter",_)=>"prepare_parameter_definition",
  ("product_brand",_)=>"prepare_product_brand",("signing_party",_)=>"prepare_signing_party",
  ("product_alias","submit")=>"prepare_product_alias_submission",
  ("product_alias","approve" or "reject")=>"prepare_product_alias_review",("product_alias","disable")=>"prepare_product_alias_disable",
  ("customer_activity",_)=>"prepare_customer_activity",("deletion",_)=>"prepare_record_deletion",
  ("file","rename")=>"prepare_file_rename",("template",_)=>"prepare_template_action",
  ("knowledge","artifact_import")=>"prepare_artifact_knowledge",
  ("knowledge","link" or "unlink")=>"prepare_product_document_link",
  ("knowledge","visibility" or "publish" or "withdraw")=>"prepare_knowledge_access",
  ("knowledge","import" or "compose")=>"prepare_product_document",
  ("knowledge","scope")=>"prepare_knowledge_scope",("knowledge","version")=>"prepare_knowledge_version",
  ("knowledge","correction_save" or "correction_submit")=>"prepare_knowledge_correction",
  ("knowledge",_)=>"prepare_knowledge_action",
  ("automation","action")=>"prepare_automation_action",("automation",_)=>"prepare_automation_task",
  ("workitem",_)=>"prepare_work_item",("delivery",_)=>"prepare_delivery_action",
  ("order" or "contract","receipt" or "invoice")=>"prepare_"+operation,
  ("order","delivery")=>"prepare_order_delivery",("order","service_complete")=>"prepare_service_completion",
  ("order","service_reverse")=>"prepare_service_reversal",("quotation","convert")=>"prepare_quotation_conversion",
  ("contract","body_output")=>"prepare_contract_body_output",("contract","archive_import")=>"prepare_contract_archive",
  ("shipment","advance_release" or "overage_release" or "order_link")=>"prepare_shipment_follow_up",
  ("loan","return")=>"prepare_loan_return",("loan","close")=>"prepare_loan_close",
  (_,"create")=>"prepare_"+kind,(_,"update")=>"prepare_"+kind+"_update",
  _=>""
 };
 static HashSet<string> PreparationTools(Actor actor)=>CachedTools(actor,stateActions:true,artifacts:true).Select(t=>t.Name).ToHashSet(StringComparer.Ordinal);
 internal static bool CanPrepareProposal(Actor actor,AgentProposal p,HashSet<string>? tools=null)
 {
  tools??=PreparationTools(actor);
  if(p.Kind=="operations")return JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!.Steps.All(step=>CanPrepareProposal(actor,step.Proposal,tools));
  if(!tools.Contains(ProposalPreparationTool(p.Kind,p.Operation)))return false;
  if(p.Kind=="order"&&p.Operation is "invoice" or "receipt")
   return SettlementTarget.Permissions(p.Operation=="invoice"?InvoiceInput(p).Operation:ReceiptInput(p).Operation,p.Operation).All(actor.Has);
  if(p.Kind=="contract"&&p.Operation=="invoice")return ContractInvoiceService.Permissions(InvoiceInput(p).Operation).All(actor.Has);
  if(p.Kind=="contract"&&p.Operation=="receipt")return actor.Has("contract.view")&&ContractReceiptService.Permissions(ReceiptInput(p).Operation,false).All(actor.Has);
  if(IsDocumentCorrection(p))return actor.Has(DocumentCorrectionService.Permission(p.Kind));
  if(p.Operation=="update"&&p.Kind is "order" or "contract" or "shipment" or "loan")return actor.Has(p.Kind+".write");
  return true;
 }

 // 只影响当前查看人的确认入口。组合中新建的合同尚未入库，按提案中的负责人核对。
 static async Task<bool> CanConfirmProposalAsync(IWorkspace db,Actor actor,AgentProposal proposal)
 {
  var tools=PreparationTools(actor);
  var contracts=new Dictionary<Guid,ResourceAccess>();
  async Task<bool> Allowed(AgentProposal p)
  {
   if(!CanPrepareProposal(actor,p,tools))return false;
   if(p.Kind=="order"&&p.Operation is "invoice" or "receipt"){
    var i=p.Operation=="invoice"?InvoiceInput(p):null;
    var r=p.Operation=="receipt"?ReceiptInput(p):null;
    var (id,op,file)=(i?.OrderId??r?.OrderId,i?.Operation??r!.Operation,i?.AttachmentId??r?.AttachmentId);
    if(id is not Guid order||await db.OrderAsync(actor.CompanyId,order,false) is not {} d)return false;
    var auth=ResourceAuthorization.For("order",d.Access);
    return auth.Can(actor,SettlementTarget.Permissions(op,p.Operation))&&(!file.HasValue||auth.Can(actor,"order.attachment.read"));
   }
   if(p.Kind!="contract")return true;
   if(p.Operation=="archive_import"){
    var input=JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!.Contract;
    var access=DocumentOwners.Access(actor,input.OwnerId);
    contracts[input.Id]=access;
    var auth=ResourceAuthorization.For("contract",access);
    return auth.Can(actor,ContractService.ArchivePermissions)&&(!input.OpeningReceived.HasValue||auth.Can(actor,ContractReceiptService.Permissions("opening",true)));
   }
   if(p.Operation=="create"){
    var draft=JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!;
    contracts[draft.Id]=DocumentOwners.Access(actor,draft.OwnerId);
    return true;
   }
   if(p.Operation=="action"){
    var action=JsonSerializer.Deserialize<AgentActionPreview>(p.PreviewJson)!;
    return action.Action!="archive"||await CanAccess(action.Id,["contract.archive","contract.amount.read"]);
   }
   if(p.Operation=="invoice"){
    var invoice=InvoiceInput(p);
    return await CanAccess(invoice.ContractId,ContractInvoiceService.Permissions(invoice.Operation))&&
     (!invoice.AttachmentId.HasValue||await CanAccess(invoice.ContractId,["contract.attachment.read"]));
   }
   if(p.Operation!="receipt")return true;
   var receipt=ReceiptInput(p);
   var archived=receipt.Operation=="reverse"&&(await db.ContractBalanceAsync(actor.CompanyId,receipt.ContractId))?.Archived==true;
   return await CanAccess(receipt.ContractId,ContractReceiptService.Permissions(receipt.Operation,archived));
  }
  async Task<bool> CanAccess(Guid id,string[] permissions)
  {
   if(!contracts.TryGetValue(id,out var access)){
    if(await db.ContractAsync(actor.CompanyId,id,amounts:false) is not {} c)return false;
    access=c.Access;
    contracts[id]=access;
   }
   return ResourceAuthorization.For("contract",access).Can(actor,permissions);
  }
  if(proposal.Kind!="operations")return await Allowed(proposal);
  foreach(var step in JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps)
   if(!await Allowed(step.Proposal))return false;
  return true;
 }
}
