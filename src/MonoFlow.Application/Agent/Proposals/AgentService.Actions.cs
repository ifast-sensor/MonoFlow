using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddActionTool(Actor actor,List<AgentTool> tools)
 {
  if(!DocumentActionCatalog.CanPrepare(actor))return;
  const string schema="""
  {"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order","contract","shipment"]},"id":{"type":"string","description":"使用目标单据详情的 UUID，组合内可引用创建步骤的 id"},"action":{"type":"string","description":"使用目标详情或预演 afterSteps 中 availableActions 返回的 code；不得猜测业务动作，action 不是工具名"},"transition":{"type":["string","null"],"description":"使用 availableActions 返回的 key；同动作有多个流转时必填"},"checked":{"type":"boolean","description":"用户明确核对业务影响时才填 true，合同归档须已收齐且用户明确确认结清。归档意愿本身不代表结清。"},"quantities":{"type":"object","additionalProperties":{"type":"number"},"description":"动作要求填写数量时，使用详情或剩余量查询返回的行 UUID"},"note":{"type":"string","description":"复核说明、客户接受依据或签收人；无此要求省略或填空字符串，不补造事实"},"date":{"type":["string","null"],"format":"date","minLength":10,"maxLength":10,"description":"实际签署、发货、签收日期 yyyy-MM-dd，可来自用户明确说明或已读取原件中明确记载的对应事实，无需用户重复口述。签署日期不能用制单日期、交期或上传时间代替；双方日期不同须结合原文核对签署完成日，有歧义再询问。不需要日期的动作省略或填 JSON null，不接受空字符串"},"fileId":{"type":["string","null"],"description":"仅当详情 requiredFields/actionMaterials 要求凭据、或用户明确要求登记回单时填写：使用详情附件清单返回的附件 UUID、同一组合内附件步骤的 {\"$ref\":\"步骤key.id\"}，或本会话已确认附件步骤返回的附件 id；单独准备的待确认上传不能引用。签收默认不需要回单，省略即可。合同签署填当前版本签署件；普通合同归档须核实款项结清，checked 仅在用户明确确认结清时填写。合同批准在本版本有多个正文或条款为空时填其中一份批准正文；合同解除填当前版本解除依据；其他情况省略或填 null，不补造凭据"}},"required":["kind","id","action"]}
  """;
  tools.Add(new("prepare_business_action","为当前单据准备审核、签署、发货、签收、退回或归档等操作的确认卡，提交前不改变单据。最小参数只需 kind、id、action；note、date、fileId 仅在动作需要时填写，否则省略。从目标单据详情或组合预演 afterSteps 中该单据最近一步的 availableActions 取 action 的 code 和 transition 的 key，不照搬其他单据动作；系统检查阶段、角色、条件、数据范围和真实业务规则。审核或退回只推进配置阶段；签署、发货、签收等需要日期的动作填有依据的事实日期，日期来源遵循 date 字段说明；只有详情 requiredFields/actionMaterials 明确要求凭据、或用户明确要求登记回单时，才用 fileId 指定原件（已有附件清单或同一组合内的附件步骤；单独待确认的上传不能引用）。签收本身只需 date 和 note，回单不是必需，不要为每次签收上传或关联回单；"+BusinessAgentQueries.ContractOrderApproval+"合同批准在本版本有多个正文或条款为空时需要指定批准正文，合同解除需要指定当前版本的解除依据。需要的材料由详情返回的 requiredFields 和 actionMaterials 指明，不补造事实。提交时重新校验单据与流程版本；后续动作可在组合中追加。",JsonDocument.Parse(schema).RootElement.Clone()));
 }
 static async Task<(string Text,bool Prepared)> PrepareAction(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,AgentConversation conversation,AgentTurn running,JsonElement args)
 {
  if(!(await db.AgentPolicyAsync(executor.CompanyId)).EnableStateActions)throw new RuleViolation("当前部署尚未开放小易正式状态动作。");
  var guard=JsonSerializer.Deserialize<AgentGuard>(conversation.GuardJson)!;
  CheckOptional(args,["kind","id","action"],"transition","checked","quantities","note","date","fileId");var kind=ReadText(args.GetProperty("kind"),"$.kind");var id=ReadReference(args.GetProperty("id"),"$.id");var version=ObservedVersion(guard,kind,id);
  var note=args.TryGetProperty("note",out var noteValue)&&noteValue.ValueKind!=JsonValueKind.Null?ReadText(noteValue,"$.note"):"";
  var date=args.TryGetProperty("date",out var dateValue)&&dateValue.ValueKind!=JsonValueKind.Null?ReadOptionalDate(dateValue,"$.date"):null;
  var fileId=args.TryGetProperty("fileId",out var fileValue)&&fileValue.ValueKind!=JsonValueKind.Null?ReadOptionalId(fileValue,"$.fileId"):null;
  var quantities=new Dictionary<Guid,decimal>();
  if(args.TryGetProperty("quantities",out var quantityNode)&&quantityNode.ValueKind!=JsonValueKind.Null)
  {
   if(quantityNode.ValueKind!=JsonValueKind.Object)throw ArgumentError("$.quantities","以行 UUID 为键、数量为数字的对象，例如 {\"行 UUID\":2}；不需要数量时省略该键",quantityNode);
   foreach(var entry in quantityNode.EnumerateObject())quantities[ReadReference(JsonSerializer.SerializeToElement(entry.Name),$"$.quantities.{entry.Name}")]=ReadNumber(entry.Value,$"$.quantities.{entry.Name}");
  }
  var input=new AgentBusinessAction(kind,id,version,ReadText(args.GetProperty("action"),"$.action"),note,date,fileId){Transition=args.TryGetProperty("transition",out var transition)&&transition.ValueKind!=JsonValueKind.Null?ReadText(transition,"$.transition"):null,Checked=args.TryGetProperty("checked",out var checkedValue)&&ReadBoolean(checkedValue,"$.checked"),Quantities=quantities};
  foreach(var viewer in audience)await ActionRead(db,viewer,input);
  var preview=await PrepareActionPreview(db,executor,input);var payload=JsonSerializer.Serialize(input);var previewJson=JsonSerializer.Serialize(preview);
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation.Id,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation="action",PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Operation="action",Payload=payload,Preview=previewJson})});
  return("状态动作已准备；业务状态和数量尚未改变。",true);
 }
 static async Task<(ResourceAccess Access,string Number,long Version,string Status,long? OrderVersion)> ActionRead(IWorkspace db,Actor a,AgentBusinessAction input)
 {
  if(input.Kind=="shipment"){var s=await ShipmentService.Load(db,a,input.Id);var version=s.OrderId is Guid oid?(await db.OrderAsync(a.CompanyId,oid,false))?.Version:s.LoanId is Guid lid?(await db.LoanAsync(a.CompanyId,lid))?.Version:null;return(s.Access,s.Number,s.Version,s.Status,version);}
  if(input.Kind=="contract"){var c=await ContractService.Load(db,a,input.Id,includeAmounts:false);ResourceAuthorization.For("contract",c.Access).Require(a,"contract.amount.read");if(c.IndependentDraft)return(c.Access,c.Number,c.Version,c.Status,0);var o=await db.OrderAsync(a.CompanyId,ContractService.SourceOrder(c),false)??throw new RuleViolation("订单不存在。");return(c.Access,c.Number,c.Version,c.Status,o.Version);}
  if(input.Kind is not("quotation" or "order"))throw new RuleViolation("状态动作类型无效。");var d=await SalesService.Load(db,a,input.Id,input.Kind=="order",includeAmounts:false);a.Require(input.Kind+".amount.read",d.Access);return(d.Access,d.Number,d.Version,d.Status,null);
 }
 internal static async Task<AgentActionPreview> PrepareActionPreview(IWorkspace db,Actor executor,AgentBusinessAction input)
 {
  await ActionRead(db,executor,input);
  var shared=await DocumentActionService.PreviewWithinAsync(db,executor,new(input.Kind,input.Id,input.Version,Guid.NewGuid(),input.Transition??input.Action,input.Note,input.Date,input.FileId){Checked=input.Checked,Quantities=input.Quantities});
  return new(input.Kind,input.Id,shared.Number,shared.Version,shared.Action,shared.Before,shared.After,input.Note,input.Date,input.FileId,shared.OrderVersion,shared.Effect)
  {Title=shared.Title,CustomerName=shared.CustomerName,LoanVersion=shared.LoanVersion,OrderId=shared.OrderId,LoanId=shared.LoanId,ActionLabel=shared.ActionLabel,Transition=shared.Transition,DefinitionId=shared.DefinitionId,FlowVersion=shared.FlowVersion,FromStage=shared.FromStage,ToStage=shared.ToStage,EvidenceName=shared.EvidenceName,EvidenceHash=shared.EvidenceHash,Quantities=shared.Quantities};
 }
 static Task CheckActionProposal(IWorkspace db,Actor viewer,AgentProposal p)=>ActionRead(db,viewer,JsonSerializer.Deserialize<AgentBusinessAction>(p.PayloadJson)!);
 static async Task<Guid> ConfirmAction(IWorkspace db,Actor executor,AgentProposal p,bool record=true)
 {
  if(!(await db.AgentPolicyAsync(executor.CompanyId)).EnableStateActions)throw new RuleViolation("当前部署尚未开放小易正式状态动作。");
  var input=JsonSerializer.Deserialize<AgentBusinessAction>(p.PayloadJson)!;var preview=await PrepareActionPreview(db,executor,input);
  if(Hash(new{Kind=p.Kind,Operation="action",Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(executor,p.Id,"superseded");return Guid.Empty;}
  var id=await DocumentActionService.ExecuteWithinAsync(db,executor,new(input.Kind,input.Id,input.Version,p.Id,preview.Transition,input.Note,input.Date,input.FileId){DefinitionId=preview.DefinitionId,FlowVersion=preview.FlowVersion,Checked=input.Checked,Quantities=input.Quantities});
  if(record)await db.ChangeAgentProposalAsync(executor,p.Id,"confirmed",id,preview.Number);return id;
 }
}
