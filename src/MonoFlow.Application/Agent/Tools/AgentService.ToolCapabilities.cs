using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // One descriptor is shared by model registration and group audience filtering.
 static AgentTool ToolCapabilities(AgentTool t)
 {
  string[] read=[];string[] any=[];string[] owner=[];var internalOnly=false;
  switch(t.Name){
   case "save_memory":case "update_memory":case "forget_memory":return t with{Effect=AgentToolEffect.AuxiliaryWrite};
   case "inspect_excel":case "inspect_word":case "inspect_pdf":return t with{Effect=AgentToolEffect.Read,InternalAudience=true};
   case "prepare_file_rename":internalOnly=true;break;
   case "optimize_image":case "edit_excel":case "edit_word":case "edit_pdf":return t with{Effect=AgentToolEffect.AuxiliaryWrite,InternalAudience=true};
   case "get_system_status":case "get_storage_usage":case "get_backup_status":
   case "list_inbox":return t with{Effect=AgentToolEffect.Read,InternalAudience=true};
   case "read_document_attachment":return t with{Effect=AgentToolEffect.Read};
   case "prepare_template_action":read=["template.manage"];break;
   case "prepare_automation_task":case "prepare_automation_action":internalOnly=true;break;
   case "list_customer_activities":case "check_customer_follow_up":return t with{Effect=AgentToolEffect.Read,InternalAudience=true,AudiencePermissions=["customer.view"]};
   case "search_loans":case "get_loan":return t with{Effect=AgentToolEffect.Read,InternalAudience=true,AudiencePermissions=["loan.view"]};
   case "prepare_customer_activity":read=["customer.view"];internalOnly=true;break;
   case "search_people":
   case "get_document_collaboration":case "list_work_items":case "get_order_delivery":case "list_document_comments":
   case "get_knowledge_document":case "get_knowledge_correction":case "get_document_history":
    return t with{Effect=AgentToolEffect.Read,InternalAudience=true};
   case "prepare_sharing":case "prepare_work_item":internalOnly=true;break; // 按实际目标校验共同可见性。
   case "prepare_delivery_action":read=["order.view"];internalOnly=true;break;
   case "prepare_document_comment":internalOnly=true;break; // 执行人需要写权限；群成员只需通过目标单据的查看校验。
   case "prepare_copy_document":any=["quotation.view","order.view"];internalOnly=true;break;
   case "prepare_order_delivery":read=["order.view","order.amount.read"];internalOnly=true;break;
   case "prepare_attachment_action":any=["quotation.attachment.read","order.attachment.read","contract.attachment.read","shipment.attachment.read"];internalOnly=true;break;
   case "prepare_record_deletion":any=["customer.view","product.view","quotation.view","order.view","contract.view","shipment.view","knowledge.view"];internalOnly=true;break;
   case "prepare_parameter_definition":case "prepare_product_image":read=["product.view"];internalOnly=true;break;
   case "prepare_artifact_knowledge":read=["knowledge.view"];internalOnly=true;break;
   case "prepare_knowledge_scope":case "prepare_knowledge_version":case "prepare_knowledge_action":case "prepare_knowledge_correction":read=["knowledge.view"];internalOnly=true;break;
   case "get_service_completions":case "prepare_service_completion":case "prepare_service_reversal":read=["order.view"];break;
   case "prepare_product_alias_submission":case "prepare_product_alias_review":case "prepare_product_alias_disable":read=["product.view"];break;
   case "prepare_signing_party":read=["business.setting"];break;
   case "prepare_customer":owner=["customer.view"];break;
   case "prepare_product":case "prepare_product_category":case "prepare_product_brand":case "prepare_product_update":case "prepare_product_parameters":case "prepare_sku_delete":read=["product.view"];break;
   case "prepare_customer_update":read=["customer.view"];break;
   case "prepare_sku_prices":case "prepare_product_specifications":read=["product.view","product.price.read"];break;
   case "prepare_knowledge_access":read=["knowledge.view"];internalOnly=true;break;
   case "prepare_product_document":case "prepare_product_document_link":read=["knowledge.view","product.view"];break;
   case "prepare_quotation_conversion":read=["quotation.view","quotation.amount.read","order.view","order.amount.read"];break;
   case "prepare_quotation_update":read=["quotation.view","quotation.amount.read","customer.view","product.view"];break;
   case "prepare_order_update":read=["order.view"];break;
   case "prepare_contract_update":read=["contract.view"];break;
   case "prepare_contract_body_output":read=["contract.view","contract.amount.read"];break;
   case "prepare_shipment_follow_up":case "prepare_shipment":case "prepare_shipment_update":read=["shipment.view"];internalOnly=true;break;
   case "prepare_loan":case "prepare_loan_update":case "prepare_loan_return":case "prepare_loan_close":read=["loan.view"];internalOnly=true;break;
   case "prepare_invoice":case "prepare_receipt":internalOnly=true;break; // 按实际结算主体校验全体成员。
   case "prepare_contract_archive":read=["customer.view","contract.view","contract.amount.read","contract.attachment.read"];internalOnly=true;break;
   case "prepare_contract":read=["contract.view","contract.amount.read"];break;
   case "prepare_quotation":read=["customer.view","product.view","product.price.read","quotation.view","quotation.amount.read"];break;
   case "prepare_order":read=["customer.view","product.view","product.price.read","order.view","order.amount.read"];break;
   // prepare_operations 是父级容器：它自身用 expectedHash/replaceProposalId 控制整组替换/追加，
   // 但不向子项注入这些字段；Batchable 让调用方不必再按文件名校验。
   case "prepare_operations":return t with{Effect=AgentToolEffect.Prepare,Batchable=true};
   // Dynamic target and all audience grants are checked by their business validators.
   case "prepare_file_attachment":case "prepare_business_action":case "prepare_artifact":break;
   case "commit_proposal":return t with{Effect=AgentToolEffect.Commit};
   case "discard_proposal":case "import_print_template":case "revise_print_template":case "generate_template_trials":case "analyze_print_template":case "generate_document_output":case "render_artifact":case "set_conversation_presentation":return t with{Effect=AgentToolEffect.AuxiliaryWrite};
   default:
    // 未显式声明的读工具沿用只读默认；提案/编辑工具的完整性由策略测试兜底，
    // 不在运行期按名字猜测，否则模型调用未知工具时会被误判成内部错误。
    return t;
  }
  return t with{Effect=AgentToolEffect.Prepare,AudiencePermissions=read,AudienceAnyPermissions=any,AudienceOwnerPermissions=owner,InternalAudience=internalOnly};
 }
 // 名字只是稳定标识；调用链在拿到完整工具定义前，用同一份声明查询提案/批量能力。
 internal static AgentTool Policy(string name)=>ToolCapabilities(new AgentTool(name,"",default));
 // Explicitly audited preparation paths. Batch previews execute child saves; file-producing
 // operations and unknown/new capabilities must remain non-replayable by default.
 internal static bool DatabaseOnlyPreparation(string tool,JsonElement args,AgentProposal? prior=null)
 {
  static bool SavedStep(AgentProposal p)=>p.Kind=="operations"
   ?JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!.Steps.All(s=>SavedStep(s.Proposal))
   :p.Kind=="customer"&&p.Operation=="create"
    ||p.Kind is "order" or "quotation"&&p.Operation is "create" or "update" or "action" or "delivery"
    ||p.Kind=="contract"&&p.Operation is "create" or "update";
  if(prior is not null&&!SavedStep(prior))return false;
  if(tool=="prepare_operations"){
   if(!args.TryGetProperty("steps",out var steps)||steps.ValueKind!=JsonValueKind.Array||steps.GetArrayLength()==0)return false;
   var common=args.TryGetProperty("tool",out var shared)&&shared.ValueKind==JsonValueKind.String?shared.GetString():null;
   return steps.EnumerateArray().All(s=>s.ValueKind==JsonValueKind.Object&&s.TryGetProperty("arguments",out var input)&&input.ValueKind==JsonValueKind.Object
    &&DatabaseOnlyPreparation(s.TryGetProperty("tool",out var selected)&&selected.ValueKind==JsonValueKind.String?selected.GetString()!:common??"",input));
  }
  return tool switch{
   "prepare_customer" or "prepare_order" or "prepare_order_update" or "prepare_quotation" or "prepare_quotation_update" or "prepare_order_delivery" or "prepare_contract" or "prepare_contract_update"=>true,
   "prepare_business_action"=>args.TryGetProperty("kind",out var kind)&&kind.ValueKind==JsonValueKind.String&&kind.GetString() is "order" or "quotation",
   _=>false
  };
 }
}
