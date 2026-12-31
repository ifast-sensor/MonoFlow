using System.Text.Json;
namespace MonoFlow.Domain;

// This is a projection boundary, not a keyword-based redactor. No arbitrary string from
// an event payload may enter the public audit feed. Unknown and legacy events fail closed.
public static class AuditSummaries
{
 private static readonly JsonSerializerOptions DisplayJson=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All)};
 public const string Legacy = "历史详情已保护；业务正文请在获授权的单据中查看。";
 public static string SpecialDeletionLabel(string action)=>action switch{
  "quotation.delete"=>"特殊删除报价单","order.delete"=>"特殊删除销售订单","contract.delete"=>"特殊删除合同",
  "shipment.delete"=>"特殊删除发货单","loan.delete"=>"特殊删除租借台账",_=>Label(action)
 };
 public static string Label(string action)=>action switch
 {
  "agent_access.token_created"=>"创建个人 API Token","agent_access.token_revoked"=>"撤销个人 API Token",
  _ when action.StartsWith("agent_access.",StringComparison.Ordinal)=>"通过 Agent 接入办理业务",
  _ when action.StartsWith("denied.",StringComparison.Ordinal)=>"业务操作被拒绝",
  "agent.memory.publish"=>"维护企业共享记忆","agent.memory.unpublish"=>"删除企业共享记忆",
  "agent.memory.settings"=>"更改个人记忆设置","agent.memory.save"=>"记录个人记忆变更","agent.memory.delete"=>"移除个人记忆条目","agent.memory.clear"=>"清除个人记忆",
  "agent.conversation.create"=>"新建小易对话", "agent.conversation.rename"=>"重命名个人会话", "agent.conversation.archive"=>"归档个人会话", "agent.conversation.restore"=>"恢复个人会话", "agent.turn.start"=>"开始小易回合", "agent.proposal.prepare"=>"准备待确认提案", "agent.proposal.confirmed"=>"用户确认保存草稿", "agent.proposal.cancelled"=>"取消提案", "agent.proposal.superseded"=>"提案已失效",
  "customer.delete"=>"删除未引用客户", "product.delete"=>"删除未引用型号", "product.specification.delete"=>"删除销售 SKU", "quotation.delete"=>"删除报价草稿", "order.delete"=>"删除直接订单草稿", "contract.delete"=>"删除合同草稿", "shipment.delete"=>"删除待发货单", "loan.delete"=>"删除未归还的租借记录",
  "customer.deactivate"=>"停用客户", "product.deactivate"=>"停用型号", "category.delete"=>"删除分类", "category.deactivate"=>"停用分类", "parameter.delete"=>"删除参数定义", "parameter.deactivate"=>"停用参数定义",
  "bootstrap"=>"初始化账号", "login"=>"登录成功", "login.denied"=>"登录失败",
  "user.delete"=>"删除用户", "role.delete"=>"删除角色", "audit.cleanup"=>"清理过期审计日志",
  "quotation.flow.changed" or "order.flow.changed" or "contract.flow.changed" or "shipment.flow.changed"=>"单据阶段已变更",
  "user.save"=>"保存用户", "user.quota.reset"=>"重置当日模型额度", "role.save"=>"保存角色授权", "password.change"=>"修改登录密码", "knowledge.remove"=>"移除知识资料", "system.delivery"=>"配置发货放行策略", "system.flow.publish" or "flow.publish"=>"发布单据流程配置", "flow.draft.save"=>"保存单据流程草稿", "flow.action"=>"办理单据阶段流转",
  "customer.contact.remove"=>"删除客户联系人", "customer.address.remove"=>"删除客户地址",
  "customer.create"=>"新建客户", "customer.update"=>"更新客户", "customer.collaboration"=>"客户协作与交接",
  "category.save"=>"保存分类", "product.create"=>"新建型号", "product.update"=>"更新型号",
  "product.price.write"=>"保存 SKU 阶梯价格版本", "product.parameter.define"=>"维护参数定义", "product.parameter.save"=>"保存型号参数",
  "product.image.upload"=>"上传产品图片", "product.image.update"=>"维护产品图片", "product.image.remove"=>"移除产品图片",
  "product.alias.submit"=>"提交型号叫法", "product.alias.approve"=>"批准型号叫法", "product.alias.reject"=>"拒绝型号叫法", "product.alias.disable"=>"停用型号别名",
  "document.number"=>"分配单据编号",
  "quotation.save"=>"保存报价草稿", "quotation.review"=>"复核报价优惠", "quotation.issue"=>"发布报价",
  "quotation.accept"=>"记录报价接受", "quotation.decline"=>"记录报价拒绝", "quotation.void"=>"作废报价",
  "quotation.revise"=>"修订报价", "quotation.convert"=>"报价转订单", "quotation.share"=>"报价协作与交接",
  "order.correction" or "contract.correction" or "shipment.correction" or "loan.correction" or "order.line_correction" or "contract.line_correction" or "shipment.line_correction" or "loan.line_correction"=>"纠正单据录入",
  "order.create"=>"创建订单", "order.save"=>"保存直接订单", "order.adjust"=>"调整订单资料", "shipment.customization_sync"=>"同步待发货单定制", "order.review"=>"复核订单优惠",
  "order.snapshot"=>"保存订单快照", "order.delivery"=>"保存交付资料", "order.delivery.assign"=>"指派交付经办人", "order.confirm"=>"确认订单",
  "order.cancel"=>"取消订单", "order.close"=>"关闭订单", "order.share"=>"订单协作与交接",
  "contract.save"=>"保存合同", "contract.contact"=>"更正合同联系人", "contract.title"=>"更正合同业务标题", "shipment.title"=>"更正发货业务标题", "contract.approve"=>"批准合同", "contract.sign"=>"登记合同签署",
  "order.settlement.restore"=>"合同删除后恢复订单结算",
  "order.invoice.record"=>"登记订单开票","order.invoice.reverse"=>"冲销订单开票",
  "order.invoice.opening"=>"确认订单历史已开票金额","contract.invoice.opening"=>"确认合同历史已开票金额",
  "order.receipt.record"=>"登记订单回款","order.receipt.reverse"=>"冲销订单回款","order.receipt.opening"=>"确认订单历史已收金额",
  "contract.invoice.record"=>"登记合同开票", "contract.invoice.reverse"=>"冲销合同开票",
  "contract.receipt.record"=>"登记合同回款", "contract.receipt.opening"=>"确认合同历史已收金额",
  "contract.receipt.reverse"=>"冲销合同回款", "contract.receipt.settle"=>"复核合同结清",
  "contract.archive"=>"归档合同", "contract.revise"=>"修订合同", "contract.cancel"=>"取消未签合同", "contract.share"=>"合同协作与交接",
  "shipment.save"=>"保存待发货单", "shipment.post"=>"确认实际发货", "shipment.receive"=>"登记签收",
  "shipment.advance.release"=>"批准销售先行发货", "shipment.overage.release"=>"批准订单超发", "shipment.overage.post"=>"确认超发出库", "shipment.order.link"=>"关联已有发货到订单",
  "shipment.cancel"=>"取消待发货单", "shipment.correct"=>"登记发货冲正", "shipment.receipt.attach"=>"关联签收凭证",
  "loan.create"=>"登记租借", "loan.update"=>"修改租借台账", "loan.assign"=>"改派租借经办人", "loan.return"=>"登记归还", "loan.close"=>"结束租借",
  "quotation.attachment.upload"=>"上传报价附件", "quotation.attachment.remove"=>"移除报价附件",
  "order.attachment.upload"=>"上传订单附件", "order.attachment.remove"=>"移除订单附件",
  "quotation.output.cleanup" or "contract.output.cleanup" or "shipment.output.cleanup"=>"清理历史输出",
  "document.output.start"=>"开始生成单据输出", "document.output.finish"=>"结束单据输出", "document.output.preview"=>"预览单据输出", "document.output.download"=>"下载单据输出", "document.output.print_requested"=>"请求打印单据输出",
  "template.trial"=>"开始模板试打", "template.trial.finished"=>"结束模板试打", "template.publish"=>"发布打印模板", "template.disable"=>"停用打印模板",
  "template.upload"=>"上传模板原件", "template.review"=>"保存模板校对", "template.analyze"=>"开始模板分析", "template.analyzed"=>"结束模板分析", "template.recover"=>"恢复模板分析",
  "model.save"=>"保存模型配置", "model.test"=>"测试模型能力", "model.activate"=>"启用模型版本", "model.deactivate"=>"停用模型", "model.delete"=>"删除模型端点", "model.policy"=>"保存 Agent 策略",
  "contract.attachment.upload"=>"上传合同附件", "contract.attachment.remove"=>"移除合同附件",
  "shipment.attachment.upload"=>"上传发货附件", "shipment.attachment.remove"=>"移除发货附件",
  "workitem.create"=>"指派商务待办", "workitem.complete"=>"完成商务待办", "workitem.cancel"=>"取消商务待办",
  "maintenance.files.estimate"=>"预估无引用文件清理","maintenance.files.start"=>"开始清理无引用文件","maintenance.files.finish"=>"完成无引用文件清理","maintenance.files.failed"=>"文件清理未完成",
  "maintenance.estimate"=>"预估页图缓存清理", "maintenance.execute"=>"清理页图缓存", "maintenance.business_index.retry"=>"重试失败业务索引", "outbox.retry"=>"重试失败业务事件", "backup.start"=>"开始备份", "backup.finish"=>"结束备份", "backup.restore.start"=>"开始隔离恢复验证", "backup.restore.finish"=>"结束隔离恢复验证", "backup.interrupted"=>"恢复中断的备份任务",
  "maintenance.sql.preview"=>"预览数据修复语句", "maintenance.sql.finish"=>"完成数据修复语句", "maintenance.sql.failed"=>"数据修复语句未完成",
  _=>"操作已记录"
 };
 public static string Create(string action,string details)
 {
  var result=new Dictionary<string,object>{["summary"]=Label(action)};
  if(details.Length>65536)return JsonSerializer.Serialize(result,DisplayJson);
  try
  {
   using var json=JsonDocument.Parse(details,new(){MaxDepth=12});var root=json.RootElement;
   if(root.ValueKind!=JsonValueKind.Object)return JsonSerializer.Serialize(result,DisplayJson);
   if(action.StartsWith("agent_access.",StringComparison.Ordinal))GuidField(root,"tokenId",result);
   switch(action)
   {
    case "maintenance.files.estimate":case "maintenance.files.start":case "maintenance.files.finish":case "maintenance.files.failed":Number(root,"files",result);Number(root,"bytes",result);break;
    case "maintenance.sql.preview":case "maintenance.sql.finish":case "maintenance.sql.failed":
     Number(root,"statements",result);Number(root,"rows",result);GuidField(root,"backup",result);break;
    case "audit.cleanup":
     Number(root,"retainDays",result);Number(root,"removed",result);
     if(root.TryGetProperty("cutoff",out var cutoff)&&cutoff.ValueKind==JsonValueKind.String&&cutoff.TryGetDateTime(out var date))result["cutoff"]=date;break;
    case "order.snapshot":
     Number(root,"version",result);break;
    case "order.save":
     Number(root,"version",result);GuidField(root,"sourceQuotationId",result);GuidField(root,"sourceVersionId",result);result["changesRecorded"]=true;break;
    case "shipment.customization_sync":
     Number(root,"version",result);GuidField(root,"orderId",result);result["changesRecorded"]=true;result["reasonRecorded"]=true;break;
    case "order.correction":case "contract.correction":case "shipment.correction":case "loan.correction":
    case "order.line_correction":case "contract.line_correction":case "shipment.line_correction":case "loan.line_correction":
    case "order.adjust":
     Number(root,"version",result);result["changesRecorded"]=true;result["reasonRecorded"]=true;break;
    case "order.delivery":
     Number(root,"version",result);result["changesRecorded"]=true;
     result["reasonRecorded"]=root.TryGetProperty("ChangeReason",out var reason)&&reason.ValueKind==JsonValueKind.String&&!string.IsNullOrWhiteSpace(reason.GetString());break;
    case "customer.collaboration":case "quotation.share":case "order.share":case "contract.share":case "order.delivery.assign":
     Relations(root,"before",result);Relations(root,"after",result);result["reasonRecorded"]=true;break;
    case "order.cancel":case "order.close":case "contract.cancel":
     State(root,"before",result);State(root,"after",result);Number(root,"version",result);Number(root,"revision",result);result["reasonRecorded"]=true;
     if(root.TryGetProperty("CompletionChecked",out var checkedValue)&&checkedValue.ValueKind is JsonValueKind.True or JsonValueKind.False)result["completionChecked"]=checkedValue.GetBoolean();break;
    case "quotation.delete":case "order.delete":case "contract.delete":case "shipment.delete":case "loan.delete":
     if(root.TryGetProperty("admin",out var admin)&&admin.ValueKind==JsonValueKind.True)result["summary"]=SpecialDeletionLabel(action);
     break;
    case "workitem.create":
     GuidField(root,"document",result);GuidField(root,"AssigneeId",result);
     if(root.TryGetProperty("kind",out var kind)&&kind.ValueKind==JsonValueKind.String&&kind.GetString() is "order" or "quotation" or "contract")result["kind"]=kind.GetString()!;break;
    case "workitem.complete":case "workitem.cancel":
     State(root,"before",result);State(root,"after",result);result["resultRecorded"]=true;break;
    case "quotation.attachment.upload":case "order.attachment.upload":case "contract.attachment.upload":case "shipment.attachment.upload":
     GuidField(root,"file",result);result["contentRecorded"]=true;break;
    case "quotation.attachment.remove":case "order.attachment.remove":case "contract.attachment.remove":case "shipment.attachment.remove":
     GuidField(root,"file",result);result["reasonRecorded"]=true;break;
    case "document.output.start":case "document.output.preview":case "document.output.download":case "document.output.print_requested":
     GuidField(root,"output",result);break;
    case "shipment.correct":
     result["reasonRecorded"]=true;break;
   }
  }
  catch(JsonException){/* Legacy free text and malformed payloads never enter the public projection. */}
  return JsonSerializer.Serialize(result,DisplayJson);
 }
 private static void GuidField(JsonElement element,string key,Dictionary<string,object> output)
 {if(element.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String&&Guid.TryParse(value.GetString(),out var id))output[key]=id;}
 private static void Number(JsonElement element,string key,Dictionary<string,object> output)
 {if(element.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var n)&&n>=0)output[key]=n;}
 private static void State(JsonElement element,string key,Dictionary<string,object> output)
 {if(element.TryGetProperty(key,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString() is "draft" or "confirmed" or "cancelled" or "closed" or "approved" or "signed" or "archived" or "open" or "complete" or "cancel" or "completed")output[key]=value.GetString()!;}
 private static Guid[] Ids(JsonElement array)=>array.EnumerateArray().Where(x=>x.ValueKind==JsonValueKind.String&&Guid.TryParse(x.GetString(),out _)).Take(50).Select(x=>Guid.Parse(x.GetString()!)).Distinct().Order().ToArray();
 private static void Relations(JsonElement root,string key,Dictionary<string,object> output)
 {
  if(!root.TryGetProperty(key,out var value))return;
  if(value.ValueKind==JsonValueKind.Array){output[key]=Ids(value);return;}
  if(value.ValueKind!=JsonValueKind.Object)return;
  var relation=new Dictionary<string,object>();GuidField(value,"owner",relation);
  foreach(var memberKey in new[]{"members","collaborators"})if(value.TryGetProperty(memberKey,out var array)&&array.ValueKind==JsonValueKind.Array)relation[memberKey]=Ids(array);
  output[key]=relation;
 }
}
