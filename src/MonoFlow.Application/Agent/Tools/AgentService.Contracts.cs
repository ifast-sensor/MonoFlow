using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddContractTool(Actor a,List<AgentTool> tools)
 {
  if(!new[]{"contract.view","contract.write","contract.amount.read"}.All(code=>a.Can(code,new(a.CompanyId,a.Id))))return;
  const string schema="""
  {"type":"object","additionalProperties":false,"properties":{"orderId":{"type":"string","description":"逐字复制 search_orders/get_order 已查询订单的 id；接受已查询且无主合同的草稿或已确认订单，也可引用组合前项保存的订单"},"date":{"type":"string","description":"合同单据日期 yyyy-MM-dd"},"title":{"type":"string","description":"原件标题或用户指定的合同标题"},"externalNumber":{"type":"string","description":"客户外部合同编号；无则空字符串"},"effectiveFrom":{"type":["string","null"],"description":"yyyy-MM-dd；未约定生效日填 JSON null"},"effectiveTo":{"type":["string","null"],"description":"yyyy-MM-dd；未约定结束日填 JSON null"},"terms":{"type":"string","description":"用户提供原件中的正文或已确认的合同正文；后续上传原件时可留空，不自行编造约定"},"payments":{"type":"array","description":"只填原件或用户说明中已明确约定的付款节点；比例按订单含税金额计算为 amount。核对现有资料后付款安排仍缺失或有歧义时再询问。严禁用待确认/待定等占位节点或默认全款补齐必填数组，即使合计等于合同金额也不成立","minItems":1,"maxItems":20,"items":{"type":"object","additionalProperties":false,"properties":{"label":{"type":"string","description":"已约定节点的名称，例如首款、尾款；不能用占位名称代替缺失约定"},"trigger":{"type":"string","enum":["签署后","发货前","验收后","约定日期","其他"],"description":"已明确约定的付款触发条件；其他只用于已有明确约定，不表示尚未确定"},"dueDate":{"type":["string","null"],"description":"已明确约定的 yyyy-MM-dd 日期；无具体日期填 JSON null，约定日期触发必须填写"},"amount":{"type":"number","exclusiveMinimum":0,"description":"本节点约定金额，不是比例或实收金额；比例按订单最终含税总额换算，所有节点合计须等于合同金额"}},"required":["label","trigger","dueDate","amount"]}}},"required":["orderId","date","title","externalNumber","effectiveFrom","effectiveTo","terms","payments"]}
  """;
  var definition=System.Text.Json.Nodes.JsonNode.Parse(schema)!;AddContractPartySchema(definition["properties"]!,true);var terms=definition["properties"]!["terms"]!;
  var properties=definition["properties"]!;
  properties["ownerId"]=OwnerField("订单合同省略即继承来源订单负责人。与已有订单不一致且用户未说明时，先核对仅指定本合同，还是另行交接订单；独立租赁无明确人选时由当前执行人担任。");
  properties["date"]!["description"]="合同单据日期 yyyy-MM-dd；有合同附件时取附件上明确的单据日期，不把签署日或今天当作默认；日期不明先询问";
  properties["orderId"]!["type"]=System.Text.Json.Nodes.JsonNode.Parse("[\"string\",\"null\"]");
  properties["orderId"]!["description"]="订单合同填已保存的草稿或已确认订单 id；独立租赁拟稿填 null，并提供 customerId、lines、amount（未知 null）。仅在用户明确要求历史备查、不管理履约时，才使用 prepare_contract_archive。";
  properties["customerId"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":"string","format":"uuid","description":"独立租赁合同的已查询客户 id；订单合同省略"}""");
  properties["amount"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":["number","null"],"exclusiveMinimum":0,"description":"独立租赁合同约定租金总额，未知填 null；不是设备价值，不自动计租。订单合同省略并继承订单金额"}""");
  properties["lines"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":"array","minItems":1,"maxItems":100,"description":"仅独立租赁填写租赁物件清单，不含设备售价或自动计租。SKU 信息来自已查询的销售 SKU","items":{"type":"object","additionalProperties":false,"properties":{"productId":{"type":"string","format":"uuid"},"specificationId":{"type":"string","format":"uuid"},"quantity":{"type":"number","exclusiveMinimum":0},"description":{"type":"string","maxLength":2000}},"required":["productId","specificationId","quantity"]}}""");
  properties["payments"]!["minItems"]=0;
  properties["payments"]!["description"]="已明确的付款节点及金额。来源订单仍为草稿且付款尚未约定时可填 []，送审前须补齐。按已确认订单新建合同时至少一个，合计等于订单金额；独立租赁可填 []，详细周期、押金和计费规则记录于 terms，不自动计算或编造节点。";
  terms["maxLength"]=ContractRules.TermsMaxLength;terms["description"]=$"{terms["description"]!.GetValue<string>()}；最多 {ContractRules.TermsMaxLength} 个字符，超限请保留关键约定并精简后重试";
  tools.Add(new("prepare_contract","录入、补录普通合同或保存销售合同原件时，默认准备关联销售订单的合同；也支持独立租赁合同拟稿。订单合同填写 orderId；需要订单关联而系统尚未录入订单时，可用 prepare_order 建立订单草稿，再引用结果准备合同。独立租赁拟稿填写 orderId=null、customerId、amount 和 lines，租金、押金、计费周期及安装交付条件按已有约定写入 terms，不自动计租。租金总额未知可为 null，仅提醒不拦截；付款安排未知填 []。租赁物件清单不填设备售价。批准、签署和模板生成复用普通合同流程。系统已有主合同就用附件工具补原件，只有订单就基于该订单准备主合同，两者都没有且资料齐全就先准备订单草稿再引用该订单。缺资料只问缺项，匹配到多个订单只问对应哪一单。仅在用户明确要求历史备查、不管理履约时，才使用 prepare_contract_archive。已有原件的签署或发货事实不改变本工具仅保存草稿的结果，相关事实须按对应工具及授权登记。内部合同编号由系统生成，不要填写；externalNumber 只填客户/对方的合同编号，没有就空字符串；正文使用 terms。"+BusinessAgentQueries.ContractOrderApproval+"订单草稿尚未约定付款时 payments 可为 []。已有订单须有 search_orders/get_order 授权详情及金额依据；可复用已读且版本有效的结果，缺失或冲突时再查询；同一组合前项保存的订单可直接引用前项结果，无须查询尚未保存的订单。我方主体可用 signingPartyId 选择，不是客户或品牌；订单合同的金额与产品明细固定继承订单，不允许调价；付款节点是约定，不是实收，合计必须等于订单最终金额。标题、日期、正文和付款节点按原件及已有明确约定录入；已读到完整约定时直接准备，无需逐项向用户再确认。缺失信息先核对相关资料，仍缺失或有歧义再询问；不得编造全款节点、占位节点、惯常比例或法律条款。正文后续上传时可留空。已有主合同请返回合同页面，不另建重复合同。只准备提案，通过 commit_proposal 按当前授权保存草稿，不批准、不签署、不归档。",JsonSerializer.SerializeToElement(definition)));
 }
 static async Task<(string Text,bool Prepared)> PrepareContract(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["orderId","date","title","externalNumber","effectiveFrom","effectiveTo","terms","payments"],"contact","counterpartySigner","counterpartySignerTitle","signingPartyId","customerId","amount","lines","ownerId");
  if(args.GetProperty("orderId").ValueKind==JsonValueKind.Null)return await PrepareRentalContract(db,requester,executor,audience,conversation,turn,running,args,guard);
  if(new[]{"customerId","amount","lines"}.Any(k=>args.TryGetProperty(k,out _)))throw new RuleViolation("订单合同继承客户、金额与明细，customerId、amount、lines 仅用于 orderId=null 的独立租赁拟稿。");
  var milestones=args.GetProperty("payments");if(milestones.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.payments","付款节点数组，例如 [{...}]",milestones);
  var milestonePosition=0;var milestonesRead=new List<AgentContractPayment>();
  foreach(var milestone in milestones.EnumerateArray())
  {
   var path=$"$.payments[{milestonePosition++}]";CheckObjectAt(milestone,path,"label","trigger","dueDate","amount");
   milestonesRead.Add(new AgentContractPayment(ReadText(milestone.GetProperty("label"),path+".label"),ReadText(milestone.GetProperty("trigger"),path+".trigger"),ReadOptionalDate(milestone.GetProperty("dueDate"),path+".dueDate"),ReadNumber(milestone.GetProperty("amount"),path+".amount")));
  }
  var signer=args.TryGetProperty("counterpartySigner",out var signerValue)&&signerValue.ValueKind!=JsonValueKind.Null?ReadText(signerValue,"$.counterpartySigner"):"";
  var signerTitle=args.TryGetProperty("counterpartySignerTitle",out var signerTitleValue)&&signerTitleValue.ValueKind!=JsonValueKind.Null?ReadText(signerTitleValue,"$.counterpartySignerTitle"):"";
  var input=new AgentContractInput{OwnerId=ReadOwner(args,guard),OrderId=ReadReference(args.GetProperty("orderId"),"$.orderId"),Date=ReadDate(args.GetProperty("date"),"$.date"),Title=ReadText(args.GetProperty("title"),"$.title"),ExternalNumber=ReadText(args.GetProperty("externalNumber"),"$.externalNumber"),EffectiveFrom=ReadOptionalDate(args.GetProperty("effectiveFrom"),"$.effectiveFrom"),EffectiveTo=ReadOptionalDate(args.GetProperty("effectiveTo"),"$.effectiveTo"),Terms=ReadText(args.GetProperty("terms"),"$.terms"),CounterpartySigner=signer,CounterpartySignerTitle=signerTitle,Payments=milestonesRead};
  if(!guard.ContractSources.Contains(input.OrderId)||!guard.Documents.Any(d=>d.Kind=="order"&&d.Id==input.OrderId&&d.Amounts))throw new RuleViolation("请先搜索并读取有权查看金额的订单明细，再准备合同提案。");
  if(input.Payments is null||input.Payments.Count>20||input.Payments.Any(p=>p is null||p.Label is null||p.Trigger is null)||new[]{input.Title,input.ExternalNumber,input.Terms}.Any(s=>s is null))throw new RuleViolation("合同提案字段或付款节点不完整。");
  var order=await SalesService.Load(db,executor,input.OrderId,true,includeAmounts:false);var access=DocumentOwners.Access(executor,input.OwnerId??order.OwnerId);
  ResourceAuthorization.For("order",order.Access).RequireAll(audience,"order.amount.read");
  ResourceAuthorization.For("contract",access).RequireAll(audience,"contract.amount.read");
  await ContactAudience(db,executor,audience,order.CustomerId,ReadContact(args));
  var draft=new ContractDraft{OwnerId=input.OwnerId,Contact=ReadContact(args),CounterpartySigner=input.CounterpartySigner??"",CounterpartySignerTitle=input.CounterpartySignerTitle??"",OrderId=input.OrderId,Date=input.Date,Title=input.Title,ExternalNumber=input.ExternalNumber,EffectiveFrom=input.EffectiveFrom,EffectiveTo=input.EffectiveTo,Terms=input.Terms,Payments=input.Payments.Select((p,i)=>new PaymentMilestone{Position=i+1,Label=p.Label,Trigger=p.Trigger,DueDate=p.DueDate,Amount=p.Amount}).ToList()};
  if(args.TryGetProperty("signingPartyId",out var partyId))draft.SigningPartyId=await ReadContractParty(db,executor,audience,partyId,guard,"$.signingPartyId");
  var preview=await ContractService.PrepareAgentDraftAsync(db,executor,draft);var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="contract";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})});
  return("已准备合同草稿与付款约定，尚未保存、批准或签署。",true);
 }
 static async Task CheckContractProposal(IWorkspace db,Actor viewer,AgentProposal proposal)
 {
  var draft=JsonSerializer.Deserialize<ContractDraft>(proposal.PayloadJson)!;if(proposal.Operation=="update"){var target=await ContractService.Load(db,viewer,draft.Id,includeAmounts:false);ResourceAuthorization.For("contract",target.Access).Require(viewer,"contract.amount.read");if(draft.ReviewedOrderVersion.HasValue){var source=await SalesService.Load(db,viewer,draft.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",source.Access).Require(viewer,"order.amount.read");}return;}
  if(draft.IndependentRental){await CustomerActivityService.ReadCustomerWithinAsync(db,viewer,draft.CustomerId);viewer.Require("product.view");}
  else{var order=await SalesService.Load(db,viewer,draft.OrderId,true,includeAmounts:false);ResourceAuthorization.For("order",order.Access).Require(viewer,"order.amount.read");}
  var access=proposal.ResultId is Guid id?(await ContractService.Load(db,viewer,id,includeAmounts:false)).Access:new(viewer.CompanyId,draft.OwnerId??proposal.ExecutorUserId!.Value);
  viewer.Require("contract.view",access);viewer.Require("contract.amount.read",access);
 }
 static async Task<(string Text,bool Prepared)> PrepareRentalContract(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  foreach(var key in new[]{"customerId","amount","lines"})if(!args.TryGetProperty(key,out _))throw new RuleViolation("独立租赁拟稿缺少 "+key+"。");
  var customer=ReadReference(args.GetProperty("customerId"),"$.customerId");if(!guard.Customers.Contains(customer))throw new RuleViolation("请先核对已查询客户。");
  foreach(var viewer in audience)await CustomerActivityService.ReadCustomerWithinAsync(db,viewer,customer);
  audience.RequireAll("product.view");
  var draft=new ContractDraft{OwnerId=ReadOwner(args,guard),IndependentRental=true,CustomerId=customer,Date=ReadDate(args.GetProperty("date"),"$.date"),Title=ReadText(args.GetProperty("title"),"$.title"),ExternalNumber=ReadText(args.GetProperty("externalNumber"),"$.externalNumber"),EffectiveFrom=ReadOptionalDate(args.GetProperty("effectiveFrom"),"$.effectiveFrom"),EffectiveTo=ReadOptionalDate(args.GetProperty("effectiveTo"),"$.effectiveTo"),Terms=ReadText(args.GetProperty("terms"),"$.terms"),Contact=ReadContact(args),Amount=args.GetProperty("amount").ValueKind==JsonValueKind.Null?null:ReadNumber(args.GetProperty("amount"),"$.amount"),Lines=[]};
  ResourceAuthorization.For("contract",DocumentOwners.Access(executor,draft.OwnerId)).RequireAll(audience,"contract.amount.read");
  foreach(var line in args.GetProperty("lines").EnumerateArray())
  {
   CheckOptional(line,["productId","specificationId","quantity"],"description");
   var product=ReadReference(line.GetProperty("productId"),"$.lines.productId");if(!guard.Products.Contains(product))throw new RuleViolation("请先核对已查询的租赁产品与 SKU。");
   draft.Lines.Add(new(){ProductId=product,SpecificationId=ReadReference(line.GetProperty("specificationId"),"$.lines.specificationId"),SpecificationVersion=ObservedSpecificationVersion(guard,product,ReadReference(line.GetProperty("specificationId"),"$.lines.specificationId")),Quantity=ReadNumber(line.GetProperty("quantity"),"$.lines.quantity"),Description=line.TryGetProperty("description",out var description)?ReadText(description,"$.lines.description"):""});
  }
  foreach(var payment in args.GetProperty("payments").EnumerateArray())
  {
   CheckObjectAt(payment,"$.payments","label","trigger","dueDate","amount");
   draft.Payments.Add(new(){Position=draft.Payments.Count+1,Label=ReadText(payment.GetProperty("label"),"$.payments.label"),Trigger=ReadText(payment.GetProperty("trigger"),"$.payments.trigger"),DueDate=ReadOptionalDate(payment.GetProperty("dueDate"),"$.payments.dueDate"),Amount=ReadNumber(payment.GetProperty("amount"),"$.payments.amount")});
  }
  if(args.TryGetProperty("counterpartySigner",out var signer))draft.CounterpartySigner=ReadText(signer,"$.counterpartySigner");
  if(args.TryGetProperty("counterpartySignerTitle",out var title))draft.CounterpartySignerTitle=ReadText(title,"$.counterpartySignerTitle");
  await ContactAudience(db,executor,audience,customer,draft.Contact);
  if(args.TryGetProperty("signingPartyId",out var party))draft.SigningPartyId=await ReadContractParty(db,executor,audience,party,guard,"$.signingPartyId");
  var preview=await ContractService.PrepareAgentDraftAsync(db,executor,draft);var payload=JsonSerializer.Serialize(draft);var previewJson=JsonSerializer.Serialize(preview);const string kind="contract";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})});
  return("已准备独立租赁合同草稿；尚未保存、批准或签署。"+(draft.Amount is null?"租金总额未填写，可稍后补充。":""),true);
 }
 static async Task<Guid> ConfirmContract(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  var draft=JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!;ContractRules.Terms(draft.Terms);AgentContractPreview preview;
  try{preview=await ContractService.PrepareAgentDraftAsync(db,a,draft);}catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var nowHash=Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)});if(nowHash!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var id=await ContractService.SaveWithinAsync(db,a,draft,p.Id);var contract=(await db.ContractAsync(a.CompanyId,id))!;if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,contract.Number);return id;
 }
}
