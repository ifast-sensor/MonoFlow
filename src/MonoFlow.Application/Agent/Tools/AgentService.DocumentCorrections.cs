using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 const string DocumentCorrectionHelp=" correction=true 用于使系统记录符合原件或用户确认的真实事实：可纠正单据 date 和 lineChanges 中的产品/SKU、定制规格、说明、分组、数量、价格与税率，reason 必填、basis 可选；省略字段保持。根据完整上下文自行区分录入错误与实际改约定、换货、退货；不清楚时询问，不按关键词强制路由。先读取原单；换产品/SKU或定制规格时须查询目标 SKU，同时提供 productId 和 specificationId。日期只作用于当前单据，范围为 2000-01-01 至今天，并核对既有交期及履约日期；不改系统单据编号、签署或实际发货/签收日期。订单与当前关联合同的商业明细一起核对；发货数量只纠正本发货单并校验履约。须有每张受影响单据的 recording.correct 独立纠正权限及相应数据范围；普通 write 维护权限不授权纠正，纠正金额还须能查看每张受影响订单和合同的金额，历史合同可按原件纠正资料及明细，约定总额独立保存，人工确认全部关联差异后保存；签署原件和历史版本保持。已关闭订单不得产生新的待交付量，数量须覆盖既有履约；独立约定金额或固定付款计划不一致时，从合同入口用 changes.payments 一并提交已核对的完整付款节点，不自动分配差额。订单、合同及租借可通过 lineChanges[].operation=add/remove 纠正漏录或多录行；add 不传 lineId，remove 仅传原 lineId；有履约或历史引用的行不可删除，发货单保留原行。历史合同归档的明细归当前合同所有：数量必填，价格未知可省略并显示“未记录”，单价、税率和减免按原件逐项补录，未知项留空，不推算缺少依据的金额；归档金额和付款计划独立保存，不按明细重算，也不改原件，可删除最后一行；不创建订单，不触发发货、审批或签署。";
 static bool CanOfferDocumentUpdate(Actor actor,string kind)=>actor.Has(kind+".view")&&(actor.Has(kind+".write")||actor.Has(DocumentCorrectionService.Permission(kind)));
 // 纠正日期等非金额字段只需读取当前详情；普通商业修改仍要求核对金额。
 static void RememberCorrectionVersion(AgentGuard guard,string kind,Guid id,long version)=>guard.MasterEdits["recording_"+kind+"/"+id]=version;
 static bool CorrectionRequested(JsonElement args)=>args.TryGetProperty("correction",out var value)&&value.ValueKind==JsonValueKind.True;
 public static bool IsDocumentCorrection(AgentProposal p)
 {
  if(string.IsNullOrWhiteSpace(p.PayloadJson)||p.Operation!="update"||p.Kind is not("order" or "contract" or "shipment" or "loan"))return false;
  using var json=JsonDocument.Parse(p.PayloadJson);return json.RootElement.TryGetProperty(nameof(DocumentCorrectionInput.RecordingCorrection),out var value)&&value.ValueKind==JsonValueKind.True;
 }

 static void AddDocumentCorrectionSchema(JsonNode definition,string kind)
 {
  var root=definition["properties"]!.AsObject();var ordinary=root["changes"]!.DeepClone();
  JsonNode Field(string json)=>JsonNode.Parse(json)!;
  var lineFields=new JsonObject{
   ["lineId"]=Field("""{"type":"string","format":"uuid"}"""),
   ["operation"]=Field(kind=="shipment"?"""{"type":"string","enum":["update"]}""":"""{"type":"string","enum":["update","add","remove"]}"""),
   ["productId"]=Field("""{"type":"string","format":"uuid"}"""),["specificationId"]=Field("""{"type":"string","format":"uuid"}"""),
   ["customSpecifications"]=CustomSpecificationsSchema(),["quantity"]=Field("""{"type":"number","exclusiveMinimum":0}""")};
  lineFields["customSpecifications"]!["description"]+=" 提供时提交最终完整定制属性列表，省略保持每张关联单据的原定制项。";
  if(kind is "order" or "contract"){
   foreach(var name in new[]{"unitPrice","grossUnitPrice","discountPercent","taxRate"})lineFields[name]=Field("""{"type":"number","minimum":0,"description":"最终值；含税与未税单价只填一种，省略保持；历史合同归档可留空表示价格未记录"}""");
   lineFields["description"]=Field("""{"type":"string","maxLength":2000}""");
  }
  if(kind=="contract")lineFields["clearFields"]=Field("""{"type":"array","minItems":1,"uniqueItems":true,"items":{"type":"string","enum":["price","taxRate","discountPercent"]},"description":"仅已有历史合同标的：将确实误录的指定字段恢复为未记录；省略保留。"}""");
  if(kind!="loan")lineFields["groupName"]=Field("""{"type":"string","maxLength":80}""");
  var line=new JsonObject{["type"]="object",["additionalProperties"]=false,["properties"]=lineFields,["required"]=new JsonArray("lineId")};
  if(kind!="shipment"){
   // Separate add/remove/update contracts; positions never substitute for existing line IDs.
   line["required"]=new JsonArray();
   line["if"]=Field("""{"required":["operation"],"properties":{"operation":{"enum":["add"]}}}""");
   line["then"]=Field("""{"required":["productId","specificationId","quantity"],"properties":{"lineId":false}}""");
   var removeFields=new JsonObject();foreach(var field in lineFields)if(field.Key is not("lineId" or "operation"))removeFields[field.Key]=false;
   line["else"]=new JsonObject{["required"]=new JsonArray("lineId"),["if"]=Field("""{"required":["operation"],"properties":{"operation":{"enum":["remove"]}}}"""),["then"]=new JsonObject{["properties"]=removeFields}};
  }
  line["dependentRequired"]=Field("""{"productId":["specificationId"],"specificationId":["productId"],"customSpecifications":["productId","specificationId"]}""");
  lineFields["customSpecifications"]!["description"]+=" 同时提供已查询的 productId 和 specificationId。";
  var correctionFields=new JsonObject{
   ["date"]=Field("""{"type":"string","format":"date","description":"纠正当前单据业务日期；不改编号及签署/发货/签收日期"}"""),
   ["lineChanges"]=new JsonObject{["type"]="array",["minItems"]=1,["items"]=line,["description"]="仅列待纠正行；新增不传lineId，修改/删除须有原lineId。普通商业新增行须明确价格、税率、减免；历史合同归档新增行只需数量，价格未知省略，单价、税率和减免按原件逐项补录，未知项留空，不推算缺少依据的金额。省略其他字段保持原值。"}};
  if(kind=="contract"){
   correctionFields["ownerId"]=Field("""{"type":"string","format":"uuid","description":"合同负责人录错时，从 search_people 选择本公司启用的同事；仅改本合同"}""");
   correctionFields["externalNumber"]=ordinary["properties"]!["externalNumber"]!.DeepClone();
   AddContractPartySchema(correctionFields,false);
   var payments=ordinary["properties"]!["payments"]!.DeepClone();payments["minItems"]=1;
   payments["items"]!["properties"]!["percentage"]=Field("""{"type":"number","exclusiveMinimum":0,"maximum":100,"description":"比例付款时每个节点均填写且合计100；固定金额节点省略"}""");correctionFields["payments"]=payments;
  }
  var correction=new JsonObject{["type"]="object",["additionalProperties"]=false,["minProperties"]=1,["properties"]=correctionFields};
  root["correction"]=Field(kind=="loan"?"""{"type":"boolean","enum":[true]}""":"""{"type":"boolean","description":"true为录入纠正；省略或false为普通修改"}""");
  root["reason"]??=Field("""{"type":"string","minLength":1,"maxLength":1000,"description":"录入纠正必填：用户要求的修改原因"}""");
  root["basis"]??=Field("""{"type":"string","minLength":1,"maxLength":2000,"description":"原件位置或用户确认依据，可选，不臆造"}""");
  if(kind=="loan"){root["changes"]=correction;return;}
  // Keep root fields discoverable; conditional schemas strictly narrow each execution mode.
  foreach(var field in correctionFields)root["changes"]!["properties"]![field.Key]=field.Value!.DeepClone();
  if(ordinary["properties"]?["lineChanges"] is not null)root["changes"]!["properties"]!["lineChanges"]!["items"]!.AsObject().Remove("dependentRequired");
  if(kind=="contract")root["changes"]!["properties"]!["payments"]!["minItems"]=0; // The common schema is the union; correction narrows it to a non-empty plan.
  definition["if"]=Field("""{"required":["correction"],"properties":{"correction":{"enum":[true]}}}""");
  definition["then"]=new JsonObject{["required"]=new JsonArray("reason"),["properties"]=new JsonObject{["changes"]=correction}};
  var ordinaryFields=new JsonObject{["changes"]=ordinary};if(kind!="order"){ordinaryFields["reason"]=false;ordinaryFields["basis"]=false;}
  definition["else"]=new JsonObject{["properties"]=ordinaryFields};
 }
 static async Task<(string Text,bool Prepared)> PrepareDocumentCorrection(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,Guid turn,AgentTurn running,JsonElement args,AgentGuard guard,string kind,string idField)
 {
  if(!CorrectionRequested(args))throw new RuleViolation("请用 correction=true 明确录入纠正模式。");
  CheckOptional(args,[idField,"changes","correction","reason"],"basis");
  var id=ReadReference(args.GetProperty(idField),"$."+idField);var version=ObservedVersion(guard,"recording_"+kind,id);
  var changes=args.GetProperty("changes");CheckOptional(changes,[],"date","lineChanges","payments","ownerId","signingPartyId","externalNumber","contact");
  var input=new DocumentCorrectionInput{Kind=kind,Id=id,Version=version,Reason=ReadText(args.GetProperty("reason"),"$.reason"),Basis=args.TryGetProperty("basis",out var basis)?ReadText(basis,"$.basis"):""};
  if(changes.TryGetProperty("contact",out var contact)){
   CheckOptional(contact,[],"name","phone","email");
   input.Contact=new(OptionalText(contact,"name"),OptionalText(contact,"phone"),OptionalText(contact,"email"));
  }
  if(changes.TryGetProperty("externalNumber",out var number))input.ExternalNumber=ReadText(number,"$.changes.externalNumber");
  if(changes.TryGetProperty("ownerId",out var owner)){
   input.OwnerId=ReadReference(owner,"$.changes.ownerId");
   if(!guard.People.Contains(input.OwnerId.Value))throw new RuleViolation("请先搜索并选择合同负责人。");
  }
  if(changes.TryGetProperty("signingPartyId",out var party)){
   var partyId=ReadReference(party,"$.changes.signingPartyId");
   var observed=guard.MasterEdits.GetValueOrDefault("signing_party_choice/"+partyId);
   if(observed==0)observed=ObservedVersion(guard,"signing_party",partyId);
   var selected=await db.SigningPartyAsync(executor.CompanyId,partyId)??throw new RuleViolation("签约主体不存在。");
   BusinessExecutor.Version(selected.Version,observed);
   input.SigningPartyId=partyId;
  }
  if(changes.TryGetProperty("payments",out var payments)){
   if(kind!="contract"||payments.ValueKind!=JsonValueKind.Array)throw new RuleViolation("付款节点仅可随合同明细金额一起纠正。");
   input.Payments=[];foreach(var payment in payments.EnumerateArray()){
    CheckOptional(payment,["label","trigger","dueDate","amount"],"percentage");
    input.Payments.Add(new(){Position=input.Payments.Count+1,Label=ReadText(payment.GetProperty("label"),"$.changes.payments[].label"),Trigger=ReadText(payment.GetProperty("trigger"),"$.changes.payments[].trigger"),DueDate=payment.GetProperty("dueDate").ValueKind==JsonValueKind.Null?null:ReadDate(payment.GetProperty("dueDate"),"$.changes.payments[].dueDate"),Amount=ReadNumber(payment.GetProperty("amount"),"$.changes.payments[].amount"),Percentage=CorrectionNumber(payment,"percentage")});
   }
  }
  if(changes.TryGetProperty("date",out var date))input.Date=ReadDate(date,"$.changes.date");
  if(changes.TryGetProperty("lineChanges",out var raw)){
   if(raw.ValueKind!=JsonValueKind.Array)throw new RuleViolation("lineChanges 须为明细数组。");
   foreach(var line in raw.EnumerateArray()){
    CheckOptional(line,[],"lineId","operation","productId","specificationId","customSpecifications","quantity","unitPrice","grossUnitPrice","taxRate","discountPercent","description","groupName","clearFields");
    var action=line.TryGetProperty("operation",out var operationValue)?ReadText(operationValue,"$.changes.lineChanges[].operation"):"update";
    if(action is not("add" or "remove" or "update"))throw new RuleViolation("明细纠正操作无效。");
    if(action=="add"&&line.TryGetProperty("lineId",out _))throw new RuleViolation("新增明细不传 lineId，由系统生成。");
    var edit=new DocumentCorrectionEdit{Add=action=="add",Remove=action=="remove",LineId=action=="add"?Guid.NewGuid():line.TryGetProperty("lineId",out var lineId)?ReadReference(lineId,"$.changes.lineChanges[].lineId"):throw new RuleViolation("修改或删除须提供原明细 lineId。")};
    if(line.TryGetProperty("productId",out var product)||line.TryGetProperty("specificationId",out _)||line.TryGetProperty("customSpecifications",out _)){
     if(product.ValueKind!=JsonValueKind.String||!line.TryGetProperty("specificationId",out var skuValue))throw new RuleViolation("纠正产品、SKU 或定制规格时同时提供已查询的 productId 和 specificationId。");
     edit.ProductId=ReadReference(product,"$.changes.lineChanges[].productId");edit.SpecificationId=ReadReference(skuValue,"$.changes.lineChanges[].specificationId");
     if(!guard.Products.Contains(edit.ProductId))throw new RuleViolation("请先查询目标产品及 SKU。");
     edit.SpecificationVersion=ObservedSpecificationVersion(guard,edit.ProductId,edit.SpecificationId);
    }
    if(line.TryGetProperty("customSpecifications",out var custom)){edit.ReplaceCustomization=true;edit.CustomSpecifications=ReadCustomSpecifications(custom,"$.changes.lineChanges[].customSpecifications");}
    if(line.TryGetProperty("clearFields",out var clear)){
     if(clear.ValueKind!=JsonValueKind.Array)throw new RuleViolation("clearFields 须为字段名称数组。");
     edit.ClearFields=clear.EnumerateArray().Select(field=>ReadText(field,"$.changes.lineChanges[].clearFields[]")).ToArray();
    }
    edit.Quantity=CorrectionNumber(line,"quantity");edit.UnitPrice=CorrectionNumber(line,"unitPrice");edit.GrossUnitPrice=CorrectionNumber(line,"grossUnitPrice");edit.TaxRate=CorrectionNumber(line,"taxRate");edit.DiscountPercent=CorrectionNumber(line,"discountPercent");
    if(line.TryGetProperty("description",out var description))edit.Description=ReadText(description,"$.changes.lineChanges[].description");
    if(line.TryGetProperty("groupName",out var group))edit.GroupName=ReadText(group,"$.changes.lineChanges[].groupName");
    input.Lines.Add(edit);
   }
  }
  var preview=await DocumentCorrectionService.PrepareAsync(db,executor,input);foreach(var viewer in audience)await DocumentCorrectionService.ReadPreviewAsync(db,viewer,preview);
  var payload=JsonSerializer.Serialize(input);var json=JsonSerializer.Serialize(preview);const string operation="update";
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json})});
  return("已准备录入纠正，请核对全部关联单据的变更内容和纠正原因后确认；尚未修改业务数据。",true);
 }
 static decimal? CorrectionNumber(JsonElement line,string key){if(!line.TryGetProperty(key,out var value))return null;if(value.ValueKind!=JsonValueKind.Number||!value.TryGetDecimal(out var number))throw new RuleViolation(key+" 须为有效数字。");return number;}
 static readonly ProposalHandler DocumentCorrectionHandler=new(typeof(DocumentCorrectionPreview),async(db,a,p)=>await DocumentCorrectionService.PrepareAsync(db,a,JsonSerializer.Deserialize<DocumentCorrectionInput>(p.PayloadJson)!),ReadDocumentCorrection,ConfirmDocumentCorrection);
 static Task ReadDocumentCorrection(IWorkspace db,Actor a,AgentProposal p)=>DocumentCorrectionService.ReadPreviewAsync(db,a,JsonSerializer.Deserialize<DocumentCorrectionPreview>(p.PreviewJson)!);
 static async Task<Guid> ConfirmDocumentCorrection(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<DocumentCorrectionInput>(p.PayloadJson)!;DocumentCorrectionPreview preview;
  try{preview=await DocumentCorrectionService.PrepareAsync(db,a,input,saving:true);}catch(RuleViolation ex)when(IsInvalidProposalPreview(ex)){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  if(Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  await db.SaveDocumentCorrectionAsync(a,input,preview);if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",input.Id,preview.Number);return input.Id;
 }
}
