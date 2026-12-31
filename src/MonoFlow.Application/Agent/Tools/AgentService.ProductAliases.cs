using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 sealed class ProductAliasInput
 {
  public Guid Id { get; set; } = Guid.NewGuid();
  public Guid? ProductId { get; set; }
  public long Version { get; set; }
  public long ProductVersion { get; set; }
  public string Term { get; set; } = "";
  public string Source { get; set; } = "";
  public string Reason { get; set; } = "";
  public bool AcknowledgeAmbiguity { get; set; }
 }
 static void AddProductAliasTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("product.view"))return;
  if(a.Has("product.alias.submit"))tools.Add(new("prepare_product_alias_submission","准备提交产品别名/客户叫法，term 是叫法，source 是实际来源或使用场景。productId 使用查询得到的型号 id，未确定型号可填 null。新建型号须先保存后再提交别名；同一提案中尚未保存的型号不能作为 productId。提交后为 pending，尚未成为生效别名；返回版本属于叫法提交，不可推断型号版本已变化；审核批准后才参与产品识别。标识由系统生成。通过 commit_proposal 按会话授权保存，支持 prepare_operations。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"productId":{"type":["string","null"],"format":"uuid"},"term":{"type":"string","minLength":1,"maxLength":100},"source":{"type":"string","minLength":1,"maxLength":500}},"required":["productId","term","source"]}""")));
  if(!a.Has("product.alias.review"))return;
  tools.Add(new("prepare_product_alias_review","准备审核一条 pending 叫法提交。submissionId 来自 list_product_aliases 或组合前项返回的 id；approve=true 批准，productId 必须是明确的启用型号；approve=false 拒绝，productId=null。reason 记录审核依据。acknowledgeAmbiguity=true 明确保留同名多型号候选，不覆盖其他型号别名，也不自动确定 SKU；否则冲突会阻止批准。批准也可重新启用此前停用的同一别名。通过 commit_proposal 按会话授权保存，支持 prepare_operations，提交和审核仍分别校验权限。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"submissionId":{"type":"string","format":"uuid"},"approve":{"type":"boolean"},"productId":{"type":["string","null"],"format":"uuid"},"reason":{"type":"string","minLength":1,"maxLength":500},"acknowledgeAmbiguity":{"type":"boolean"}},"required":["submissionId","approve","productId","reason","acknowledgeAmbiguity"]}""")));
  tools.Add(new("prepare_product_alias_disable","准备停用指定型号的一个生效别名。productId、term 来自授权查询结果，reason 记录停用原因。停用后该别名不再用于识别这个型号，保留提交、审核及历史单据；不删除型号或其他型号的同名别名。更正叫法可提交新叫法并停用旧别名，是否组合处理由当前需求决定。通过 commit_proposal 按会话授权保存，支持 prepare_operations。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"productId":{"type":"string","format":"uuid"},"term":{"type":"string","minLength":1,"maxLength":100},"reason":{"type":"string","minLength":1,"maxLength":500}},"required":["productId","term","reason"]}""")));
 }
 static void RequireAliasRead(Actor actor,Guid? product){actor.Require("product.view");if(product is null)actor.Require("product.alias.review");}
 internal static async Task<(string Text,bool Prepared)> QueryProductAliases(IWorkspace db,Actor actor,IReadOnlyList<Actor> audience,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"productId","status","search","page");var product=args.GetProperty("productId");var query=new AliasQuery{ProductId=product.ValueKind==JsonValueKind.Null?null:ReadReference(product,"$.productId"),Status=ReadText(args.GetProperty("status"),"$.status"),Search=ReadText(args.GetProperty("search"),"$.search"),Page=(int)ReadInteger(args.GetProperty("page"),"$.page")};query.Validate();
  foreach(var viewer in audience)RequireAliasRead(viewer,query.ProductId);
  var result=await db.AliasPageAsync(actor.CompanyId,query);
  if(query.ProductId is null)guard.MasterEdits["alias_queue"]=0;
  foreach(var s in result.Items)guard.MasterEdits["product_alias/"+s.Id]=s.Version;
  var products=new List<object>();
  foreach(var id in result.Items.Select(s=>s.ProductId).Append(query.ProductId).OfType<Guid>().Distinct()){
   var p=await db.ProductAsync(actor.CompanyId,id,false)??throw new RuleViolation("型号不存在。");RememberSpecifications(guard,id,p.Version,[]);
   products.Add(new{p.Id,p.Code,p.Name,p.Version,p.Active,activeAliases=p.Aliases});
  }

  return(JsonSerializer.Serialize(new{result.Items,result.Total,result.Page,result.PageSize,products},ContextJson),false);
 }
 static async Task<(string Text,bool Prepared)> PrepareProductAlias(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn turn,string tool,JsonElement args,AgentGuard guard)
 {
  var input=new ProductAliasInput();string operation;
  if(tool=="prepare_product_alias_review"){
   CheckObject(args,"submissionId","approve","productId","reason","acknowledgeAmbiguity");input.Id=ReadReference(args.GetProperty("submissionId"),"$.submissionId");input.Version=ObservedVersion(guard,"product_alias",input.Id);
   var s=await db.AliasSubmissionAsync(executor.CompanyId,input.Id)??throw new RuleViolation("叫法提交不存在。");BusinessExecutor.Version(s.Version,input.Version);input.Term=s.Term;input.Source=s.Source;
   foreach(var viewer in audience)RequireAliasRead(viewer,s.ProductId);
   operation=ReadBoolean(args.GetProperty("approve"),"$.approve")?"approve":"reject";input.Reason=ReadText(args.GetProperty("reason"),"$.reason");input.AcknowledgeAmbiguity=ReadBoolean(args.GetProperty("acknowledgeAmbiguity"),"$.acknowledgeAmbiguity");
  }else{
   operation=tool=="prepare_product_alias_submission"?"submit":"disable";CheckObject(args,"productId","term",operation=="submit"?"source":"reason");
   input.Term=AliasSubmission.Normalize(ReadText(args.GetProperty("term"),"$.term"));
   if(operation=="submit")input.Source=ReadText(args.GetProperty("source"),"$.source");else input.Reason=ReadText(args.GetProperty("reason"),"$.reason");
  }
  var product=args.GetProperty("productId");input.ProductId=product.ValueKind==JsonValueKind.Null?null:ReadReference(product,"$.productId");
  audience.RequireAll("product.view");
  if(input.ProductId is Guid id){
   if(!guard.Products.Contains(id))throw ReferenceError("$.productId",id,guard.Products.Select(p=>new{id=p}).ToArray());
   if(operation!="submit")input.ProductVersion=ObservedVersion(guard,"product",id);
  }
  if(operation=="reject"&&(input.ProductId is not null||input.AcknowledgeAmbiguity))throw new RuleViolation("拒绝叫法时不指定型号或保留多候选。");
  if(operation=="disable")input.Id=input.ProductId??throw new RuleViolation("请选择具体型号。");
  var preview=await ProductAliasPreview(db,executor,operation,input);var payload=JsonSerializer.Serialize(input);var json=JsonSerializer.Serialize(preview);const string kind="product_alias";
  var hash=Hash(new{Kind=kind,Operation=operation,Payload=payload,Preview=json});
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=turn.ContextRevision,AudienceStamp=turn.AudienceStamp,Kind=kind,Operation=operation,PayloadJson=payload,PreviewJson=json,Hash=hash});
  return("产品别名操作已准备，尚未保存。",true);
 }
 static async Task<Guid> SaveProductAlias(IWorkspace db,Actor actor,string operation,ProductAliasInput input)
 {
  if(operation!="submit"&&input.ProductId is Guid id){var p=await db.ProductAsync(actor.CompanyId,id,false)??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(p.Version,input.ProductVersion);}
  return operation switch{
   "submit"=>await WorkspaceService.SubmitAliasWithinAsync(db,actor,new(){Id=input.Id,ProductId=input.ProductId,Term=input.Term,Source=input.Source}),
   "approve" or "reject"=>await WorkspaceService.ReviewAliasWithinAsync(db,actor,input.Id,input.Version,input.ProductId,operation=="approve",input.Reason,input.AcknowledgeAmbiguity),
   "disable"=>await WorkspaceService.DisableAliasWithinAsync(db,actor,input.Id,input.ProductVersion,input.Term,input.Reason),
   _=>throw new RuleViolation("别名操作无效。")};
 }
 static async Task<AgentMaintenancePreview> ProductAliasPreview(IWorkspace db,Actor actor,string operation,ProductAliasInput input)
 {
  actor.Require("product.view");actor.Require(operation=="submit"?"product.alias.submit":"product.alias.review");
  async Task<JsonElement> Snapshot(){var s=operation=="disable"?null:await db.AliasSubmissionAsync(actor.CompanyId,input.Id);var p=(input.ProductId??s?.ProductId) is Guid id?await db.ProductAsync(actor.CompanyId,id,false):null;
   var matches=await db.ResolveAsync(actor.CompanyId,input.Term);
   return JsonSerializer.SerializeToElement(new{term=input.Term,source=s?.Source??"",status=operation=="disable"?(p?.Aliases.Contains(input.Term)==true?"active":"inactive"):s?.Status??"unsubmitted",product=p is null?null:new{p.Id,p.Code,p.Name,p.Version},reason=s?.Reason??"",matches=matches.OrderBy(p=>p.Id).Select(p=>new{p.Id,p.Code,p.Name}).ToArray()},ContextJson);}
  var before=await Snapshot();var after=await db.PreviewAgentOperationsAsync(actor,Guid.Empty,async()=>{await SaveProductAlias(db,actor,operation,input);return await Snapshot();});
  // Reason and explicit ambiguity consent are part of the reviewed change, not hidden execution options.
  var node=System.Text.Json.Nodes.JsonNode.Parse(after.GetRawText())!;node["reason"]=input.Reason;node["acknowledgeAmbiguity"]=input.AcknowledgeAmbiguity;
  return new("product_alias",operation,input.Id,input.Version,input.Term,before,JsonSerializer.SerializeToElement(node));
 }
 static async Task ReadProductAliasProposal(IWorkspace db,Actor actor,AgentProposal proposal)
 {
  actor.Require("product.view");if(proposal.Operation is "approve" or "reject"){var input=JsonSerializer.Deserialize<ProductAliasInput>(proposal.PayloadJson)!;var s=await db.AliasSubmissionAsync(actor.CompanyId,input.Id);if((s?.ProductId??input.ProductId) is null)actor.Require("product.alias.review");}
 }
 static async Task<Guid> ConfirmProductAlias(IWorkspace db,Actor actor,AgentProposal proposal,bool record)
 {
  var input=JsonSerializer.Deserialize<ProductAliasInput>(proposal.PayloadJson)!;var preview=await ProductAliasPreview(db,actor,proposal.Operation,input);var json=JsonSerializer.Serialize(preview);
  if(Hash(new{proposal.Kind,proposal.Operation,Payload=proposal.PayloadJson,Preview=json})!=proposal.Hash){if(record)await db.ChangeAgentProposalAsync(actor,proposal.Id,"superseded");return Guid.Empty;}
  var id=await SaveProductAlias(db,actor,proposal.Operation,input);if(record)await db.ChangeAgentProposalAsync(actor,proposal.Id,"confirmed",id,input.Term);return id;
 }
}
