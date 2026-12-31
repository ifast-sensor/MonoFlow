using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 // 合同新建、修改共用主体选择契约，身份和版本取自已授权查询。
 static void AddContractPartySchema(System.Text.Json.Nodes.JsonNode properties,bool create)
 {
  properties["signingPartyId"]=JsonSerializer.SerializeToNode(new{type="string",format="uuid",description="我方签约主体 id，来自 list_signing_parties；不是客户或品牌。"+(create?"省略沿用系统默认；原件明确其他我方主体时按查询结果选择。":"省略保留合同原主体及快照；仅在明确要求更换时填写。")});
 }
 static async Task<Guid> ReadContractParty(IWorkspace db,Actor actor,IReadOnlyList<Actor> audience,JsonElement value,AgentGuard guard,string path)
 {
  var id=ReadReference(value,path);foreach(var viewer in audience)SigningPartyService.RequireRead(viewer);
  var version=ObservedVersion(guard,"signing_party",id);
  var party=await db.SigningPartyAsync(actor.CompanyId,id)??throw new RuleViolation("签约主体不存在。");
  if(!party.Active)throw new RuleViolation("签约主体已停用，请重新选择。");
  BusinessExecutor.Version(party.Version,version);return id;
 }
 static readonly string[] PartyFields=["label","active","default"];
 static readonly string[] PartyProfileFields=["name","englishName","taxNumber","address","contact","phone","email","legalRepresentative","signer","signerTitle","accountName","bankName","bankAccount","bankCode"];
 static bool CanChooseSigningParty(Actor a)=>SigningPartyService.CanRead(a)||a.Has("contract.view")&&a.Has(DocumentCorrectionService.Permission("contract"));
 static void AddSigningPartyTools(Actor a,List<AgentTool> tools)
 {
  if(CanChooseSigningParty(a))tools.Add(new("list_signing_parties","查询我方签约主体。仅有合同纠正权限时返回启用主体名称和税号；有完整资料权限时包括公司抬头、税号、联系人、签署人、收款账户、默认状态及版本。不是客户档案。search 留空浏览，按 page 分页；includeInactive=true 需业务设置权限。已有授权查询结果可复用。只读取，不更改主体或合同。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"search":{"type":"string","maxLength":100},"includeInactive":{"type":"boolean"},"page":{"type":"integer","minimum":1,"maximum":1000000}},"required":["search","includeInactive","page"]}""")));
  if(!a.Has("business.setting"))return;
  var fields=new JsonObject{["label"]=new JsonObject{["type"]="string",["maxLength"]=80},["active"]=new JsonObject{["type"]="boolean"},["default"]=new JsonObject{["type"]="boolean"}};
  var profile=new JsonObject();foreach(var field in PartyProfileFields)profile[field]=new JsonObject{["type"]="string",["maxLength"]=field=="address"?500:field=="bankCode"?40:160,["description"]=field switch{
   "name"=>"公司法定全称，必填。","englishName"=>"公司英文名称。","taxNumber"=>"纳税人识别号或统一社会信用代码。",
   "address"=>"公司地址。","contact"=>"业务联系人姓名。","phone"=>"联系电话，自由文本，可记录多个号码及其用途，没有单一号码限制。",
   "email"=>"联系邮箱。","legalRepresentative"=>"法定代表人姓名。","signer"=>"合同签署人姓名，可与法定代表人不同。","signerTitle"=>"合同签署人的职务。",
   "accountName" or "bankName" or "bankAccount" or "bankCode"=>BankFieldDescription(field),
   _=>throw new InvalidOperationException("签约主体字段缺少说明。")}};
  fields["profile"]=new JsonObject{["type"]="object",["additionalProperties"]=false,["minProperties"]=1,["properties"]=profile};
  var schema=JsonSerializer.SerializeToNode(new{type="object",additionalProperties=false,properties=new{id=new{type=new[]{"string","null"},format="uuid"},changes=new{type="object",additionalProperties=false,minProperties=1}},required=new[]{"id","changes"}})!;
  schema["properties"]!["changes"]!["properties"]=fields;
  tools.Add(new("prepare_signing_party","准备新建或维护我方签约主体提案。新建 id=null，由系统生成标识，changes 必须有 label 和 profile.name；默认启用、非默认主体。修改 id 来自 list_signing_parties，changes 仅填明确变更，profile 也逐字段合并；省略保留，空字符串清空文本。可设默认、停用或修改签署人及收款信息；设为默认会取消原默认，停用默认主体须同时 default=false。不猜公司、银行或签署资料；不删除历史主体，不修改已有合同的主体快照。通过 commit_proposal 按会话授权提交，可用于 prepare_operations。",JsonSerializer.SerializeToElement(schema)));
 }
 static async Task<(string Text,bool Prepared)> QuerySigningParties(IWorkspace db,Actor requester,IReadOnlyList<Actor> audience,Guid conversation,JsonElement args,AgentGuard guard,bool persist)
 {
  CheckObject(args,"search","includeInactive","page");var inactive=args.GetProperty("includeInactive").GetBoolean();var full=audience.All(SigningPartyService.CanRead);
  foreach(var viewer in audience)if(inactive||!CanChooseSigningParty(viewer))SigningPartyService.RequireRead(viewer,inactive);
  var search=ReadText(args.GetProperty("search"),"$.search").Trim();Rules.Length(search,100);var page=(int)ReadInteger(args.GetProperty("page"),"$.page");if(page is <1 or >1000000)throw new RuleViolation("页码无效。");
  var all=(await db.SigningPartiesAsync(requester.CompanyId,inactive)).Where(p=>search.Length==0||p.Label.Contains(search,StringComparison.OrdinalIgnoreCase)||p.Profile.Name.Contains(search,StringComparison.OrdinalIgnoreCase)||p.Profile.EnglishName.Contains(search,StringComparison.OrdinalIgnoreCase)||p.Profile.TaxNumber.Contains(search,StringComparison.OrdinalIgnoreCase)).ToArray();
  var items=all.Skip((page-1)*20).Take(20).ToArray();foreach(var p in items)guard.MasterEdits[(full?"signing_party/":"signing_party_choice/")+p.Id]=p.Version;
  if(persist)await db.UpdateAgentGuardAsync(requester,conversation,guard);
  if(!full)return(JsonSerializer.Serialize(new{total=all.Length,page,pageSize=20,items=items.Select(ContractCorrectionChoice.From)},ContextJson),false);
  return(JsonSerializer.Serialize(new{total=all.Length,page,pageSize=20,items=items.Select(p=>new{p.Id,p.Version,p.Label,p.Active,p.Default,profile=p.Profile})},ContextJson),false);
 }
 static async Task<(string Text,bool Prepared)> PrepareSigningParty(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"id","changes");audience.RequireAll("business.setting");
  var id=args.GetProperty("id");SigningParty party;
  if(id.ValueKind==JsonValueKind.Null)party=new();
  else{var key=ReadReference(id,"$.id");var version=ObservedVersion(guard,"signing_party",key);party=await db.SigningPartyAsync(executor.CompanyId,key)??throw new RuleViolation("签约主体不存在。");BusinessExecutor.Version(party.Version,version);}
  var changes=args.GetProperty("changes");if(changes.ValueKind!=JsonValueKind.Object||!changes.EnumerateObject().Any())throw new RuleViolation("请选择需要变更的字段。");
  var scalar=new JsonObject();foreach(var field in changes.EnumerateObject()){
   if(field.Name=="profile"){var profile=party.Profile;AgentMaintenanceService.Patch(profile,field.Value,PartyProfileFields);party.Profile=profile;}
   else scalar[field.Name]=JsonNode.Parse(field.Value.GetRawText());
  }
  if(scalar.Count>0)AgentMaintenanceService.Patch(party,JsonSerializer.SerializeToElement(scalar),PartyFields);
  var preview=await SigningPartyPreview(db,executor,party);var operation=party.Version==0?"create":"update";
  var payload=JsonSerializer.Serialize(party);var json=JsonSerializer.Serialize(preview);const string kind="signing_party";
  var hash=operation=="create"?Hash(new{Kind=kind,Payload=payload,Preview=json}):Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json});
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=hash});
  return("签约主体变更已准备，尚未保存。",true);
 }
 static async Task<AgentMaintenancePreview> SigningPartyPreview(IWorkspace db,Actor actor,SigningParty party)
 {
  SigningPartyService.Validate(actor,party);var old=await db.SigningPartyAsync(actor.CompanyId,party.Id);BusinessExecutor.Version(old?.Version??0,party.Version);
  var currentDefault=(await db.SigningPartiesAsync(actor.CompanyId,true)).SingleOrDefault(p=>p.Default);
  object? Default(SigningParty? p)=>p is null?null:new{p.Id,p.Version,p.Label};
  object Snapshot(SigningParty p,object? selected)=>new{p.Label,p.Active,p.Default,profile=p.Profile,defaultParty=selected};
  var nextDefault=party.Default?party:currentDefault?.Id==party.Id?null:currentDefault;
  return new("signing_party",party.Version==0?"create":"update",party.Id,party.Version,party.Label,JsonSerializer.SerializeToElement(old is null?new{defaultParty=Default(currentDefault)}:Snapshot(old,Default(currentDefault)),ContextJson),JsonSerializer.SerializeToElement(Snapshot(party,Default(nextDefault)),ContextJson));
 }
 static Task ReadSigningPartyProposal(IWorkspace db,Actor actor,AgentProposal p){actor.Require("business.setting");return Task.CompletedTask;}
 static async Task<Guid> ConfirmSigningParty(IWorkspace db,Actor actor,AgentProposal p,bool record)
 {
  var party=JsonSerializer.Deserialize<SigningParty>(p.PayloadJson)!;var preview=await SigningPartyPreview(db,actor,party);var json=JsonSerializer.Serialize(preview);
  var hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=json}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json});
  if(hash!=p.Hash){if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"superseded");return Guid.Empty;}
  var id=await SigningPartyService.SaveWithinAsync(db,actor,party,p.Id);if(record)await db.ChangeAgentProposalAsync(actor,p.Id,"confirmed",id,party.Label);return id;
 }
}
