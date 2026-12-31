using System.Globalization;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// Small, public projections of authorized results. Never serialize arbitrary result fields,
// raw arguments, document bodies, prices or model instructions into the activity feed.
internal static class AgentProgressSummaries
{
 internal static string Status(string result){using var json=JsonDocument.Parse(result);return Status(json.RootElement);}
 // 进度只投影已知状态与错误码，不把原始参数、标识或异常信息展示到会话中。
 internal static string Status(JsonElement root)
 {
  if(root.ValueKind!=JsonValueKind.Object||!root.TryGetProperty("status",out var status))return "completed";
  return status.GetString() switch{
   "invalid_arguments" when root.TryGetProperty("code",out var code)&&code.GetString()=="product_not_found"=>"product_not_found",
   "invalid_arguments"=>"invalid_arguments","blocked"=>"blocked","timeout"=>"timeout","temporarily_unavailable"=>"temporarily_unavailable",
   "unavailable" or "unreadable" or "partial" or "needs_input" or "existing_candidates"=>"needs_input",
   _=>"completed"
  };
 }
 static AgentProgressSummary? RepairSummary(JsonElement repair)
 {
  if(repair.ValueKind!=JsonValueKind.Object||!repair.TryGetProperty("stepIndex",out var step)||!step.TryGetInt32(out var index)||index<0)return null;
  var path=repair.TryGetProperty("path",out var value)&&value.ValueKind==JsonValueKind.String?value.GetString()??"":"";
  var number=(index+1).ToString(CultureInfo.InvariantCulture);
  var row=System.Text.RegularExpressions.Regex.Match(path,@"^/lines/(\d+)/");
  if(row.Success&&path.EndsWith("/skuCode",StringComparison.Ordinal))
   return new("第 {0} 步第 {1} 行销售规格需修正，整组尚未保存。",number,(int.Parse(row.Groups[1].Value,CultureInfo.InvariantCulture)+1).ToString(CultureInfo.InvariantCulture));
  var field=path.Split('/',StringSplitOptions.RemoveEmptyEntries).LastOrDefault()??"";
  return field.Length==0?new("第 {0} 步需修正，整组尚未保存。",number):new("第 {0} 步的字段 {1} 需修正，整组尚未保存。",number,field);
 }
 internal static AgentProgressSummary? FromResult(string tool,string result)
 {
  using var document=JsonDocument.Parse(result);var root=document.RootElement;
  if(root.ValueKind==JsonValueKind.Object&&root.TryGetProperty("status",out var outcome)&&outcome.GetString()=="timeout")return new("这一步处理超时，尚未确认保存，正在核对下一步。");
  string Text(JsonElement item,string key)=>item.ValueKind==JsonValueKind.Object&&item.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String?ConversationText.Compact(value.GetString()??"",80):"";
  JsonElement Field(JsonElement item,string key)=>item.ValueKind==JsonValueKind.Object&&item.TryGetProperty(key,out var value)?value:default;
  JsonElement[] Items(JsonElement item,string key)=>Field(item,key) is var value&&value.ValueKind==JsonValueKind.Array?value.EnumerateArray().ToArray():[];
  string Number(int value)=>value.ToString(CultureInfo.InvariantCulture);
  string First(params string[] values)=>values.FirstOrDefault(v=>v.Length>0)??"";
  string Names(IEnumerable<JsonElement> items)=>string.Join("、",items.Take(3).Select(x=>new[]{Text(x,"code"),Text(x,"name"),Text(x,"title"),Text(x,"number"),Text(x,"source")}.FirstOrDefault(s=>s.Length>0)).Where(s=>!string.IsNullOrEmpty(s)));
  if(Text(root,"status")=="temporarily_unavailable")return new("服务暂时繁忙，本次操作未完成；已保存结果保留，稍后可继续。");
  if(Status(root)=="product_not_found")return new("未找到所需型号，需核对型号标识后重试。");
  if(tool=="commit_proposal"&&Text(root,"status")=="blocked"){
   switch(Text(root,"code")){
    case "version_conflict":
     var context=Field(root,"context");
     if(Field(context,"observedVersion") is {ValueKind:JsonValueKind.Number} before&&before.TryGetInt64(out var expected)&&
        Field(context,"currentVersion") is {ValueKind:JsonValueKind.Number} after&&after.TryGetInt64(out var current))
      return new("提案未保存。引用资料已从版本 {0} 更新至 {1}，请重新核对提案。",expected.ToString(CultureInfo.InvariantCulture),current.ToString(CultureInfo.InvariantCulture));
     return new("提案未保存。来源资料或预览内容已变化，请重新核对提案。");
    case "operation_conflict":return new("组合提案中的操作已发生变化，整组未保存，请重新核对。");
    case "access_denied":return new("当前账号缺少执行权限，请由具备权限的成员确认。");
    case "document_access_denied":case "document_integrity_failed":return new("提案引用的原件已失效或无法访问，请重新选择原件并准备提案。");
    case "state_conflict":return new("当前单据状态不允许执行此操作，请核对最新状态。");
    case "new_input_pending":return new("收到新的补充消息，提案尚未保存，请先核对补充内容。");
   }
  }
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="proposal_schema_conflict")return new("当前版本暂不支持保存这张卡，请联系管理员升级后重试。");
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="proposal_conflict")return new("提案保存冲突，需核对当前提案后继续。");
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="version_conflict")return new("引用资料版本已更新，需重新读取并核对后继续。");
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="required_parameters_missing")return new("缺少必填技术参数，需核对参数及适用范围后继续。");
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="order_customization_blocked")return new("订单规格调整需核对履约记录、关联单据或原约定依据。");
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="order_adjustment_context_changed")return new("关联单据已变化，请重新核对订单及待发货单的调整。") ;
  if(Text(root,"status")=="blocked"&&Text(root,"code")=="order_adjustment_restricted")return new("已确认订单的成交字段已锁定，请核对允许调整的资料。");
  if(Text(root,"status")=="invalid_arguments"){
   if(root.TryGetProperty("repairOf",out var repair)&&RepairSummary(repair) is {} repaired)return repaired;
   var path=Text(root,"path");
   if(Text(root,"code")=="reference_not_in_results"){
    var sku=System.Text.RegularExpressions.Regex.Match(path,@"\.lines\[(\d+)\]\.skuCode$");
    if(sku.Success&&int.TryParse(sku.Groups[1].Value,out var row))return new("第 {0} 行销售规格未匹配已查询结果，需核对规格编码后重试。",Number(row+1));
   }
   return new("有一项内容不符合要求，需修正后重试。");
  }
  if(Text(root,"status")=="blocked")return new("本次操作未执行，需核对业务条件或权限。");
  if(Text(root,"status")=="needs_input")return new("缺少必要信息，需补充后继续。");
  if(Text(root,"status")=="existing_candidates")return new("存在匹配记录，需核对后继续。");
  if(tool=="search_tools"){
   var items=Items(root,"items");if(items.Length==0)return new("未找到匹配功能，可继续查找。");
   var groups=items.Select(x=>Text(x,"group")).Where(g=>g.Length>0).Distinct(StringComparer.Ordinal).Count();
   return groups>0?new("已找到 {0} 项可用功能，涉及 {1} 类操作。",Number(items.Length),Number(groups)):new("已找到 {0} 项可用功能。",Number(items.Length));
  }
  if(tool=="read_print_template_mapping")return new("已读取 {0} 个校对位置、{1} 张图片及字段定义。",Number(Items(root,"nodes").Length),Number(Items(root,"images").Length));
  if(tool=="inspect_print_template_image")return new("已读取所选图片；内容需结合原件核对。");
  if(tool=="propose_template_patch")return new("修改建议已准备，尚未应用或保存。");
  if(tool=="search_conversation_history")return new("找到 {0} 条可见历史消息。",Field(root,"total").GetInt32().ToString(CultureInfo.InvariantCulture));
  if(tool=="read_conversation_message")return new("已读取历史原文片段；业务状态仍需核对。");
  var status=Text(root,"status");
  if(tool=="commit_proposal")return status=="confirmed"&&Field(root,"businessSaved").ValueKind==JsonValueKind.True
   ?new("本次提案已执行并保存。") :new("本次提案尚未确认保存。");
  if((tool is "import_print_template" or "analyze_print_template")&&Field(root,"template") is var template&&template.ValueKind==JsonValueKind.Object)return new(Text(template,"state")=="failed"?"模板整理未完成，请查看模板页面的处理提示。":root.TryGetProperty("analysisApplied",out var applied)&&applied.ValueKind==JsonValueKind.False?"原件已变化，旧分析结果未覆盖当前模板。":"已保留模板「{0}」，字段须核对并试打后发布。",Text(template,"name"));
  if(status is "unavailable" or "unreadable")return new("暂未读到可用内容，请核对原件或读取方式。");
  if(status=="prepared"){
   if(Text(root,"proposalChange")=="replaced")return new("已修订操作内容，尚未提交或保存。");
   var preview=Field(root,"preview");var steps=Items(preview,"steps");
   if(steps.Length>0)return new("已准备 {0} 项关联操作，尚未保存。",Number(steps.Length));
   var lines=Items(preview,"lines");if(lines.Length==0)lines=Items(Field(preview,"after"),"lines");
   if(lines.Length>0)return new("已准备 {0} 行明细，尚未保存。",Number(lines.Length));
   var changes=Items(root,"changes");if(changes.Length>0)return new("已准备 {0} 处修改，尚未保存。",Number(changes.Length));
   var proposal=Field(root,"outcome");
   if(tool=="prepare_contract_body_output"){
    var number=First(Text(preview,"number"),Text(proposal,"resultNumber"));var format=Text(preview,"format");
    if(number.Length>0&&format.Length>0)return new("已准备合同「{0}」的正文文件（{1}），尚未提交或保存。",number,format);
   }
   var subject=First(Text(preview,"title"),Text(preview,"name"),Text(preview,"number"),Text(proposal,"resultNumber"));
   if(subject=="allocated_after_confirmation")subject="";
   if(subject.Length>0)return new("已准备「{0}」，尚未提交或保存。",subject);
   return new("已准备操作内容，尚未提交或保存。");
  }
  if(tool=="discard_proposal"&&status=="already_resolved")return new(Text(Field(root,"outcome"),"state")=="confirmed"?"该提案已保存，本次未撤销业务记录。":"该提案已结束，无需重复撤回。");
  if(tool=="discard_proposal")return new(status=="discarded"?"已放弃本轮未提交草稿，未修改已保存记录。":"本轮没有可放弃的草稿。");
  if(tool=="inspect_conversation_page"&&Text(root,"kind")=="embedded_image")return new("已查看「{0}」的嵌入图片：{1}，识别结果仍需核对。",Text(Field(root,"source"),"name"),Text(root,"location"));
  if(tool=="inspect_conversation_page")return new("已查看「{0}」第 {1} 页原图，识别结果仍需核对。",Text(Field(root,"source"),"name"),Field(root,"page").ToString());
  if(tool is "read_conversation_file" or "read_document_attachment"){
   if(status=="available"&&Field(root,"fileSource").ValueKind==JsonValueKind.Object)return new("已取得「{0}」的原件引用，未提取正文。",Text(Field(root,"source"),"name"));
   var sections=Items(root,"sections");var pages=Field(root,"readPages");var total=Field(root,"totalPages");
   var reviewed=Items(root,"reviewPages").Length+Items(root,"failedPages").Length>0||status=="needs_review";
   if(Field(root,"offset") is {ValueKind:JsonValueKind.Number} start&&start.TryGetInt32(out var offset)&&Field(root,"totalSections") is {ValueKind:JsonValueKind.Number} size&&size.TryGetInt32(out var count)){
    if(sections.Length==0)return new("「{0}」本次范围没有正文片段，共 {1} 段。",Text(Field(root,"source"),"name"),Number(count));
    return new(reviewed?"「{0}」已读取片段 {1}–{2}，共 {3} 段；部分内容需核对。":Field(root,"isComplete").ValueKind==JsonValueKind.True?"「{0}」已读取片段 {1}–{2}，共 {3} 段，全文已返回。":"「{0}」已读取片段 {1}–{2}，共 {3} 段。",Text(Field(root,"source"),"name"),Number(offset+1),Number(offset+sections.Length),Number(count));
   }
   var office=Field(root,"office");if(office.ValueKind==JsonValueKind.Object&&Items(office,"sheets").Length>0)return new("「{0}」已读取 {1} 个工作表，本次返回 {2} 个片段；{3} 张嵌入图片可核对。",Text(Field(root,"source"),"name"),Number(Items(office,"sheets").Length),Number(sections.Length),Number(Items(office,"images").Length));
   var complete=Field(root,"isComplete").ValueKind==JsonValueKind.True&&Field(root,"hasMoreSections").ValueKind!=JsonValueKind.True;
   if(pages.ValueKind==JsonValueKind.Number&&total.ValueKind==JsonValueKind.Number)return new(reviewed?"「{0}」已读取 {1}/{2} 页，本次返回 {3} 个片段；存在待核对内容。":complete?"「{0}」已读取 {1}/{2} 页，本次返回 {3} 个片段。":"「{0}」已读取 {1}/{2} 页，本次返回 {3} 个片段；还有内容未读取或未返回。",Text(Field(root,"source"),"name"),pages.ToString(),total.ToString(),Number(sections.Length));
   return new("「{0}」本次返回 {1} 个正文片段。",Text(Field(root,"source"),"name"),Number(sections.Length));
  }
  if(tool=="list_product_aliases")return new("已查询 {0} 条叫法提交记录。",Number(Items(root,"items").Length));
  if(tool=="list_signing_parties")return new("已查询 {0} 个签约主体。",Number(Items(root,"items").Length));
  if(tool=="get_products")return new("已读取 {0} 个型号的详情、参数和销售规格。",Number(Items(root,"items").Length));
  if(tool=="get_product")return new("已读取 {0}；{1} 项技术参数、{2} 个销售规格。",Names([Field(root,"product")]),Number(Items(root,"parameters").Length),Number(Items(root,"specifications").Length));
  if(tool=="check_customer_follow_up")return new("已检查 {0} 个客户的最近沟通记录；待联系事项仍需核实。",Number(Items(root,"items").Length));
  if(tool=="get_customer")return new("已读取客户「{0}」及其当前资料。",Text(root,"name"));
  if(tool=="get_loan")return new("已读取租借记录「{0}」，共 {1} 行明细。",Text(root,"number"),Number(Items(root,"lines").Length));
  if(tool.StartsWith("get_",StringComparison.Ordinal)&&Field(root,"detail").ValueKind==JsonValueKind.Object){var detail=Field(root,"detail");return new("已读取 {0}，共 {1} 行明细。",Text(Field(detail,"summary"),"number"),Number(Items(detail,"lines").Length));}
  if(tool=="generate_document_output"){var output=Field(root,"output");return new(Text(output,"state")=="ready"?"{0} 的文件已生成，可在产出中查看。":"{0} 的文件暂未生成成功，可在产出中查看状态。",Text(output,"number"));}
  if(tool=="get_document_output_options")return new("{0}：有 {1} 个可用打印模板。",Text(root,"number"),Number(Items(root,"templates").Length));
  if(tool=="usage_help")return new("已查阅 {0} 个使用说明主题。",Number(Items(root,"instructions").Length));
  var list=root.ValueKind==JsonValueKind.Array?root.EnumerateArray().ToArray():Items(root,"items");
  if(tool.StartsWith("list_",StringComparison.Ordinal)||tool.StartsWith("search_",StringComparison.Ordinal)){
   if(tool=="search_knowledge"&&list.Length>0)return new(Field(root,"groupedByDocument").ValueKind==JsonValueKind.True?"已查阅 {0} 份资料，相关正文已合并；来源：{1}。":"找到 {0} 个相关资料片段；来源：{1}。",Number(list.Length),Names(list));
   var total=Field(root,"total");
   if(Text(root,"view")=="count"&&total.ValueKind==JsonValueKind.Number)return new("当前范围共 {0} 条。",total.ToString());
   if(list.Length==0)return total.ValueKind==JsonValueKind.Number&&total.TryGetInt64(out var count)&&count>0?new("当前范围共 {0} 条，本次没有返回记录。",total.ToString()):new("当前授权范围内没有匹配记录。");
   return total.ValueKind==JsonValueKind.Number?new("当前范围共 {0} 条，本次返回 {1} 条：{2}。",total.ToString(),Number(list.Length),Names(list)):new("本次返回 {0} 条：{1}。",Number(list.Length),Names(list));
  }
  return null;
 }
}
