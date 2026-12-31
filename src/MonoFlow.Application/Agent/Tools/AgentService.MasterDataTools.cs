using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// Deletion, parameter definitions and product images. All three are high impact, so every one is a
// previewed proposal with an explicit reason and a version recheck.
public sealed record AgentDeletionInput(string Kind,DeleteItem[] Items,string Reason);
public sealed record AgentDeletePreview(string Kind,IReadOnlyList<object> Items,string Reason)
{
 // 客户删除后仍按删除前的真实归属检查确认回执；不从模型参数获取授权范围。
 [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
 public IReadOnlyDictionary<Guid,ResourceAccess>? CustomerAccess{get;init;}
}
public sealed record AgentParameterInput(Guid Id,long Version,Guid CategoryId,string Key,string Label,string Kind,string Unit,bool Required,int SortOrder,bool Active);
public sealed record AgentProductImageInput(string Action,Guid ProductId,long Version,Guid ImageId,Guid FileId,string Caption,int SortOrder,string Sha256,Guid? SpecificationId=null,long? SpecificationVersion=null);
public sealed partial class AgentService
{
 static readonly string[] DeletionKinds=DeleteKinds.AgentKinds;
 static void AddAdvancedMasterDataTools(Actor a,List<AgentTool> tools)
 {
  var deletable=DeletionKinds.Where(k=>k is "category" or "parameter"?a.Has("product.view")&&a.Has("product.write")&a.Has("product.delete"):a.Has(k+".view")&&a.Has(DeleteKinds.RemovePermission(k))).ToArray();
  if(deletable.Length>0)tools.Add(new("prepare_record_deletion",BusinessAgentQueries.Deletion+"准备批量删除或停用客户、产品、报价、订单、合同、发货、知识资料、分类和参数定义；不直接删除。草稿可直接删除；已确认订单须先取消（prepare_business_action action=cancel，需取消原因和 order.cancel 权限），取消后再重新准备删除；取消后仍可能因实际发货、合同或履约记录而保留。items 使用列表返回的 id 和 version，一次 1～50 条，不能重复；分类和参数定义一次只能一条。知识资料只移除访问并保留原件，必须填写移除原因；分类和参数定义使用主数据删除规则，不能删除仍被引用的记录。分类和参数定义的 id 与 version 必须来自 list_product_categories 的完整回执；同一轮并行提交时可能先于查询执行并判定未查询。符合状态要求的报价、订单、合同和发货单，可连同自有普通附件、生成文件及已结束协作记录一起删除，预览列出清理范围；小易执行回执不阻止删除，历史回执与审计保留；签署凭证、履约、未结束待办和跨单据引用须保留。已取消订单仅有换单关系时可删除，换单摘要及审计保留，新订单不删除；实际履约仍须保留。订单仍关联合同时需先单独删除符合条件的合同。系统先逐条预览，任一条被引用、状态不允许或版本变化时整组不准备，并返回每条原因。历史单据保留快照；删除后不能恢复。提交时重新预览并核对处理方式，全部一致才保存。删除 SKU 用 prepare_sku_delete；单份资料移除用 prepare_knowledge_action；停用型号用 prepare_product_update。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["customer","product","quotation","order","contract","shipment","knowledge","category","parameter"]},"items":{"type":"array","minItems":1,"maxItems":50,"items":{"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid","description":"与 kind 一致的查询记录 id；product 使用型号 id，parameter 使用参数定义 id。"},"version":{"type":"integer","minimum":1}},"required":["id","version"]},"description":"列表返回的 id 和 version；分类与参数定义只能一条"},"reason":{"type":["string","null"],"maxLength":500,"description":"知识资料移除原因，必填"}},"required":["kind","items"]}""")));
  if(a.Has("product.view")&&a.Has("product.write")){
   tools.Add(new("prepare_parameter_definition","用于准备新增或修改产品分类的参数定义；不修改型号已有的参数值。categoryId 必须来自 list_product_categories 的完整回执；修改时定义 id 和版本也必须来自同一次分类查询返回的定义列表。该回执同时登记分类与定义版本；同一轮并行调用时，本工具可能先于分类查询执行并返回引用未查询。新增时 id=null；修改时使用定义的 id，版本由服务端核对。保存后分类、编码、类型和单位不能改变，需要调整时停用旧定义并新建。kind 只能是 Number、Text 或 Boolean，unit 仅用于 Number；key 只能使用字母、数字、点、下划线、斜线和短横线，中文名称填 label；停用用 active=false，已有型号值保留。定义变更会影响该分类下所有型号表单，确认前核对影响范围；删除使用 prepare_record_deletion。型号参数值用 prepare_product_parameters；本工具只改分类参数定义。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"id":{"type":["string","null"],"format":"uuid","description":"新增填 null；修改使用 list_product_categories 返回的定义 id"},"categoryId":{"type":"string","format":"uuid","description":"已查询分类 id；修改时仍传定义当前所属分类，不能用它代替定义 id"},"key":{"type":"string","maxLength":40,"description":"参数编码，仅支持字母、数字、点、下划线、斜线和短横线；中文名称填 label"},"label":{"type":"string","maxLength":80},"kind":{"type":"string","enum":["Number","Text","Boolean"]},"unit":{"type":"string","maxLength":20},"required":{"type":"boolean"},"sortOrder":{"type":"integer","minimum":0,"maximum":9999},"active":{"type":"boolean"}},"required":["categoryId","key","label","kind","unit","required","sortOrder","active"]}""")));
   tools.Add(new("prepare_product_image","准备产品图片变更。add 从会话 fileId 新增 PNG/JPEG（≤5MB）；指定 specificationId 时只作该 SKU 识别图，否则为型号通用图。assign 为指定 SKU 复用 imageId；clear 清除该 SKU 专属图，恢复型号封面。SKU id 来自 search_sales_skus 或型号规格详情，图片 id 来自型号 images 或 SKU 的 image。update 修改说明/排序，cover 设置型号封面，remove 移除未被 SKU 使用的图片；这三项不传 specificationId。型号通用图最多8张、封面一张；SKU可选一张，图片可复用。型号示意图不能用于推断某个 SKU 的外观属性。图片使用用户提供的文件；说明可依据用户描述或已核实的图像内容简要整理，不推测未展示的规格；型号字段用 prepare_product_update。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"action":{"type":"string","enum":["add","update","cover","remove","assign","clear"]},"productId":{"type":"string","format":"uuid","description":"型号 id：型号详情 product.id 或 search_sales_skus 的 productId，不是 SKU id。"},"specificationId":{"type":["string","null"],"format":"uuid","description":"可选 SKU id；assign/clear 必填；add 指定则上传为该 SKU 识别图"},"imageId":{"type":["string","null"],"format":"uuid","description":"型号详情 images[].id 或 SKU image.id；不是会话文件 id。"},"fileId":{"type":["string","null"],"format":"uuid","description":"add 使用 list_conversation_files 返回的会话图片 id。"},"caption":{"type":["string","null"],"maxLength":200},"sortOrder":{"type":["integer","null"],"minimum":0,"maximum":9999}},"required":["action","productId"]}""")));
  }
 }
 // ---- deletion ----
 static async Task<AgentDeletePreview> DeletionPreview(IWorkspace db,Actor a,AgentDeletionInput input)
 {
  if(input.Kind is "category" or "parameter")
  {
   var plan=await WorkspaceService.PreviewMasterDataRemovalWithinAsync(db,a,input.Kind,input.Items[0]);
   return new(input.Kind,[new{id=plan.Item.Id,label=plan.Label,action=plan.Action,explanation=plan.Explanation}],input.Reason);
  }
  var previews=await WorkspaceService.PreviewDeleteWithinAsync(db,a,input.Kind,input.Items);
  Dictionary<Guid,ResourceAccess>? customers=null;
  if(input.Kind=="customer"){customers=[];foreach(var item in input.Items)if(await db.CustomerAsync(a.CompanyId,item.Id) is {} customer)customers[item.Id]=customer.Access;}
  return new(input.Kind,previews.Select(p=>(object)new{id=p.Id,label=p.Label,allowed=p.Allowed,action=p.Action,reason=p.Reason,explanation=p.Explanation,relatedUrl=p.RelatedUrl}).ToArray(),input.Reason){CustomerAccess=customers};
 }
 static async Task<AgentDeletePreview> DeletionPreviewChecked(IWorkspace db,Actor a,AgentDeletionInput input)
 {
  if(input.Kind is not "category" and not "parameter")
  {
   var previews=await WorkspaceService.PreviewDeleteWithinAsync(db,a,input.Kind,input.Items);
   var blocked=previews.Where(p=>!p.Allowed).ToArray();
   if(blocked.Length>0)throw new RuleViolation("部分记录不能删除："+string.Join("；",blocked.Select(b=>b.Label+"："+b.Reason)));
  }
  return await DeletionPreview(db,a,input);
 }
 static async Task<(string Text,bool Prepared)> PrepareRecordDeletion(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["kind","items"],"reason");
  var kind=ReadText(args.GetProperty("kind"),"$.kind");if(!DeletionKinds.Contains(kind))throw new ToolArgumentsException("$.kind",expected:"可删除类型",actual:kind);
  var node=args.GetProperty("items");if(node.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.items","{id,version} 数组",node);
  var items=new List<DeleteItem>();var index=0;
  foreach(var item in node.EnumerateArray())
  {
   var path=$"$.items[{index++}]";CheckObject(item,"id","version");var id=ReadReference(item.GetProperty("id"),path+".id");var version=ReadInteger(item.GetProperty("version"),path+".version");if(version<1)throw new ToolArgumentsException(path+".version",expected:"列表返回的正整数 version");items.Add(new(id,version));
  }
  if(items.Count is <1 or >50||items.Select(i=>i.Id).Distinct().Count()!=items.Count)throw new RuleViolation("请选择 1～50 条不重复的记录。");
  if(kind is "category" or "parameter"&&items.Count!=1)throw new RuleViolation("分类和参数定义一次只能删除一条。");
  var reason=OptionalText(args,"reason")??"";
  audience.RequireAll(kind is "category" or "parameter"?"product.view":kind+".view");
  Provenance(guard,kind,items);
  var input=new AgentDeletionInput(kind,[..items],reason);
  foreach(var viewer in audience)await ReadDeletionTargets(db,viewer,input);
  var preview=await DeletionPreviewChecked(db,executor,input);
  await AddModuleProposal(db,requester,executor,conversation,running,"deletion","records",input,preview);
  return("删除提案已准备，等待确认；记录尚未删除。",true);
 }
 static void Provenance(AgentGuard guard,string kind,IReadOnlyList<DeleteItem> items)
 {
  bool Known(Guid id)=>kind switch{
   "customer"=>guard.Customers.Contains(id),"product"=>guard.Products.Contains(id),
   "knowledge"=>guard.KnowledgeDocuments.Contains(id),"category"=>guard.Categories.ContainsKey(id),
   "parameter"=>guard.ParameterDefinitions.ContainsKey(id),
   _=>guard.Documents.Any(d=>d.Kind==kind&&d.Id==id)};
  if(items.Any(i=>!Known(i.Id)))throw new ToolArgumentsException("$.items",expected:"先前查询返回的同类型 id",actual:"存在尚未查询的记录");
 }
 static async Task<Guid> ConfirmDeletion(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentDeletionInput>(p.PayloadJson)!;
  if(input.Kind is "category" or "parameter")
  {
   var plan=await WorkspaceService.PreviewMasterDataRemovalWithinAsync(db,a,input.Kind,input.Items[0]);
   await WorkspaceService.RemoveMasterDataWithinAsync(db,a,plan);
   if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",plan.Item.Id);return plan.Item.Id;
  }
  var previews=await WorkspaceService.PreviewDeleteWithinAsync(db,a,input.Kind,input.Items);
  var blocked=previews.Where(x=>!x.Allowed).ToArray();if(blocked.Length>0)throw new RuleViolation("部分记录已不能删除，请重新准备。");
  var expected=previews.ToDictionary(x=>x.Id,x=>x.Action);
  await WorkspaceService.DeleteWithinAsync(db,a,input.Kind,input.Items,expected,string.IsNullOrWhiteSpace(input.Reason)?null:input.Reason);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",input.Items[0].Id);return input.Items[0].Id;
 }
 static async Task ReadDeletion(IWorkspace db,Actor a,AgentProposal p)
 {
  await ReadDeletionTargets(db,a,JsonSerializer.Deserialize<AgentDeletionInput>(p.PayloadJson)!,p.State=="confirmed"?JsonSerializer.Deserialize<AgentDeletePreview>(p.PreviewJson)!.CustomerAccess:null);
 }
 // 查看删除建议只核验来源可见性；删除权限、引用和版本仍由办理及确认流程检查。
 static async Task ReadDeletionTargets(IWorkspace db,Actor a,AgentDeletionInput input,IReadOnlyDictionary<Guid,ResourceAccess>? deletedCustomers=null)
 {
  a.Require(input.Kind is "category" or "parameter"?"product.view":input.Kind+".view");
  foreach(var item in input.Items)switch(input.Kind){
   case "customer":var access=(await db.CustomerAsync(a.CompanyId,item.Id))?.Access??deletedCustomers?.GetValueOrDefault(item.Id)??throw new RuleViolation("客户不存在或不可访问。");ResourceAuthorization.For("customer",access).Require(a);break;
   case "knowledge":await HistoryKnowledgeDocument(db,a,item.Id);break;
   case "quotation":case "order":case "contract":case "shipment":await HistoryDocument(db,a,new(input.Kind,item.Id,"",false));break;
  }
 }
 // ---- parameter definitions ----
 static async Task<AgentMaintenancePreview> ParameterDefinitionPreview(IWorkspace db,Actor a,AgentParameterInput input)
 {
  a.Require("product.view");var definitions=await db.ParameterDefinitionsAsync(a.CompanyId,input.CategoryId);
  ParameterDefinition? current=input.Id==Guid.Empty?null:definitions.SingleOrDefault(d=>d.Id==input.Id);
  object? before=current is null?null:new{current.Key,current.Label,current.Kind,current.Unit,current.Required,current.SortOrder,current.Active};
  return new("parameter",input.Id==Guid.Empty?"create":"update",input.Id==Guid.Empty?input.CategoryId:input.Id,current?.Version??0,input.Label,before is null?NullSnapshot:Snapshot(before),Snapshot(new{input.Key,input.Label,input.Kind,input.Unit,input.Required,input.SortOrder,input.Active}));
 }
 static async Task<(string Text,bool Prepared)> PrepareParameterDefinition(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["categoryId","key","label","kind","unit","required","sortOrder","active"],"id");
  var categoryId=ReadReference(args.GetProperty("categoryId"),"$.categoryId");
  if(!guard.Categories.ContainsKey(categoryId))throw new ToolArgumentsException("$.categoryId",expected:"list_product_categories 返回的启用分类 id",actual:"分类引用尚未查询");
  var key=ReadText(args.GetProperty("key"),"$.key");var label=ReadText(args.GetProperty("label"),"$.label");var kind=ReadText(args.GetProperty("kind"),"$.kind");if(kind is not("Number" or "Text" or "Boolean"))throw new ToolArgumentsException("$.kind",expected:"Number、Text 或 Boolean");
  var unit=ReadText(args.GetProperty("unit"),"$.unit");var required=ReadBoolean(args.GetProperty("required"),"$.required");var sortOrder=ReadInteger(args.GetProperty("sortOrder"),"$.sortOrder");var active=ReadBoolean(args.GetProperty("active"),"$.active");
  Guid id;long version;
  if(OptionalText(args,"id") is string definitionText&&Guid.TryParse(definitionText,out var existing))
  {
   if(!guard.ParameterDefinitions.TryGetValue(existing,out version))throw new ToolArgumentsException("$.id",expected:"定义列表返回的 id",actual:"定义引用尚未查询");
   var current=(await db.ParameterDefinitionsAsync(executor.CompanyId,categoryId)).SingleOrDefault(d=>d.Id==existing)??throw new RuleViolation("参数定义不存在。");
   if(current.CategoryId!=categoryId||current.Key!=key||current.Kind!=kind||current.Unit!=unit)throw new RuleViolation("参数保存后不能改变分类、编码、类型或单位；请停用旧定义并新建。");
   id=existing;
  }else{id=Guid.NewGuid();version=0;}
  audience.RequireAll("product.view");
  var definition=new ParameterDefinition{Id=id,CategoryId=categoryId,Key=key,Label=label,Kind=kind,Unit=unit,Required=required,SortOrder=(int)sortOrder,Active=active,Version=version};
  var input=new AgentParameterInput(id,version,categoryId,key,label,kind,unit,required,(int)sortOrder,active);
  await AddModuleProposal(db,requester,executor,conversation,running,"parameter",version==0?"create":"update",input,await ParameterDefinitionPreview(db,executor,input));
  return("参数定义变更已准备，等待确认；尚未保存。",true);
 }
 static async Task<Guid> ConfirmParameterDefinition(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentParameterInput>(p.PayloadJson)!;var definition=new ParameterDefinition{Id=input.Id,CategoryId=input.CategoryId,Key=input.Key,Label=input.Label,Kind=input.Kind,Unit=input.Unit,Required=input.Required,SortOrder=input.SortOrder,Active=input.Active,Version=input.Version};
  var id=await WorkspaceService.SaveParameterDefinitionWithinAsync(db,a,definition);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,input.Label);return id;
 }
 static async Task ReadParameterDefinition(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentParameterInput>(p.PayloadJson)!;a.Require("product.view");if((await db.CategoriesAsync(a.CompanyId)).All(c=>c.Id!=input.CategoryId))throw new RuleViolation("分类不存在。");
 }
 // ---- product images ----
 static async Task<AgentMaintenancePreview> ProductImagePreview(IWorkspace db,Actor a,AgentProductImageInput input)
 {
  a.Require("product.view");
  var product=await db.ProductAsync(a.CompanyId,input.ProductId,false)??throw new RuleViolation("型号不存在。");BusinessExecutor.Version(product.Version,input.Version);
  var specifications=await db.ProductSpecificationsAsync(a.CompanyId,input.ProductId,false);
  var sku=input.SpecificationId is Guid skuId?specifications.SingleOrDefault(s=>s.Id==skuId)??throw new RuleViolation("标准规格不存在或已删除。"):null;
  if(sku is not null)BusinessExecutor.Version(sku.Version,input.SpecificationVersion??0);
  var images=await db.ProductImagesAsync(a.CompanyId,input.ProductId);var current=input.ImageId==Guid.Empty?null:images.SingleOrDefault(i=>i.Id==input.ImageId);
  var label=sku is null?product.Code:sku.Code+" · "+sku.Name;
  if(input.Action=="add"){
   var file=(await db.ConversationFileMetadataAsync(a,input.FileId))??throw new RuleViolation("会话图片不存在或不可访问。");
   return new("product","image",input.ProductId,product.Version,label,Snapshot(new{imageId=sku?.ImageId}),Snapshot(new{file=file.Name,size=file.Size,caption=input.Caption,scope=sku is null?"型号通用图":"规格识别图",specificationId=sku?.Id}));
  }
  if(input.Action=="clear")return new("product","image",input.ProductId,product.Version,label,Snapshot(new{imageId=sku!.ImageId}),Snapshot(new{scope="型号示意图",imageId=images.FirstOrDefault(i=>i.IsCover&&i.IsShared)?.Id}));
  if(current is null)throw new RuleViolation("图片不存在或已移除。");
  if(input.Action=="assign")return new("product","image",input.ProductId,product.Version,label,Snapshot(new{imageId=sku!.ImageId}),Snapshot(new{imageId=current.Id,caption=current.Caption,scope="规格识别图"}));
  if(input.Action=="cover"&&!current.IsShared)throw new RuleViolation("规格识别图不能设为型号封面。");
  if(input.Action=="remove"&&specifications.Any(s=>s.ImageId==current.Id))throw new RuleViolation("图片仍被销售规格使用，请先更换或清除规格识别图。");
  object before=new{current.Caption,current.IsCover,current.SortOrder};
  object after=input.Action=="remove"?new{removed=true}:new{caption=input.Caption,isCover=input.Action=="cover"||current.IsCover,sortOrder=input.SortOrder};
  return new("product","image",input.ProductId,product.Version,label,Snapshot(before),Snapshot(after));
 }
 static async Task<(string Text,bool Prepared)> PrepareProductImage(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckOptional(args,["action","productId"],"imageId","fileId","caption","sortOrder","specificationId");
  var action=ReadText(args.GetProperty("action"),"$.action");if(action is not("add" or "update" or "cover" or "remove" or "assign" or "clear"))throw new ToolArgumentsException("$.action");
  var productId=ReadReference(args.GetProperty("productId"),"$.productId");if(!guard.Products.Contains(productId))throw new ToolArgumentsException("$.productId",expected:"已查询型号 id",actual:"型号引用尚未查询");
  var product=await db.ProductAsync(executor.CompanyId,productId,false)??throw new RuleViolation("型号不存在或不可访问。");audience.RequireAll("product.view");executor.Require("product.write");
  var specification=args.TryGetProperty("specificationId",out var specNode)?ReadOptionalId(specNode,"$.specificationId"):null;
  if(action is "assign" or "clear"&&specification is null)throw new ToolArgumentsException("$.specificationId",expected:"已查询的 SKU id");
  if(action is "update" or "cover" or "remove"&&specification is not null)throw new ToolArgumentsException("$.specificationId",expected:"此操作面向图片本身，省略 specificationId");
  long? specificationVersion=specification is Guid sku?ObservedSpecificationVersion(guard,productId,sku):null;
  Guid imageId=Guid.Empty;Guid fileId=Guid.Empty;var sha="";ProductImage? picture=null;
  if(action=="add"){
   if(OptionalText(args,"fileId") is not string fileText||!Guid.TryParse(fileText,out fileId))throw new ToolArgumentsException("$.fileId",expected:"会话文件清单中的图片 UUID");
   if(!guard.Files.Contains(fileId))throw new ToolArgumentsException("$.fileId",expected:"list_conversation_files 返回的图片 id",actual:"文件引用尚未查询");
   var file=(await db.ConversationFileMetadataAsync(executor,fileId))??throw new RuleViolation("会话图片不存在或不可访问。");sha=file.Sha256;
  }else if(action!="clear"){
   if(OptionalText(args,"imageId") is not string imageText||!Guid.TryParse(imageText,out imageId))throw new ToolArgumentsException("$.imageId",expected:"查询结果中的图片 UUID");
   if(!guard.ProductImages.TryGetValue(imageId,out var imageVersion))throw new ToolArgumentsException("$.imageId",expected:"已查询的图片 id",actual:"图片引用尚未查询");BusinessExecutor.Version(product.Version,imageVersion);
   picture=await db.ProductImageAsync(executor.CompanyId,imageId);if(picture is null||picture.ProductId!=productId)throw new RuleViolation("图片不属于当前型号或已移除。");
  }
  var caption=OptionalText(args,"caption")??picture?.Caption??"";var sortOrder=args.TryGetProperty("sortOrder",out var sortNode)&&sortNode.ValueKind!=JsonValueKind.Null?ReadInteger(sortNode,"$.sortOrder"):picture?.SortOrder??0;
  if(sortOrder is <0 or >9999)throw new ToolArgumentsException("$.sortOrder");Rules.Length(caption,200);
  var input=new AgentProductImageInput(action,productId,product.Version,imageId,fileId,caption,(int)sortOrder,sha,specification,specificationVersion);
  await AddModuleProposal(db,requester,executor,conversation,running,"product","image",input,await ProductImagePreview(db,executor,input));
  return("产品图片变更已准备，等待确认；尚未保存。",true);
 }
 static async Task<Guid> ConfirmProductImage(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentProductImageInput>(p.PayloadJson)!;Guid id;
  if(input.Action=="add")
  {
   var file=await ConversationDocumentAccess.ReadAsync(db,a,p.ConversationId,input.FileId,[]);
   if(file.Sha256!=input.Sha256)throw new RuleViolation("会话图片已变化，请重新准备。","document_integrity_failed");
   var contentType=ImageContent.Validate(file.Data,ImageContent.ProductMaximumBytes);
   id=await WorkspaceService.SaveImageWithinAsync(db,a,input.ProductId,input.Version,file.Data,contentType,input.Caption,input.SpecificationId,input.SpecificationVersion);
  }
  else if(input.Action is "assign" or "clear")id=await WorkspaceService.SetSpecificationImageWithinAsync(db,a,input.ProductId,input.Version,input.SpecificationId!.Value,input.SpecificationVersion!.Value,input.Action=="clear"?null:input.ImageId);
  else id=await WorkspaceService.ChangeImageWithinAsync(db,a,input.ProductId,input.ImageId,input.Version,input.Action,input.Caption,input.SortOrder);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id);return id;
 }
 static async Task ReadProductImage(IWorkspace db,Actor a,AgentProposal p)
 {
  var input=JsonSerializer.Deserialize<AgentProductImageInput>(p.PayloadJson)!;a.Require("product.view");if(await db.ProductAsync(a.CompanyId,input.ProductId,false) is null)throw new RuleViolation("型号不存在。");
 }
}
