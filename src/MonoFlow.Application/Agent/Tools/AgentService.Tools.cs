using System.Collections.Concurrent;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static readonly ConcurrentDictionary<string,IReadOnlyList<AgentTool>> ToolSets=new(StringComparer.Ordinal);
 // 权限相同的人共用同一份工具定义；群聊不再为每个成员重复构建整张目录。
 static IReadOnlyList<AgentTool> CachedTools(Actor a,bool stateActions=false,bool artifacts=false,bool templateOnly=false)
 {
  var key=$"{a.Active}/{a.IsCustomer}/{stateActions}/{artifacts}/{templateOnly}/"+string.Join(",",a.Grants.OrderBy(g=>g.Permission,StringComparer.Ordinal).ThenBy(g=>g.Scope).Select(g=>g.Permission+":"+g.Scope));
  if(ToolSets.TryGetValue(key,out var cached))return cached;
  var tools=Tools(a,stateActions:stateActions,artifacts:artifacts,templateOnly:templateOnly);
  if(ToolSets.Count>=128)ToolSets.Clear();ToolSets.TryAdd(key,tools);return tools;
 }
 public static IReadOnlyList<AgentTool> AvailableTools(Actor actor,bool stateActions=false,ModelConnection? connection=null,bool artifacts=false) => WithWebTools(CachedTools(actor,stateActions:stateActions,artifacts:artifacts),connection);
 // Metadata only, for precomputing public tool vectors. Each search still receives its authorized catalog.
 internal static IReadOnlyList<AgentTool> ToolSearchIndex()=>Tools(new(Guid.Empty,Guid.Empty,"",true,PermissionCatalog.All.Select(p=>new Grant(p.Code,DataScope.All)).ToArray()),stateActions:true,artifacts:true).Concat([PageImageTool,AgentWebTools.Tool]).ToArray();
 static IReadOnlyList<AgentTool> WithWebTools(IReadOnlyList<AgentTool> tools,ModelConnection? connection)=>connection is not null&&AgentWebTools.Enabled(connection)?tools.Append(AgentWebTools.Tool).ToArray():tools;
 static IReadOnlyList<AgentTool> Tools(Actor a,bool describeUnknown=true,bool stateActions=false,bool artifacts=false,bool templateOnly=false)
 {
  static AgentTool Tool(string name,string description,string schema)=>new(name,description,JsonDocument.Parse(schema).RootElement.Clone());
  var helpSchema=JsonSerializer.Serialize(new{type="object",properties=new{topic=new{type="string",@enum=AgentHelpCatalog.Keys,description="帮助主题；省略返回入门说明和当前可见目录"}},additionalProperties=false,required=Array.Empty<string>()});
  var result=new List<AgentTool>{Tool("usage_help","用于回答系统怎样使用、有哪些操作入口。按 topic 返回当前已实现且有权查看的功能、步骤和必填项；仅作说明，不查询客户或单据，不执行操作。依据返回内容回答，不编造按钮、能力或额外权限开关。",helpSchema)};
  if(templateOnly){AddTemplateTools(a,result);AddConversationDocumentTools(result);AddHistoryTools(result);if(result.Any(t=>ToolCapabilities(t).Effect==AgentToolEffect.Prepare)){result.Add(CommitProposalTool);result.Add(DiscardProposalTool);}return result.Select(t=>ModelToolDefinition(t,describeUnknown)).ToArray();}
  const string search="{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"search\":{\"type\":\"string\",\"minLength\":1,\"maxLength\":100,\"description\":\"必填非空查询词，填写本次需求或已读资料中的名称或编码，例如客户名称、型号名称；不能填空字符串。无查询线索先核对相关资料，仍缺失再询问；不能空查询\"}},\"required\":[\"search\"]}";
  if(a.Has("customer.view"))result.Add(WithSearchView(BusinessAgentQueries.Customers,"客户标识、编码、名称和版本，群聊 count 仅返回可见摘要"));
  if(a.Has("product.view"))result.Add(WithSearchView(Tool("search_products","按型号、名称、别名、用途或规格搜索产品候选。仅查在用型号，每页 10 条；浏览全部或按启停状态统计用 list_products。精确、字面匹配优先，资料及语义候选须核对。code 是型号编码。detail 的 matchedSkus 最多列 3 个命中规格，完整规格和价格用 search_sales_skus。priceStatus=visible 时返回默认 SKU 的 defaultSkuPrices、currency、priceBasis、defaultSkuPriceVersion；minimum/maximum 为起订/上限，unitPrice 为未税单价，报价优先沿用含税原价 grossUnitPrice，缺 taxRate 不代表零税率。unconfigured 表示未配置价目，restricted 表示无价格权限。其他 SKU 阶梯价用 get_product。",search),"型号标识、编码、名称、单位、版本和匹配方式",paged:true));

  result.AddRange(BusinessAgentReads.ByName.Values.Where(r=>r.Visible(a)).Select(r=>r.Tool.Name=="list_work_items" ? r.Tool with{Description=r.Tool.Description+" 修改待办使用 prepare_work_item。"} : r.Tool));
  AddSalesSkuTool(a,result);AddMasterDataTools(a,result);AddCategoryTools(a,result);AddSigningPartyTools(a,result);AddProductAliasTools(a,result);AddServiceCompletionTools(a,result);
  AddCustomerActivityTools(a,result);AddCollaborationTools(a,result);AddCommercialTools(a,result);AddAdvancedMasterDataTools(a,result);AddKnowledgeLifecycleTools(a,result);
  AddMaintenanceTools(a,result);AddProductKnowledgeTools(a,result);AddKnowledgePublicationTools(a,result);AddKnowledgeAccessTools(a,result);AddConversionTool(a,result);AddOutputTools(a,result);AddTemplateTools(a,result);
  AddConversationDocumentTools(result);AddHistoryTools(result);AddMemoryTools(result,a);AddScheduleTools(a,result);AddOptionalReadTools(a,result);AddSystemReadTools(a,result);
  AddDocumentTools(a,result);
  AddProductReadTools(a,result);
  if(stateActions)AddActionTool(a,result);
  AddKnowledgeTools(a,result);
  AddShipmentTool(a,result);
  AddShipmentUpdateTool(a,result);if(stateActions)AddShipmentFollowUpTool(a,result);
  AddLoanTools(a,result);
  AddContractTool(a,result);
  AddContractArchiveTool(a,result);
  AddSettlementTools(a,result);
  AddContractUpdateTool(a,result);
  AddFileRenameTool(result);AddFileAttachmentTool(a,result);AddContractOutputTool(a,result);
  if(artifacts){AddArtifactTools(result);AddArtifactKnowledgeTool(a,result);AddPdfTools(a,result);AddWordTools(a,result);AddExcelTools(a,result);AddImageTools(a,result);}
  AddCommercialUpdateTools(a,result);
  foreach(var kind in new[]{"quotation","order"})if(a.Has("customer.view")&&a.Has("product.view")&&a.Has("product.price.read")&&new[]{".view",".write",".amount.read"}.All(s=>a.Can(kind+s,new(a.CompanyId,a.Id))))result.Add(new("prepare_"+kind,"准备新建"+(kind=="quotation"?"报价":"订单")+"草稿的待确认明细，不写入业务。按已确认的计价项目、数量和价格组织明细，已含在某项价格中的交付内容可写在该行 description。客户和 SKU 使用有效的授权查询或组合前项返回的编码；"+BusinessAgentQueries.LineSpecificationScope+"标准行用 skuCode；本单定制用 customSpecifications，搭配适用的 skuCode 或无基础规格的 productCode。定制行须给本次成交单价。"+(kind=="quotation"?"报价须填写 validUntil。":"订单不提交 validUntil。")+"新建默认含税报价；税率优先采用 SKU 价目，未配置时实物 13%、服务 6%，明确约定可覆盖。价格口径或优惠含义仍不明确时再询问。系统价用 unitPrice=null，按每行 SKU 与数量取价；指定或沿用单价填数字。无整单优惠 negotiatedGross=null。"+(kind=="order"?"从合同原件建单时，先在订单核对我方负责人，随后新建的关联合同可直接继承。":"")+"日期取附件明确单据日期，不把签署日或今天当作默认。只提交声明字段；工具返回真实提案及计算结果，核对后通过 commit_proposal 提交，按当前授权确认。",CreateDraftSchema(kind)));
  if(a.IsCustomer)result.RemoveAll(t=>ToolCapabilities(t).InternalAudience);
  if(result.Any(t=>ToolCapabilities(t).Effect==AgentToolEffect.Prepare))result.Add(DiscardProposalTool);
  result.Add(PresentationTool);AddOperationsTool(result);if(result.Any(t=>ToolCapabilities(t).Effect==AgentToolEffect.Prepare))result.Add(CommitProposalTool);
  return result.Select(t=>ModelToolDefinition(t,describeUnknown)).ToArray();
 }
 async Task<(string Text,bool Prepared)> ExecuteTool(Guid conversation,Guid turn,AgentCall call,AgentTurnReferences references,AgentQueryVectors vectors,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? documentProgress=null,AgentGuard? deferredGuard=null)
 {
  token.ThrowIfCancellationRequested();
  try
  {
   JsonDocument parsed;
   try{parsed=JsonDocument.Parse(call.Arguments,new(){MaxDepth=16});}
   catch(JsonException){throw new ToolArgumentsException("$",expected:"完整且有效的 JSON 对象",actual:"工具参数 JSON 不完整或语法无效",code:"invalid_tool_json");}
   using var json=parsed;var args=json.RootElement;
   if(IsSystemReadTool(call.Name))return await ExecuteSystemReadTool(conversation,turn,call.Name,args,token);
   if(IsTemplateTool(call.Name))return await ExecuteTemplateTool(conversation,turn,call,args,token);
   if(call.Name is "get_document_output_options" or "generate_document_output")return await ExecuteOutputTool(conversation,turn,call,args,token);
   if(call.Name is "inspect_excel" or "edit_excel")return await ExecuteExcelTool(conversation,turn,call,args,token);
   if(call.Name=="optimize_image")return await ExecuteImageTool(conversation,turn,call,args,token);
   if(call.Name is "inspect_word" or "edit_word")return await ExecuteWordTool(conversation,turn,call,args,token);
   if(call.Name is "inspect_pdf" or "edit_pdf")return await ExecutePdfTool(conversation,turn,call,args,token);
   if(call.Name=="render_artifact")return await ExecuteArtifactRender(conversation,turn,call,args,token);
   if(call.Name=="read_conversation_file")return(await ReadConversationDocument(conversation,turn,args,token,documentProgress),false);
   if(call.Name=="read_document_attachment")return(await ReadDocumentAttachment(conversation,turn,args,token,documentProgress),false);
   if(call.Name=="inspect_conversation_page")return(await InspectConversationPage(conversation,turn,args,token),false);
   var schedulingActor=await run.AgentRead((db,a)=>Task.FromResult(a));using var schedulingUser=DocumentWorkContext.Use(schedulingActor.CompanyId,schedulingActor.Id);
   EmbeddingQuery? queryVector=null;
   if(call.Name=="search_knowledge"&&embedding is not null)
   {
    // Authorize first; expensive inference never holds a business/database transaction.
    var query=await run.AgentRead(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);var (text,product)=ParseKnowledgeQuery(args);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;if(product.HasValue&&!guard.Products.Contains(product.Value))throw new RuleViolation("请先查询并选择真实型号，再检索型号资料。");await KnowledgeService.ValidateSearch(db,a,audience,text,product);return text;});
    queryVector=await vectors.GetAsync(query,token);
   }
   if(call.Name is "search_customers" or "search_products" or "search_sales_skus" or "list_products" or "search_quotations" or "search_orders")
   {
    var query=await run.AgentRead(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var people=await Audience(db,a,c);var kind=call.Name switch{"search_customers"=>"customer","search_quotations"=>"quotation","search_orders"=>"order",_=>"product"};foreach(var viewer in people)viewer.Require(kind+".view");var value=ReadText(args.GetProperty("search"),"$.search").Trim();Rules.Length(value,100);return value;});
    if(query.Length>0&&!(call.Name=="search_customers"&&OptionalText(args,"match")=="exact"))queryVector=await vectors.GetAsync(query,token);
   }
   if(call.Name=="list_customer_activities")
   {
    var query=await run.AgentRead(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var people=await Audience(db,a,c);foreach(var viewer in people)CustomerActivityService.RequireInternal(viewer);var value=(OptionalText(args,"search")??"").Trim();Rules.Length(value,100);return value;});
    if(query.Length>0)queryVector=await vectors.GetAsync(query,token);
   }
   using var reservations=new PreparationReservations();
   bool InitiallyReplayable()=>Policy(call.Name).Effect==AgentToolEffect.Read||Policy(call.Name).SupportsRevision&&DatabaseOnlyPreparation(call.Name,args);
   var replayable=InitiallyReplayable();
   async Task<(string Text,bool Prepared)> Execute(IWorkspace db,Actor a,AgentTurnReferences observed,AgentGuard? observedGuard)
   {
    // Validate and prepare in the same transaction. Batch child previews bypass this outer boundary.
    var toolPolicy=Policy(call.Name);
    var preparing=toolPolicy.SupportsRevision;
    var prior=preparing?await PrepareProposalRevision(db,a,conversation,turn,ReadExpectedHash(args),OptionalReference(args,"replaceProposalId")??OptionalReference(args,"appendTo")):null;
    replayable=toolPolicy.Effect==AgentToolEffect.Read||preparing&&DatabaseOnlyPreparation(call.Name,args,prior);
    var append=toolPolicy.Batchable&&args.TryGetProperty("appendTo",out var target)&&target.ValueKind!=JsonValueKind.Null;
    var input=preparing&&!toolPolicy.Batchable?WithoutProposalControls(args,"$",false):args;
    // 预演的流程状态只进入本次工具回执，不参与提案快照和确认哈希。
    Dictionary<string,object>? afterSteps=toolPolicy.Batchable?new():null;
    var result=await ExecuteToolWithin(db,a,conversation,turn,call,input,observed,token,queryVector,observedGuard,afterSteps);
    if(result.Prepared){var proposal=(await db.AgentProposalsAsync(a,conversation)).Single(p=>p.TurnId==turn&&p.State=="pending");var running=await Running(db,a,conversation,turn);result=(ProposalReceipt(proposal,append?"appended":prior is null?"created":"replaced",AutomaticConfirmation(running),afterSteps),true);}
    // Cancellation must escape the transaction before its commit, including tools
    // whose database operations do not individually accept a cancellation token.
    token.ThrowIfCancellationRequested();
    if(ReusableQuery(call.Name)){using var receipt=JsonDocument.Parse(result.Text);ObserveReferences(observed,call.Name,receipt.RootElement);}
    return result;
   }
   var baseline=references.Copy();AgentTurnReferences observed=baseline.Copy();AgentGuard? observedGuard=null;
   async Task<(string Text,bool Prepared)> Attempt(){
    async Task<(string Text,bool Prepared)> Work(IWorkspace db,Actor actor){
     replayable=InitiallyReplayable();reservations.Reset();
     observed=baseline.Copy();observedGuard=deferredGuard is null?null:JsonSerializer.Deserialize<AgentGuard>(JsonSerializer.Serialize(deferredGuard));
     return await Execute(db,actor,observed,observedGuard);
    }
    return deferredGuard is null?await run.Write(Work):await run.AgentRead(Work);
   }
   // Reopen the whole transaction, reauthorize and reset references. Never replay a commit
   // or a batch containing file writes; the existing bounded conflict retry is shared.
   var completed=deferredGuard is null
    ?await BusinessExecutor.RetryConflict(Attempt,"agent-tool",token,()=>replayable):await Attempt();
   MergeReferences(references,observed);if(deferredGuard is not null&&observedGuard is not null)MergeGuard(deferredGuard,observedGuard);
   return completed;
  }
  catch(Exception ex)when(ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException)
  {
   if(ex is JsonException jsonError)throw new ToolArgumentsException(jsonError.Path??"$",expected:"符合当前工具定义的 JSON 参数",actual:"JSON 值无法解析");
   // The runtime text names the element and the type it wanted, which is the whole correction. A bare
   // "参数结构或类型不符" left the model guessing spellings for round after round.
   var detail=new string(ex.Message.Where(c=>!char.IsControl(c)).ToArray());if(detail.Length>160)detail=detail[..160];
   throw new ToolArgumentsException(expected:"参数须符合工具定义（"+detail+"）",actual:"参数结构或类型不符");
  }
 }
 static async Task<(string Text,bool Prepared)> ExecuteToolWithin(IWorkspace db,Actor a,Guid conversation,Guid turn,AgentCall call,JsonElement args,AgentTurnReferences references,CancellationToken token,EmbeddingQuery? queryVector=null,AgentGuard? deferredGuard=null,Dictionary<string,object>? afterSteps=null)
 {
    token.ThrowIfCancellationRequested();var running=await Running(db,a,conversation,turn);var conversationData=await Access(db,a,conversation);var audience=await Audience(db,a,conversationData);var executor=conversationData.Kind=="group"?audience.Single(v=>v.Id==running.ExecutorUserId):a;var policy=await db.AgentPolicyAsync(a.CompanyId);if(!(conversationData.Kind=="group"?GroupTools(a,executor,audience,policy.EnableStateActions,policy.EnableArtifacts):Tools(a,stateActions:policy.EnableStateActions,artifacts:policy.EnableArtifacts)).Any(t=>t.Name==call.Name))throw new RuleViolation("工具权限已变化。");
    var toolPolicy=Policy(call.Name);
    if(toolPolicy.SupportsRevision&&!toolPolicy.Batchable)ValidateKnownInputs(Tools(executor,false,stateActions:policy.EnableStateActions,artifacts:policy.EnableArtifacts).Single(t=>t.Name==call.Name).Schema,ValidationInput(call.Name,args));
    if(AgentToolResult.MemoryTools.Contains(call.Name))return await ExecuteMemoryTool(db,a,conversationData,running,audience,call.Name,args,deferredGuard);
    if(IsScheduleTool(call.Name))return await ExecuteScheduleTool(db,a,conversationData,running,call.Name,args);
    if(call.Name=="discard_proposal")
    {
     CheckOptional(args,[],"proposalId","expectedHash");var id=OptionalReference(args,"proposalId");var hash=ReadExpectedHash(args);
     var proposals=await db.AgentProposalsAsync(a,conversation);
     if(id.HasValue&&proposals.SingleOrDefault(p=>p.Id==id) is {State:not "pending"} ended){
      var source=await db.AgentTurnAsync(a,conversation,ended.TurnId);
      if(source is null||!await CanReadTurn(db,a,source,[ended]))throw new RuleViolation("提案不存在或不可访问。","access_denied");
      return(JsonSerializer.Serialize(new{status="already_resolved",outcome=Outcome(ended),businessSaved=false,proposalChanged=false,activeProposal=false,
       reason=ended.State=="confirmed"?"该提案已经执行并保存，本次未撤销任何业务记录；可复用 outcome 的结果继续处理。":"该提案已结束，无需重复撤回；本次未修改任何业务记录。"},ContextJson),false);
     }
     var pending=proposals.SingleOrDefault(p=>(id.HasValue?p.Id==id:p.TurnId==turn)&&p.State=="pending");
     if(id.HasValue&&(pending is null||hash!=pending.Hash)||!id.HasValue&&hash is not null)throw new RuleViolation("撤回目标或校验值不匹配，请核对待确认提案。","proposal_conflict");
     if(pending is not null){
      await ValidateProposalAudience(db,a,conversationData,pending);
      await db.ChangeAgentProposalAsync(a,pending.Id,"superseded");
     }
     return(Text:JsonSerializer.Serialize(new{status=pending is null?"no_pending_proposal":"discarded",businessSaved=false,activeProposal=false},ContextJson),Prepared:false);
    }
    if(call.Name is "search_conversation_history" or "read_conversation_message")return await RecallHistory(db,a,conversationData,running,audience,call.Name,args,references);
    if(call.Name=="usage_help")
    {
     string? topic=null;
     if(args.ValueKind==JsonValueKind.Object&&args.TryGetProperty("topic",out var value)){CheckObject(args,"topic");if(value.ValueKind!=JsonValueKind.String)throw new RuleViolation("帮助主题格式无效。");topic=Rules.Required(value.GetString()??"","帮助主题",40);}else CheckObject(args);
     var visible=AgentHelpCatalog.For(audience);var selected=AgentHelpCatalog.For(audience,topic??"overview");
     return(Text:JsonSerializer.Serialize(new{version=AgentHelpCatalog.Version,topics=visible.Select(t=>new{t.Key,t.Title}),instructions=selected,stateActionsEnabled=(await db.AgentPolicyAsync(a.CompanyId)).EnableStateActions,scope="仅为使用说明；链接来自系统目录，目标页面仍重新鉴权，不代表已执行任何业务操作。",unavailable=selected.Count==0},ContextJson),Prepared:false);
    }
    var c=await Access(db,a,conversation);var guard=deferredGuard??JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;
    if(call.Name=="list_inbox")return await QueryInbox(db,a,c,args);
    if(BusinessAgentReads.ByName.TryGetValue(call.Name,out var sharedRead))
    {
     if(call.Name=="search_people" && args.TryGetProperty("documentId",out var targetId) && targetId.ValueKind==JsonValueKind.String && targetId.TryGetGuid(out var target)
        && !guard.Documents.Any(d=>d.Kind==OptionalText(args,"kind") && d.Id==target))
         throw new ToolArgumentsException("$.documentId",expected:"已查询的同类型单据 UUID");
     var read=await sharedRead.Read(db,a,audience,args,guard);
     if(deferredGuard is null)await db.UpdateAgentGuardAsync(a,conversation,guard);
     return read;
    }
    if(call.Name=="prepare_template_action")return await PrepareTemplateAction(db,a,executor,audience,c,running,args,guard);
    if(call.Name=="list_conversation_files")
    {
     CheckOptional(args,[],"beforeSequence");
     long? before=args.TryGetProperty("beforeSequence",out var cursor)?ReadInteger(cursor,"$.beforeSequence"):null;
     if(before is <=0)throw new ToolArgumentsException("$.beforeSequence",expected:"前一页返回的正整数游标");
     var page=await SharedFilePage(db,a,c,audience,before);
     guard.Files.UnionWith(page.Items.Select(f=>f.Id));
     if(deferredGuard is null)await db.UpdateAgentGuardAsync(a,conversation,guard);
     return(JsonSerializer.Serialize(new{items=page.Items.Select(FileInfo),nextBeforeSequence=page.NextBeforeSequence,scope="当前会话共同可见文件；不是业务凭证"},ContextJson),false);
    }
    if(call.Name=="search_sales_skus")return await QuerySalesSkus(db,a,audience,conversation,args,guard,queryVector,deferredGuard is null);
    if(call.Name=="search_knowledge")return await QueryKnowledge(db,a,audience,conversation,args,guard,queryVector);
    if(call.Name is "list_products" or "get_product" or "get_products")return await QueryProducts(db,a,audience,conversation,call,args,guard,queryVector,deferredGuard is null);
    if(call.Name is "list_customers" or "get_customer")return await QueryCustomers(db,a,audience,conversationData,call.Name,args,guard,deferredGuard is null);
    if(call.Name is "list_customer_activities" or "check_customer_follow_up")return await QueryCustomerActivities(db,a,audience,conversation,call.Name,args,guard,deferredGuard is null,queryVector);
    if(call.Name=="prepare_customer_activity")return await PrepareCustomerActivity(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="list_signing_parties")return await QuerySigningParties(db,a,audience,conversation,args,guard,deferredGuard is null);
    if(call.Name=="prepare_sharing")return await PrepareSharing(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_work_item")return await PrepareWorkItem(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_delivery_action")return await PrepareDeliveryAction(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_document_comment")return await PrepareDocumentComment(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_copy_document")return await PrepareCopyDocument(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_order_delivery")return await PrepareOrderDelivery(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_attachment_action")return await PrepareAttachmentAction(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_record_deletion")return await PrepareRecordDeletion(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_parameter_definition")return await PrepareParameterDefinition(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_product_image")return await PrepareProductImage(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_knowledge_scope")return await PrepareKnowledgeScope(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_knowledge_version")return await PrepareKnowledgeVersion(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_knowledge_action")return await PrepareKnowledgeAction(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_knowledge_correction")return await PrepareKnowledgeCorrection(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name is "get_service_completions" or "prepare_service_completion" or "prepare_service_reversal")return await ServiceWorkTool(db,a,executor,audience,conversation,running,call.Name,args,guard);
    if(call.Name is "prepare_product_alias_submission" or "prepare_product_alias_review" or "prepare_product_alias_disable")return await PrepareProductAlias(db,a,executor,audience,conversation,running,call.Name,args,guard);
    if(call.Name=="prepare_signing_party")return await PrepareSigningParty(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="list_knowledge_documents")return await ListKnowledgeDocuments(db,a,audience,conversation,args,guard);
    if(call.Name=="prepare_knowledge_access")return await PrepareKnowledgeAccess(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_product_document")return await PrepareKnowledgePublication(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_product_document_link")return await PrepareKnowledgeLink(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_quotation_conversion")return await PrepareConversion(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name is "prepare_customer_update" or "prepare_product_update" or "prepare_sku_prices" or "prepare_sku_delete" or "prepare_product_parameters" or "prepare_product_specifications")return await PrepareMaintenance(db,a,executor,audience,conversation,running,call.Name,args,guard);
    if(call.Name=="prepare_product_category")return await PrepareCategory(db,a,executor,audience,conversation,running,args,references,guard);
    if(call.Name=="prepare_product_brand")return await PrepareProductBrand(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="list_product_categories"){CheckOptional(args,[],"categoryId");var categories=(await db.CategoriesAsync(a.CompanyId)).ToArray();references.Categories.UnionWith(categories.Where(c=>c.Active).Select(c=>c.Id));foreach(var category in categories)guard.Categories[category.Id]=category.Version;
     Guid? requestedCategory=null;if(args.TryGetProperty("categoryId",out var categoryNode)&&categoryNode.ValueKind!=JsonValueKind.Null){requestedCategory=ReadReference(categoryNode,"$.categoryId");var selected=categories.SingleOrDefault(category=>category.Id==requestedCategory)??throw new ToolArgumentsException("$.categoryId",expected:"已查询的启用分类 id",actual:"分类不存在");}
     var definitions=requestedCategory is Guid categoryId?await db.ParameterDefinitionsAsync(a.CompanyId,categoryId):[];foreach(var definition in definitions)guard.ParameterDefinitions[definition.Id]=definition.Version;
     // 分类和定义版本是后续参数准备、分类修改和删除的引用凭证，读工具也必须落库。
     if(deferredGuard is null)await db.UpdateAgentGuardAsync(a,conversation,guard);
     return(JsonSerializer.Serialize(new{items=categories.Select(c=>new{c.Id,c.Name,c.ParentId,c.Active,c.Version}),parameters=requestedCategory is null?(object?)null:definitions.Select(d=>new{d.Id,d.CategoryId,d.Key,d.Label,d.Kind,d.Unit,d.Required,d.SortOrder,d.Active,d.Version}),units=ProductUnits.All,scope=requestedCategory is null?"分类目录；指定 categoryId 时返回该分类的参数定义":"仅返回指定分类的参数定义"},ContextJson),false);}
    if(call.Name is "prepare_customer" or "prepare_product")return await PrepareMasterData(db,a,executor,audience,conversation,running,args,references,call.Name[8..]);
    if(call.Name=="prepare_operations")return await PrepareOperations(db,a,executor,audience,conversationData,running,args,references,token,afterSteps);
    if(call.Name=="prepare_contract_body_output")return await PrepareContractOutput(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_file_rename")return await PrepareFileRename(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_file_attachment")return await PrepareFileAttachment(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_artifact_knowledge")return await PrepareArtifactKnowledge(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_artifact")return await PrepareArtifact(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_business_action")return await PrepareAction(db,a,executor,audience,conversationData,running,args);
    if(IsDocumentTool(call.Name))return await QueryDocuments(db,a,conversation,call,args,guard,audience,conversationData.Kind=="group",queryVector,deferredGuard is null,executor);
    if(call.Name is "search_customers" or "search_products")
    {
     var view=ReadSearchView(args,conversationData.Kind=="group"&&call.Name=="search_customers");
     if(call.Name=="search_products")CheckOptional(args,["search"],"page","view");
     else CheckOptional(args,["search"],"match","page","collectionStatus","view");
     var search=ReadText(args.GetProperty("search"),"$.search").Trim();
     if(search.Length>100||search.Length==0&&!args.TryGetProperty("collectionStatus",out _))throw ArgumentError("$.search","1～100 字的非空名称或编码查询词；从本次需求或相关已读资料取实际线索，核对已有资料后仍无线索才询问，不能用空字符串查询全部",args.GetProperty("search"));
     if(call.Name=="search_customers")
     {
      var input=args.Deserialize<BusinessAgentQueries.CustomerSearch>(ContextJson)!;
      var found=await BusinessAgentQueries.SearchCustomers(db,a,audience,input,queryVector,conversationData.Kind=="group",view);
      guard.Customers.UnionWith(found.Items.Select(c=>c.Id));
      guard.ReceiptContracts.UnionWith(found.ReceiptContracts);
      if(deferredGuard is null)await db.UpdateAgentGuardAsync(a,conversation,guard);
      return(JsonSerializer.Serialize(found.Result,ContextJson),false);
     }
     var query=new ProductQuery{Search=search,Status="active",PageSize=10,BusinessSearch=BusinessSearchService.Context(queryVector,audience)};
     if(args.TryGetProperty("page",out var pageValue)){var requestedPage=ReadInteger(pageValue,"$.page");if(requestedPage is <1 or >1000000)throw new ToolArgumentsException("$.page",expected:"1～1000000 的整数");query.Page=(int)requestedPage;}query.Validate();
     var products=await db.ProductPageAsync(a.CompanyId,query,includeSkuExamples:view==SearchView.Detail);var items=new List<object>();
     var priceVisible=view==SearchView.Detail&&audience.CanAll("product.price.read");
     if(view!=SearchView.Count)foreach(var item in products.Items){
      if(view==SearchView.Summary){
       items.Add(new{item.Id,item.Code,item.Name,item.Unit,item.Version,item.Active,item.MatchKind});
       continue;
      }
      var p=(await db.ProductAsync(a.CompanyId,item.Id,priceVisible))!;
      var row=new Dictionary<string,object?>{["id"]=p.Id,["matchKind"]=item.MatchKind,["code"]=p.Code,["name"]=p.Name,["active"]=p.Active,["tags"]=p.Tags,["unit"]=p.Unit,["version"]=p.Version,["description"]=p.Description,["matchedSkus"]=item.MatchedSkus,["pricingScope"]="default_sku",["priceStatus"]=!priceVisible?"restricted":p.DefaultSkuPrices is not {Count:>0}?"unconfigured":"visible"};
      if(priceVisible&&p.DefaultSkuPrices is {Count:>0}){row["defaultSkuPrices"]=p.DefaultSkuPrices;row["defaultSkuPriceVersion"]=p.DefaultSkuPriceVersion;row["currency"]="CNY";row["priceBasis"]=p.DefaultSkuPrices.Any(t=>t.GrossUnitPrice.HasValue)?"per_tier":"tax_exclusive";}
      items.Add(row);
      RememberSpecifications(guard,p.Id,p.Version,item.MatchedSkus.Select(s=>new ProductSpecification{Id=s.Id,Version=s.Version}));
     }
     guard.ProductPrices|=priceVisible;guard.Products.UnionWith(products.Items.Select(p=>p.Id));
     if(deferredGuard is null)await db.UpdateAgentGuardAsync(a,conversation,guard);
     if(view==SearchView.Count)return(JsonSerializer.Serialize(BusinessAgentQueries.CountResult("product",products.SearchMode,products.Total),ContextJson),false);
     var hasMoreCandidates=(long)products.Page*products.PageSize<products.Total;
     if(view==SearchView.Summary)return(JsonSerializer.Serialize(new{mode=products.SearchMode,products.Total,products.Page,hasMoreCandidates,items},ContextJson),false);
     return(Text:JsonSerializer.Serialize(new{mode=products.SearchMode,products.Total,products.Page,products.PageSize,hasMoreCandidates,items,matchKinds="exact_match: 编码、名称或别名精确命中；keywords: 字面匹配；product_context: 资料内容匹配；semantic_candidate: 语义候选"},ContextJson),Prepared:false);
    }
    if(call.Name is "prepare_quotation_update" or "prepare_order_update")return await PrepareCommercialUpdate(db,a,executor,audience,conversation,turn,running,args,guard,call.Name=="prepare_quotation_update"?"quotation":"order");
    if(call.Name=="prepare_contract_update")return await PrepareContractUpdate(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="prepare_invoice")return await PrepareInvoice(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_receipt")return await PrepareReceipt(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_contract_archive")return await PrepareContractArchive(db,a,executor,audience,conversation,running,args,guard);
    if(call.Name=="prepare_contract")return await PrepareContract(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="prepare_shipment_follow_up")return await PrepareShipmentFollowUp(db,a,executor,audience,conversationData,running,args,guard);
    if(call.Name=="prepare_shipment_update")return await PrepareShipmentUpdate(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="prepare_shipment")return await PrepareShipment(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="search_loans")return await QueryLoans(db,a,conversation,audience,args,guard,deferredGuard is null);
    if(call.Name=="get_loan")return await GetLoan(db,a,conversation,audience,args,guard,deferredGuard is null);
    if(call.Name=="prepare_loan")return await PrepareLoan(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="prepare_loan_update")return await PrepareDocumentCorrection(db,a,executor,audience,conversation,turn,running,args,guard,"loan","loanId");
    if(call.Name=="prepare_loan_return")return await PrepareLoanReturn(db,a,executor,audience,conversation,turn,running,args,guard);
    if(call.Name=="prepare_loan_close")return await PrepareLoanClose(db,a,executor,audience,conversation,turn,running,args,guard);
    var kind=call.Name[8..];var draft=await ReadNewCommercialDraft(db,executor,audience,args,references,kind,guard);
    ResourceAuthorization.For(kind,DocumentOwners.Access(executor,draft.OwnerId)).RequireAll(audience,kind+".amount.read");
    var preview=await SalesService.PrepareAgentDraftAsync(db,executor,kind,draft);var payload=JsonSerializer.Serialize(draft,draft.GetType());var previewJson=JsonSerializer.Serialize(preview);var proposal=new AgentProposal{Id=Guid.NewGuid(),ConversationId=conversation,TurnId=turn,RequestedBy=a.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind=kind,PayloadJson=payload,PreviewJson=previewJson,Hash=Hash(new{Kind=kind,Payload=payload,Preview=previewJson})};
    await db.AddAgentProposalAsync(a,proposal);return(Text:"已准备提案，尚未保存。",Prepared:true);
 }

}
