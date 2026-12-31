using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddContractUpdateTool(Actor a,List<AgentTool> tools)
 {
  if(!CanOfferDocumentUpdate(a,"contract"))return;
  const string schema="""
  {"type":"object","additionalProperties":false,"properties":{"contractId":{"type":"string","description":"逐字复制对应详情返回的完整 UUID，不是显示单号，不得自行生成或改写"},"changes":{"type":"object","minProperties":1,"additionalProperties":false,"properties":{"title":{"type":"string","description":"明确的新业务标题；签署前可微调，最多160字符，不含换行", "minLength":1,"maxLength":160},"externalNumber":{"type":"string","maxLength":100,"description":"仅更正已确定对应合同的外部编号，须用户明确要求更正；不能因客户、产品或金额相同，把另一份文档的编号覆盖到现有合同。空字符串明确清空"},"effectiveFrom":{"type":["string","null"],"description":"yyyy-MM-dd；JSON null 清空生效日"},"effectiveTo":{"type":["string","null"],"description":"yyyy-MM-dd；JSON null 清空结束日"},"terms":{"type":"string","description":"明确的新正文；空字符串清空"},"payments":{"type":"array","minItems":0,"maxItems":20,"items":{"type":"object","additionalProperties":false,"properties":{"label":{"type":"string","description":"明确约定的节点名称，不用待定名称代替缺失约定"},"trigger":{"type":"string","enum":["签署后","发货前","验收后","约定日期","其他"],"description":"约定的触发条件；其他不表示未定"},"dueDate":{"type":["string","null"],"description":"yyyy-MM-dd 或 JSON null；约定日期触发必须填写"},"amount":{"type":"number","exclusiveMinimum":0,"description":"节点金额，不是比例或实收；合计等于合同金额"}},"required":["label","trigger","dueDate","amount"]},"description":"修改后完整付款约定列表，保留未要求修改的节点；核对原件及现有约定后仍不明确才询问，不填占位节点或默认全款"}},"description":"仅提交用户要求修改的字段；省略保留，不能通过默认值覆盖未要求改动的内容"}},"required":["contractId","changes"]}
  """;
  var definition=System.Text.Json.Nodes.JsonNode.Parse(schema)!;AddContractPartySchema(definition["properties"]!["changes"]!["properties"]!,false);var terms=definition["properties"]!["changes"]!["properties"]!["terms"]!;
  definition["properties"]!["changes"]!["properties"]!["reviewedOrderVersion"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":"integer","minimum":1,"description":"仅用于从订单草稿起草的合同：按已核对的来源订单版本更新合同明细。取自 get_order；合同金额原先跟随订单时一并更新。付款与条款仅按明确变更提交。"}""");
  terms["maxLength"]=ContractRules.TermsMaxLength;terms["description"]=$"{terms["description"]!.GetValue<string>()}；最多 {ContractRules.TermsMaxLength} 个字符，超限请保留关键约定并精简后重试";
  AddDocumentCorrectionSchema(definition,"contract");
  tools.Add(new("prepare_contract_update","修改合同，或纠正已签署/归档合同的负责人、我方签约主体、对方合同号、对方商务联系人（姓名、电话、邮箱）、日期或明细录入错误。须有 search_contracts/get_contract 的授权详情；可复用已读且版本有效的结果，缺失或冲突时再查询。changes 可选择我方 signingPartyId，省略保留主体及已保存快照；仅含用户明确要求修改的字段，未提供的字段保留原值；空字符串明确清空外部编号或正文，null 明确清空有效期。payments 若提供，须为完整的新付款约定列表，保留未要求修改的节点且合计等于合同金额；核对相关资料后付款仍缺失或有歧义才询问，不能用占位节点或默认全款凑齐；不猜测条款或付款安排。独立租赁拟稿尚未约定付款时，payments 可为空数组；租金总额和设备明细可在合同页面修改。订单明细变化可用 reviewedOrderVersion 核对更新；普通模式不得任意改价、更换来源订单、负责人、产品行、单据日期或修订号。签署前（草稿、审批中、已批准）可微调 title；已批准另可更正 contact（商务联系人、电话、邮箱）。保留批准正文和历史文件；若已选生成正文标题不一致，须重新生成并选用后再批准或签署。条款、金额、签署人等仍须退回或修订。普通修改不适用于已签署、归档或取消合同；录入纠正见后述规则。只准备提案，提交时核对差异并按当前授权更新，不新建、不批准或签署。"+DocumentCorrectionHelp,JsonSerializer.SerializeToElement(definition)));
 }
 static async Task<(string Text,bool Prepared)> PrepareContractUpdate(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  if(CorrectionRequested(args))return await PrepareDocumentCorrection(db,requester,executor,audience,conversation,turn,running,args,guard,"contract","contractId");
  CheckOptional(args,["contractId","changes"],"correction");var id=ReadReference(args.GetProperty("contractId"),"$.contractId");var version=ObservedVersion(guard,"contract",id);
  var old=await ContractService.Load(db,executor,id);ResourceAuthorization.For("contract",old.Access).RequireAll(audience,"contract.amount.read");
  BusinessExecutor.Version(old.Version,version);
  var changes=args.GetProperty("changes");if(changes.ValueKind!=JsonValueKind.Object)throw new RuleViolation("合同修改字段无效。");
  var keys=changes.EnumerateObject().Select(p=>p.Name).ToArray();string[] allowed=["reviewedOrderVersion","title","externalNumber","effectiveFrom","effectiveTo","terms","payments","contact","counterpartySigner","counterpartySignerTitle","signingPartyId"];
  if(keys.Length==0||keys.Distinct().Count()!=keys.Length||keys.Any(k=>!allowed.Contains(k)))throw new RuleViolation("请只提交允许修改的合同字段，且不能重复。");
  var draft=ContractService.Draft(old);
  foreach(var change in changes.EnumerateObject())switch(change.Name)
  {
   case "reviewedOrderVersion":
    if(!old.DraftOrderSource || !old.OrderLinesChanged || old.Status!="draft" || old.OrderId is not Guid source)
     throw new RuleViolation("当前合同没有可更新的来源订单明细。");
    var reviewed=ReadInteger(change.Value,"$.changes.reviewedOrderVersion");
    if(!guard.CommercialEdits.TryGetValue("order/"+source,out var observed)||reviewed!=observed)throw new RuleViolation("请先读取最新来源订单并核对明细与金额。");
    var order=await SalesService.Load(db,executor,source,true);
    ResourceAuthorization.For("order",order.Access).RequireAll(audience,"order.view","order.amount.read");
    BusinessExecutor.Version(order.Version,reviewed);
    draft.ReviewedOrderVersion=reviewed;
    if(old.Amount==old.Lines.Sum(l=>l.Gross??0))draft.Amount=order.Gross;
    break;
   case "signingPartyId":draft.SigningPartyId=await ReadContractParty(db,executor,audience,change.Value,guard,"$.changes.signingPartyId");break;
   case "contact":draft.Contact=ReadContact(changes);await ContactAudience(db,executor,audience,old.CustomerId,draft.Contact);break;
   case "counterpartySigner":draft.CounterpartySigner=ReadText(change.Value,"$.changes.counterpartySigner");break;
   case "counterpartySignerTitle":draft.CounterpartySignerTitle=ReadText(change.Value,"$.changes.counterpartySignerTitle");break;
   case "title":draft.Title=ReadText(change.Value,"$.changes.title");break;
   case "externalNumber":draft.ExternalNumber=ReadText(change.Value,"$.changes.externalNumber");break;
   case "terms":draft.Terms=ReadText(change.Value,"$.changes.terms");break;
   case "effectiveFrom":draft.EffectiveFrom=ReadOptionalDate(change.Value,"$.changes.effectiveFrom");break;
   case "effectiveTo":draft.EffectiveTo=ReadOptionalDate(change.Value,"$.changes.effectiveTo");break;
   case "payments":
    if(change.Value.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.changes.payments","付款节点数组，例如 [{...}]",change.Value);
    var payments=new List<AgentContractPayment>();var paymentPosition=0;
    foreach(var payment in change.Value.EnumerateArray())
    {
     var paymentPath=$"$.changes.payments[{paymentPosition++}]";CheckObjectAt(payment,paymentPath,"label","trigger","dueDate","amount");
     payments.Add(new AgentContractPayment(ReadText(payment.GetProperty("label"),paymentPath+".label"),ReadText(payment.GetProperty("trigger"),paymentPath+".trigger"),ReadOptionalDate(payment.GetProperty("dueDate"),paymentPath+".dueDate"),ReadNumber(payment.GetProperty("amount"),paymentPath+".amount")));
    }
    if(payments.Count>20||payments.Count==0&&!old.IndependentDraft&&!old.DraftOrderSource)throw new RuleViolation("付款节点不完整。");
    draft.Payments=payments.Select((p,i)=>new PaymentMilestone{Position=i+1,Label=p.Label,Trigger=p.Trigger,DueDate=p.DueDate,Amount=p.Amount}).ToList();break;
  }
  var preview=await ContractService.PrepareAgentUpdateAsync(db,executor,draft);
  if(!draft.ReviewedOrderVersion.HasValue && JsonSerializer.Serialize(preview.Before)==JsonSerializer.Serialize(preview.After))throw new RuleViolation("没有需要保存的合同修改。");
  var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="contract",operation="update";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=previewJson})});
  return("已准备合同修改前后差异，尚未更新；请用户核对后确认保存。",true);
 }
 static async Task<Guid> ConfirmContractUpdate(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!;ContractRules.Terms(draft.Terms);AgentContractUpdatePreview preview;
  try{preview=await ContractService.PrepareAgentUpdateAsync(db,a,draft);}catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await ContractService.SaveWithinAsync(db,a,draft,p.Id);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Number);return id;
 }
}
