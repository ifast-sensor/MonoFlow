using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// 从工具契约提取短标题，不把正文、金额或内部标识搬到进度中。
public static class AgentProgressTitles
{
 public static string Label(string tool)=>tool switch
 {
  "search_tools"=>"查找可用功能",
  "read_print_template_mapping"=>"读取模板校对信息","inspect_print_template_image"=>"查看模板图片","propose_template_patch"=>"准备模板修改建议",
  "list_print_templates"=>"查看打印模板","import_print_template"=>"导入模板原件","analyze_print_template"=>"整理模板字段",
  "run_tools"=>"批量查询",
  "read_web_page"=>"读取公开网页",
  "list_customers"=>"浏览客户目录","get_customer"=>"读取客户详情","list_knowledge_documents"=>"浏览资料库","get_document_output_options"=>"读取输出选项","generate_document_output"=>"生成 Word / Excel 文件",
  "list_products"=>"浏览产品目录","search_products"=>"查找产品","search_sales_skus"=>"查找销售 SKU","get_product"=>"读取型号详情","get_products"=>"批量读取型号详情",
  "get_service_completions"=>"读取服务完成记录","prepare_service_completion"=>"准备登记服务完成","prepare_service_reversal"=>"准备撤销服务完成",
  "list_product_aliases"=>"查询产品别名","prepare_product_alias_submission"=>"准备提交产品别名","prepare_product_alias_review"=>"准备审核产品别名","prepare_product_alias_disable"=>"准备停用产品别名",
  "read_template_status"=>"查看模板状态","read_template_trial"=>"检查试打样张","generate_template_trials"=>"生成试打样张","revise_print_template"=>"导入模板修订","prepare_template_action"=>"准备模板操作","list_signing_parties"=>"查询签约主体","prepare_signing_party"=>"准备签约主体变更","search_customers"=>"查找客户","search_people"=>"查找同事",
  "get_document_collaboration"=>"查看协作与交接","prepare_sharing"=>"准备协作变更","list_work_items"=>"查看商务待办","prepare_work_item"=>"准备商务待办",
  "get_order_delivery"=>"查看交付经办人与待办","prepare_delivery_action"=>"准备交付变更","list_document_comments"=>"查看单据评论","prepare_document_comment"=>"准备单据评论",
  "prepare_copy_document"=>"准备复制单据","prepare_order_delivery"=>"准备订单收货资料与交期","prepare_attachment_action"=>"准备附件移除或回单关联",
  "prepare_record_deletion"=>"准备删除记录","prepare_parameter_definition"=>"准备参数定义","prepare_product_image"=>"准备产品图片",
  "prepare_file_rename"=>"准备文件重命名","get_knowledge_document"=>"查看资料版本","get_knowledge_correction"=>"查看 OCR 校对","prepare_knowledge_scope"=>"准备资料适用范围","prepare_knowledge_version"=>"准备资料新版本","prepare_knowledge_action"=>"准备资料处理动作","prepare_knowledge_correction"=>"准备 OCR 校对","get_document_history"=>"查看单据历史","list_product_brands"=>"查询厂商／品牌","prepare_product_brand"=>"准备厂商／品牌变更","list_product_categories"=>"查询产品分类","prepare_product_category"=>"准备新建分类","prepare_customer"=>"准备新增客户","prepare_product"=>"准备新增产品","search_knowledge"=>"检索来源资料","usage_help"=>"查阅使用说明",
  "search_memory"=>"查找个人记忆","search_company_memory"=>"查阅企业记忆","save_memory"=>"记录个人偏好","update_memory"=>"申请更新记忆","forget_memory"=>"申请遗忘记忆",
  "search_past_conversations"=>"搜索其他个人会话","read_past_conversation"=>"回读过去的讨论",
  "search_conversation_history"=>"搜索历史消息","read_conversation_message"=>"读取历史原文",
  "get_system_status"=>"查看系统状态","get_storage_usage"=>"查看存储占用","get_backup_status"=>"查看备份状态",
  "list_inbox"=>"查看个人收件箱","read_document_attachment"=>"读取单据附件",
  "inspect_excel"=>"检查 Excel 内容","edit_excel"=>"编辑 Excel",
  "optimize_image"=>"优化图片","inspect_word"=>"检查 Word 内容","edit_word"=>"编辑 Word",
  "inspect_pdf"=>"检查 PDF 内容","edit_pdf"=>"编辑 PDF",
  "list_conversation_files"=>"查看会话文档","read_conversation_file"=>"读取上传文档","inspect_conversation_page"=>"查看附件原图",
  "prepare_sku_prices"=>"准备 SKU 阶梯价格",
  "prepare_sku_delete"=>"准备删除 SKU",
  "prepare_knowledge_access"=>"准备资料访问变更",
  "search_loans"=>"查找租借记录","get_loan"=>"读取租借详情","prepare_loan"=>"准备登记租借","prepare_loan_update"=>"准备纠正租借录入","prepare_loan_return"=>"准备登记归还","prepare_loan_close"=>"准备结束租借",
  "prepare_artifact_knowledge"=>"准备产物入库",
  "prepare_product_document"=>"准备产品资料入库",
  "discard_proposal"=>"放弃未提交草稿",
  "search_quotations"=>"查找报价单","get_quotation"=>"核对报价明细","prepare_quotation"=>"准备新建报价","prepare_quotation_update"=>"准备修改报价","prepare_quotation_conversion"=>"准备报价转订单",
  "search_orders"=>"查找销售订单","get_order"=>"核对订单明细与交付","prepare_order"=>"准备新建订单","prepare_order_update"=>"准备修改订单",
  "prepare_invoice"=>"准备登记开票","prepare_receipt"=>"准备登记回款",
  "prepare_order_invoice"=>"准备订单开票","prepare_order_receipt"=>"准备订单回款",
  "search_contracts"=>"查找合同","get_contract"=>"核对合同条款与付款","prepare_contract"=>"准备新建合同","prepare_contract_invoice"=>"准备合同开票","prepare_contract_receipt"=>"准备合同回款","prepare_contract_archive"=>"准备历史合同归档","prepare_contract_update"=>"准备修改合同","prepare_contract_body_output"=>"准备合同正文文件",
  "search_shipments"=>"查找发货单","get_shipment"=>"核对发货明细与物流","prepare_shipment"=>"准备新建发货单","prepare_shipment_follow_up"=>"核对先行放行或后补订单", "prepare_shipment_update"=>"准备修改发货单",
  "prepare_operations"=>"准备组合操作","commit_proposal"=>"提交已准备的操作","prepare_business_action"=>"准备单据状态变更",
  "prepare_customer_update"=>"准备修改客户资料","list_customer_activities"=>"查看客户沟通记录","check_customer_follow_up"=>"核对客户跟进情况","prepare_customer_activity"=>"准备客户沟通记录",
  "prepare_product_update"=>"准备修改产品资料","prepare_product_parameters"=>"准备调整技术参数","prepare_product_specifications"=>"准备调整销售规格",
  "prepare_file_attachment"=>"准备关联业务附件","prepare_product_document_link"=>"准备关联产品资料",
  "list_automation_tasks"=>"查看自动化任务","prepare_automation_task"=>"准备自动化任务","prepare_automation_action"=>"准备调整自动化任务",
  "prepare_artifact"=>"准备文档内容","render_artifact"=>"生成文档文件","set_conversation_presentation"=>"更新会话标题与建议","skip_group_reply"=>"判断是否需要协助",
  _ when AgentService.Policy(tool).Effect==AgentToolEffect.Prepare=>"准备并核对业务提案",
  _ when tool.StartsWith("search_")=>"查找业务单据",
  _ when tool.StartsWith("get_")=>"核对单据详情",
  _=>"处理当前操作"
 };
 // 标题只读取少量显示字段，失败或旧事件仍使用普通工具名称。
 internal static AgentProgressSummary? ForCall(string tool,string arguments)
 {
  try{
   using var json=JsonDocument.Parse(arguments);var args=json.RootElement;
   if(tool=="search_tools"){
    var query=Field(args,"query") is {ValueKind:JsonValueKind.String} q?q.GetString()!:"";var names=query.Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
    if(names.Length>0&&names.All(n=>n.Contains('_')&&!n.Any(c=>c>127))){
     if(names.Length==1&&Label(names[0])!="处理当前操作")return new(Label(names[0]));
     return new("{0} 项指定功能",Number(names.Distinct(StringComparer.OrdinalIgnoreCase).Count()));
    }
    if(query.Length>0)return Literal(query);
    return Text(args,"group") switch{
     "customer"=>new("客户功能"),"product"=>new("产品与规格功能"),"sales"=>new("销售单据功能"),"delivery"=>new("发货与借用功能"),
     "document"=>new("文档与模板功能"),"knowledge"=>new("资料库功能"),"web"=>new("联网功能"),"collaboration"=>new("协作功能"),"conversation"=>new("会话功能"),"automation"=>new("自动化功能"),"system"=>new("系统功能"),"proposal"=>new("提案功能"),_=>null};
   }
   if(tool=="get_products")return Count(args,"ids","{0} 个型号");
   if(tool=="prepare_operations")return Count(args,"steps","{0} 项操作");
   if(tool=="run_tools")return Count(args,"calls","{0} 项查询");
   if(tool.StartsWith("search_",StringComparison.Ordinal)||tool.StartsWith("list_",StringComparison.Ordinal)){
    var query=First(Text(args,"search"),Text(args,"query"));var page=Field(args,"page");
    if(page.ValueKind==JsonValueKind.Number&&page.TryGetInt32(out var n)&&n>1)return query.Length>0?new("{0} · 第 {1} 页",query,Number(n)):new("第 {0} 页",Number(n));
    return Literal(query);
   }
   if(tool.StartsWith("prepare_",StringComparison.Ordinal)){
    var name=First(Text(Field(args,"changes"),"name"),Text(args,"name"),Text(args,"title"),Text(args,"code"));
    return Literal(name)??Count(args,"lines","{0} 行明细")??Count(args,"specifications","{0} 个销售规格");
   }
   if(tool is "edit_word" or "edit_excel" or "edit_pdf" or "optimize_image")return Literal(Text(args,"name"));
   return null;
  }catch(JsonException){return null;}
 }
 // 对象名称来自已鉴权的成功回执，历史重载也使用这份持久化显示信息。
 internal static AgentProgressSummary? FromResult(string tool,string result)
 {
  try{
   using var json=JsonDocument.Parse(result);var root=json.RootElement;
   if(AgentProgressSummaries.Status(root)!="completed")return null;
   if(tool=="get_product")return Literal(First(Text(Field(root,"product"),"code"),Text(Field(root,"product"),"name")));
   if(tool=="get_customer")return Literal(First(Text(root,"name"),Text(root,"code")));
   if(tool=="get_products")return Count(root,"items","{0} 个型号");
   if(tool.StartsWith("get_",StringComparison.Ordinal))return Literal(First(Text(Field(Field(root,"detail"),"summary"),"number"),Text(root,"number")));
   if(tool is "read_conversation_file" or "read_document_attachment" or "inspect_conversation_page" or "inspect_word" or "inspect_excel" or "inspect_pdf")return Literal(Text(Field(root,"source"),"name"));
   if(tool is "edit_word" or "edit_excel" or "edit_pdf" or "optimize_image")return Literal(Text(Field(root,"file"),"name"));
   if(tool is "generate_document_output")return Literal(Text(Field(root,"output"),"number"));
   if(tool.StartsWith("prepare_",StringComparison.Ordinal)){
    var preview=Field(root,"preview");return Literal(First(Text(preview,"number"),Text(preview,"name"),Text(preview,"title")))??Count(preview,"steps","{0} 项操作");
   }
   return null;
  }catch(JsonException){return null;}
 }
 static JsonElement Field(JsonElement value,string key)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(key,out var field)?field:default;
 static string Text(JsonElement value,string key){var field=Field(value,key);return field.ValueKind==JsonValueKind.String?Short(field.GetString()!):"";}
 static string Short(string text)=>Guid.TryParse(text,out _)?"":ConversationText.Compact(text,36);
 static string First(params string[] values)=>values.FirstOrDefault(v=>v.Length>0)??"";
 static string Number(int value)=>value.ToString(System.Globalization.CultureInfo.InvariantCulture);
 static AgentProgressSummary? Literal(string text)=>Short(text) is {Length:>0} value?new("{0}",value):null;
 static AgentProgressSummary? Count(JsonElement args,string key,string label)=>Field(args,key) is {ValueKind:JsonValueKind.Array} items?new(label,Number(items.GetArrayLength())):null;
}
