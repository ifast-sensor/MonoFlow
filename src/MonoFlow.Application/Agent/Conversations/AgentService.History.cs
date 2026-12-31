using System.Text.Json;
using Microsoft.Extensions.Logging;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddHistoryTools(List<AgentTool> tools)
 {
  tools.Add(new("search_conversation_history","当前会话按时间倒序查可见消息。query 为空列最近对话，另传 answersOnly=true、limit=1 找最近成功答复。非空关键词同时匹配消息和工具回执，按 turnId 和 round 回读。历史仅供参考。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"query":{"type":"string","maxLength":100},"answersOnly":{"type":"boolean"},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":10}},"required":["query","offset","limit"]}""")));
  tools.Add(new("read_conversation_message","按 turnId 分段读可见原文。input 为用户消息，answer 为小易回复，progress 不填 round 列工具目录，指定 round 读该次结果全文，callIndex 定位批量子项。native 读原生工具证据。进度可查本轮已完成调用，不嵌套历史检索。offset/limit 按字符，按 nextOffset 续读。回读不能刷新版本或授权。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"turnId":{"type":"string","format":"uuid"},"part":{"type":"string","enum":["input","answer","progress","native"]},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":8000},"round":{"type":"integer","minimum":1,"maximum":2147483647},"callIndex":{"type":"integer","minimum":0,"maximum":7}},"required":["turnId","part","offset","limit"]}""")));
 }

 // 自动上下文与模型主动回读共用历史可见性校验；历史内容可读不等于获得当前操作授权。
 static async Task<long> SharedHistoryCutoff(IWorkspace db,Actor actor,AgentConversation conversation)
  =>conversation.Kind=="group"?(await db.ConversationMembersAsync(actor,conversation.Id)).Max(m=>m.JoinedAfter):0;
 static async Task<IReadOnlyList<AgentTurn>> AuthorizedHistory(IWorkspace db,Actor actor,AgentConversation conversation,IReadOnlyList<Actor> audience,IReadOnlyList<AgentTurn> turns)
 {
  var group=conversation.Kind=="group";var cutoff=await SharedHistoryCutoff(db,actor,conversation);var proposals=await db.AgentProposalsAsync(actor,conversation.Id);var safe=new List<AgentTurn>();var checkedAccess=new Dictionary<string,HistorySourceAccess>();
  // Ordinary failed turns retain completed call/result pairs just like personal chat. A turn
  // interrupted by an audience/context change must never bring its old shared context back.
  var stamp=group?AudienceStamp(audience):"";
  foreach(var t in turns.Where(t=>t.State!="running"&&(!group||t.Sequence>cutoff&&(t.State=="ready"||t.ContextRevision==conversation.ContextRevision&&t.AudienceStamp==stamp))))
  {
   var readable=true;foreach(var viewer in audience)if(!await CanReadTurn(db,viewer,t,proposals,checkedAccess)){readable=false;break;}if(readable)safe.Add(t);
  }
  return safe;
 }
 static bool HasAnswer(AgentTurn turn)=>turn.State=="ready"&&turn.InvokeAgent&&!string.IsNullOrWhiteSpace(turn.Answer);
 static object ReceiptIndex(AgentToolResult receipt)
 {
  using var json=JsonDocument.Parse(receipt.OutlineJson);
  string? Field(string key)=>json.RootElement.TryGetProperty(key,out var v)&&v.ValueKind==JsonValueKind.String?ConversationText.Compact(v.GetString()!,80):null;
  var documents=json.RootElement.TryGetProperty("sources",out var sources)&&sources.ValueKind==JsonValueKind.Object
   &&sources.TryGetProperty("documents",out var docs)&&docs.ValueKind==JsonValueKind.Array
    ?docs.EnumerateArray().Take(3).Select(d=>d.Clone()).ToArray():null;
  return new{receipt.Round,receipt.Tool,receipt.ObservedAt,status=Field("status"),reason=Field("reason"),documents};
 }
 static async Task<(string Text,bool Prepared)> RecallHistory(IWorkspace db,Actor actor,AgentConversation conversation,AgentTurn running,IReadOnlyList<Actor> audience,string tool,JsonElement args,AgentTurnReferences references)
 {
  var before=(await db.AgentTurnsAsync(actor,conversation.Id)).TakeWhile(t=>t.Id!=running.Id).ToArray();
  var history=await AuthorizedHistory(db,actor,conversation,audience,before);
  const string scope="仅当前会话、本轮之前且当前受众可见的历史。历史消息与回复仅供参考；工具回执保留原查询时间和版本，回读不是刷新，也不授予写入权限。progress 未指定 round 仅列工具目录，toolMatches 是工具回执命中，读取全文用 read_conversation_message(part=progress,turnId,round,offset,limit)。";
  if(tool=="search_conversation_history")
  {
   CheckOptional(args,["query","offset","limit"],"answersOnly");
   var query=ReadText(args.GetProperty("query"),"$.query").Trim();
   var answersOnly=args.TryGetProperty("answersOnly",out var only)&&ReadBoolean(only,"$.answersOnly");
   var offset=args.GetProperty("offset").GetInt32();var limit=args.GetProperty("limit").GetInt32();
   if(query.Length>100||offset<0||limit is <1 or >10)throw new RuleViolation("历史消息查询参数无效。");
   var matches=history.Reverse().Where(t=>!answersOnly||HasAnswer(t))
    .Where(t=>query.Length==0||t.Input.Contains(query,StringComparison.OrdinalIgnoreCase)||t.Answer.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
   string Excerpt(string text){var start=text.IndexOf(query,StringComparison.OrdinalIgnoreCase);if(start<0)return "";start=Math.Max(0,start-80);return text.Substring(start,Math.Min(400,text.Length-start));}
   var items=matches.Skip(offset).Take(limit).Select(t=>new{turnId=t.Id,sentAt=t.CreatedAt,author=t.AuthorName,state=t.State,sourcesUnavailable=t.UnavailableSources.Count>0,inputExcerpt=Excerpt(t.Input),answerExcerpt=Excerpt(t.Answer)}).ToArray();
   IReadOnlyList<AgentToolResultMatch> toolMatches=query.Length==0||answersOnly?[]:
    await db.SearchAgentToolResultsAsync(actor,history.Select(t=>t.Id).ToArray(),query,offset,limit);
   return(JsonSerializer.Serialize(new{scope,total=matches.Length,offset,nextOffset=(long)offset+items.Length<matches.Length?(int?)(offset+items.Length):null,items,toolMatches=toolMatches.Select(m=>new{turnId=m.TurnId,round=m.Round,tool=m.Tool,excerpt=m.Excerpt}),toolNextOffset=toolMatches.Count==limit?(int?)(offset+limit):null},ContextJson),false);
  }
  CheckOptional(args,["turnId","part","offset","limit"],"round","callIndex");var id=args.GetProperty("turnId").GetGuid();var part=args.GetProperty("part").GetString();var startAt=args.GetProperty("offset").GetInt32();var size=args.GetProperty("limit").GetInt32();
  if(part is not ("input" or "answer" or "progress" or "native")||startAt<0||size is <1 or >8000)throw new RuleViolation("历史消息分页参数无效。");
  var item=id==running.Id&&part is ("progress" or "native")?running:history.SingleOrDefault(t=>t.Id==id)??throw new RuleViolation("历史消息不存在或不可访问。");
  string body;var evidence=new List<(string Tool,JsonElement Result)>();
  if(part=="progress"){
   if(args.TryGetProperty("round",out var requestedRound)){
    var round=(int)ReadInteger(requestedRound,"$.round");if(round<1)throw new ToolArgumentsException("$.round");
    var result=(await db.AgentToolResultsAsync(actor,id,true,round)).SingleOrDefault()??throw new RuleViolation("工具结果不存在或尚未完成。");body=result.Result;
    if(args.TryGetProperty("callIndex",out var requestedIndex)){
     var index=(int)ReadInteger(requestedIndex,"$.callIndex");using var parsed=JsonDocument.Parse(body);
     if(result.Tool!="run_tools"||index is <0 or >=8||!parsed.RootElement.TryGetProperty("items",out var items))throw new ToolArgumentsException("$.callIndex");
     var selected=items.EnumerateArray().SingleOrDefault(x=>x.GetProperty("index").GetInt32()==index);if(selected.ValueKind==JsonValueKind.Undefined)throw new RuleViolation("批量子结果不存在。");body=selected.GetRawText();
     if(selected.GetProperty("status").GetString()=="completed")evidence.Add((selected.GetProperty("tool").GetString()!,selected.GetProperty("result").Clone()));
    }else evidence.Add((result.Tool,JsonSerializer.Deserialize<JsonElement>(body)));
   }else{
    if(args.TryGetProperty("callIndex",out _))throw new ToolArgumentsException("$.round",expected:"读取批量子结果时必须指定 round");
    var index=(await db.AgentToolResultsAsync(actor,id)).Select(ReceiptIndex);
    body=JsonSerializer.Serialize(index,ContextJson);
   }
  }else{
   if(args.TryGetProperty("round",out _)||args.TryGetProperty("callIndex",out _))throw new ToolArgumentsException("$.part",expected:"仅 progress 可定位工具结果");
   body=part switch{"input"=>item.Input,"answer"=>item.Answer,_=>JsonSerializer.Serialize(await db.AgentNativeToolResultsAsync(actor,id),ContextJson)};
  }
  if(startAt>body.Length)throw new RuleViolation("历史消息分页参数无效。");
  // Avoid breaking an emoji's UTF-16 pair at a page boundary.
  if(startAt>0&&startAt<body.Length&&char.IsLowSurrogate(body[startAt])&&char.IsHighSurrogate(body[startAt-1]))startAt--;
  var length=Math.Min(size,body.Length-startAt);if(length>0&&startAt+length<body.Length&&char.IsHighSurrogate(body[startAt+length-1]))length=length==1?2:length-1;
  // 仅恢复明确定位且完整返回的成功回执；普通文本或截断分页不提升为工具证据。
  if(startAt==0&&length==body.Length&&item.UnavailableSources.Count==0)foreach(var receipt in evidence)if(ReusableQuery(receipt.Tool)||receipt.Tool=="run_tools")ObserveReferences(references,receipt.Tool,receipt.Result);
  var attachments=(await db.ConversationTurnFilesAsync(actor,conversation.Id)).Where(f=>f.TurnId==id).ToArray();
  var outcomes=(await db.AgentProposalsAsync(actor,conversation.Id)).Where(p=>p.TurnId==id).Select(p=>Outcome(p)).ToArray();
  {var guard=JsonSerializer.Deserialize<AgentGuard>(conversation.GuardJson)!;MergeGuard(guard,JsonSerializer.Deserialize<AgentGuard>(item.GuardJson)!);await db.UpdateAgentGuardAsync(actor,conversation.Id,guard);}
  return(JsonSerializer.Serialize(new{scope=id==running.Id?"本轮已完成的授权调用，progress 指定 round 读结果。原查询时间和版本不变。":scope,source=new{conversationId=conversation.Id,turnId=id,part},sentAt=item.CreatedAt,authorId=item.AuthorId,author=item.AuthorName,state=item.State,sourcesUnavailable=item.UnavailableSources.Count>0,continuationProposalId=item.ContinuationProposalId,offset=startAt,totalCharacters=body.Length,nextOffset=startAt+length<body.Length?(int?)(startAt+length):null,text=body.Substring(startAt,length),attachments,outcomes},ContextJson),false);
 }
 static Task CheckGuard(IWorkspace db,Actor a,AgentGuard guard,Dictionary<string,HistorySourceAccess>? checkedAccess=null)=>CheckHistoryGuard(db,a,guard,checkedAccess,null);
 static async Task CheckHistoryGuard(IWorkspace db,Actor a,AgentGuard guard,Dictionary<string,HistorySourceAccess>? checkedAccess,HashSet<string>? unavailable)
 {
  async Task VerifySource(string resource,Func<Task<bool>> check,string? identity=null){identity??=resource;var key=a.Id+"/"+resource;if(checkedAccess is not null&&checkedAccess.TryGetValue(key,out var state)){if(state==HistorySourceAccess.Denied){var denied=new RuleViolation("引用资料访问校验未通过。");denied.Data["HistorySource"]=resource;throw denied;}if(state==HistorySourceAccess.Unavailable)unavailable?.Add(identity);return;}try{var available=await check();if(!available)unavailable?.Add(identity);if(checkedAccess is not null)checkedAccess[key]=available?HistorySourceAccess.Available:HistorySourceAccess.Unavailable;}catch(RuleViolation ex){ex.Data["HistorySource"]=resource;if(checkedAccess is not null)checkedAccess[key]=HistorySourceAccess.Denied;throw;}}
  Task Verify(string resource,Func<Task> check)=>VerifySource(resource,async()=>{await check();return true;});
  // 批量核验时复用同一份 checkedAccess 语义：缓存命中直接返回，未命中按资源类型一次查完。
  bool Cached(string resource,string identity){var key=a.Id+"/"+resource;if(checkedAccess is not null&&checkedAccess.TryGetValue(key,out var state)){if(state==HistorySourceAccess.Denied){var denied=new RuleViolation("引用资料访问校验未通过。");denied.Data["HistorySource"]=resource;throw denied;}if(state==HistorySourceAccess.Unavailable)unavailable?.Add(identity);return true;}return false;}
  void Store(string resource,bool available,string identity){if(!available)unavailable?.Add(identity);if(checkedAccess is not null)checkedAccess[a.Id+"/"+resource]=available?HistorySourceAccess.Available:HistorySourceAccess.Unavailable;}
  void Deny(string resource){if(checkedAccess is not null)checkedAccess[a.Id+"/"+resource]=HistorySourceAccess.Denied;}
  if(guard.InternalMemory&&a.IsCustomer)throw new RuleViolation("企业记忆仅限内部成员。");
  if(guard.PastTurns.Count>0)await VerifyPastTurns(db,a,guard.PastTurns,checkedAccess);
  CheckTemplateHistory(a,guard);
  foreach(var entry in guard.MasterEdits.Keys.Where(k=>k.StartsWith("product_alias/",StringComparison.Ordinal)))await Verify(entry,async()=>{var item=await db.AliasSubmissionAsync(a.CompanyId,Guid.Parse(entry[14..]))??throw new RuleViolation("叫法提交不存在。");a.Require("product.view");});
  if(guard.MasterEdits.ContainsKey("alias_queue"))a.Require("product.alias.review");
  foreach(var entry in guard.MasterEdits.Keys.Where(k=>k.StartsWith("signing_party/",StringComparison.Ordinal)))await Verify(entry,async()=>{SigningPartyService.RequireRead(a);var party=await db.SigningPartyAsync(a.CompanyId,Guid.Parse(entry[14..]))??throw new RuleViolation("签约主体不存在。");if(!party.Active)a.Require("business.setting");});
  foreach(var entry in guard.MasterEdits.Keys.Where(k=>k.StartsWith("signing_party_choice/",StringComparison.Ordinal)))await Verify(entry,async()=>{
   if(!CanChooseSigningParty(a))throw new RuleViolation("没有选择签约主体的权限。");
   if(await db.SigningPartyAsync(a.CompanyId,Guid.Parse(entry["signing_party_choice/".Length..])) is not {Active:true})throw new RuleViolation("签约主体已停用或不存在。");
  });
  var pendingDocuments=guard.KnowledgeDocuments.Distinct().Where(id=>!Cached("knowledge-document/"+id,"knowledge-document/"+id)).ToArray();
  if(pendingDocuments.Length>0){var documents=new Dictionary<Guid,KnowledgeDocument>();foreach(var document in await db.KnowledgeDocumentsHistoryAsync(a.CompanyId,pendingDocuments))documents.TryAdd(document.Id,document);foreach(var id in pendingDocuments){var resource="knowledge-document/"+id;try{if(!documents.TryGetValue(id,out var document))throw new RuleViolation("资料访问范围无法核验。");if(!KnowledgeAccess.CanReadHistory(a,document))throw new RuleViolation("资料已不在当前授权范围。");Store(resource,document.RemovedAt is null,resource);}catch(RuleViolation ex){ex.Data["HistorySource"]=resource;Deny(resource);throw;}}}
  foreach(var id in guard.Artifacts)await VerifySource("artifact/"+id,()=>AgentArtifactService.HistoryAvailableWithinAsync(db,a,id));
  foreach(var id in guard.Outputs)await VerifySource("output/"+id,()=>HistoryDocumentOutput(db,a,id));
  var pendingFiles=guard.Files.Distinct().Where(id=>!Cached("file/"+id,"file/"+id)).ToArray();
  if(pendingFiles.Length>0){var files=new Dictionary<Guid,ConversationFile>();foreach(var file in await db.ConversationFilesHistoryAsync(a,pendingFiles))files.TryAdd(file.Id,file);foreach(var id in pendingFiles){var resource="file/"+id;try{if(!files.TryGetValue(id,out var file))throw new RuleViolation("会话原件访问范围无法核验。");Store(resource,file.RemovedAt is null,resource);}catch(RuleViolation ex){ex.Data["HistorySource"]=resource;Deny(resource);throw;}}}
  foreach(var id in guard.AttachmentReads)await VerifySource("attachment-read/"+id,()=>AttachmentService.HistoryAvailableWithinAsync(db,a,id));
  var pendingReferences=guard.Knowledge.Where(k=>!Cached("knowledge/"+k.ChunkId+"/"+k.VersionId+"/"+k.Sha256,"knowledge/"+k.ChunkId)).ToArray();
  if(pendingReferences.Length>0){var facts=new Dictionary<(Guid,Guid,string),KnowledgeHistoryFact>();foreach(var fact in await db.KnowledgeHistoryAsync(a,pendingReferences))facts.TryAdd((fact.ChunkId,fact.VersionId,fact.Sha256),fact);foreach(var k in pendingReferences){var resource="knowledge/"+k.ChunkId+"/"+k.VersionId+"/"+k.Sha256;var identity="knowledge/"+k.ChunkId;try{if(!facts.TryGetValue((k.ChunkId,k.VersionId,k.Sha256),out var fact)||!fact.VersionFound)throw new RuleViolation("引用版本的访问范围无法核验。");if(!fact.DocumentFound)throw new RuleViolation("资料访问范围无法核验。");var document=new KnowledgeDocument{CompanyId=fact.DocumentCompanyId!.Value,OwnerId=fact.DocumentOwnerId!.Value,Visibility=fact.DocumentVisibility!,PublishedVersionId=fact.PublishedVersionId,RemovedAt=fact.RemovedAt};if(!KnowledgeAccess.CanReadHistory(a,document)||a.IsCustomer&&fact.PublishedVersionId!=k.VersionId)throw new RuleViolation("资料已不在当前授权范围。");Store(resource,fact.RemovedAt is null&&fact.ChunkVisible&&fact.ChunkMatches,identity);}catch(RuleViolation ex){ex.Data["HistorySource"]=resource;Deny(resource);throw;}}}
  // Older turns stored only work-item references; revalidate their current document permissions too.
  foreach(var id in guard.WorkItems.Keys)await VerifySource("work-item/"+id,()=>HistoryDocumentWorkItem(db,a,id));
  static string DocumentKey(string kind,Guid id,bool amounts)=>$"{kind}/{id}/{amounts}";
  Task VerifyDocument(AgentDocumentReference d)=>VerifySource(DocumentKey(d.Kind,d.Id,d.Amounts),()=>HistoryDocument(db,a,d),$"{d.Kind}/{d.Id}");
  foreach(var d in guard.Documents)await VerifyDocument(d);
  // 汇总可能涉及多份合同。批量核验原始来源，未命中的沿用单据历史校验（含已删除单据）。
  if(a.IsCustomer&&guard.ReceiptContracts.Count>0)throw new RuleViolation("回款资料已不在授权范围。");
  var pendingReceipts=guard.ReceiptContracts.Where(id=>!Cached(DocumentKey("contract",id,true),$"contract/{id}")).ToArray();
  if(pendingReceipts.Length>0){
   var readable=(await db.ReadableReceiptContractsAsync(a,pendingReceipts)).ToHashSet();
   foreach(var id in pendingReceipts){
    if(readable.Contains(id))Store(DocumentKey("contract",id,true),true,$"contract/{id}");
    else await VerifyDocument(new("contract",id,"",true));
   }
  }
  foreach(var customer in guard.Customers)await Verify("customer/"+customer,async()=>{var data=await db.CustomerAsync(a.CompanyId,customer);if(data is null||!ResourceAuthorization.For("customer",data.Access).Can(a,"customer.view"))throw new RuleViolation("引用资料已不在授权范围。");});
  foreach(var id in guard.LoanEdits.Keys)await Verify("loan/"+id,async()=>{await LoanService.Load(db,a,id);});
  if(guard.Products.Count>0)a.Require("product.view");if(guard.ProductPrices)a.Require("product.price.read");
 }
 // 合并历史只补充依据，不能让旧回合覆盖刚读取或刚保存的新版本。
 static void MergeGuard(AgentGuard target,AgentGuard source)
 {
  static void Versions<TKey>(Dictionary<TKey,long> to,Dictionary<TKey,long> from) where TKey:notnull{foreach(var entry in from)to[entry.Key]=Math.Max(to.GetValueOrDefault(entry.Key),entry.Value);}
  Versions(target.WorkItems,source.WorkItems);Versions(target.Templates,source.Templates);
  target.PastTurns.UnionWith(source.PastTurns);target.InternalMemory|=source.InternalMemory;
  target.ReceiptContracts.UnionWith(source.ReceiptContracts);
  target.Files.UnionWith(source.Files);target.AttachmentReads.UnionWith(source.AttachmentReads);
  foreach(var entry in source.OutputSelections)if(!target.OutputSelections.TryGetValue(entry.Key,out var selected)||selected.Version<=entry.Value.Version)target.OutputSelections[entry.Key]=entry.Value;
  target.Outputs.UnionWith(source.Outputs);target.Artifacts.UnionWith(source.Artifacts);target.KnowledgeDocuments.UnionWith(source.KnowledgeDocuments);
  foreach(var entry in source.MasterEdits.Where(p=>p.Key.StartsWith("product/",StringComparison.Ordinal)))if(Guid.TryParse(entry.Key[8..],out var product))RememberSpecifications(target,product,entry.Value,[]);
  foreach(var entry in source.MasterEdits){
   if(entry.Key.StartsWith("specification/",StringComparison.Ordinal)){
    var parts=entry.Key.Split('/');if(parts.Length==3&&target.MasterEdits.GetValueOrDefault("product/"+parts[1])>source.MasterEdits.GetValueOrDefault("product/"+parts[1]))continue;
   }
   target.MasterEdits[entry.Key]=Math.Max(target.MasterEdits.GetValueOrDefault(entry.Key),entry.Value);
  }
  foreach(var k in source.Knowledge)if(!target.Knowledge.Any(x=>x.ChunkId==k.ChunkId))target.Knowledge.Add(k);
  Versions(target.CommercialEdits,source.CommercialEdits);Versions(target.ShipmentEdits,source.ShipmentEdits);Versions(target.ContractEdits,source.ContractEdits);Versions(target.LoanEdits,source.LoanEdits);
  target.ContractSources.UnionWith(source.ContractSources);target.ShipmentSources.UnionWith(source.ShipmentSources);target.Customers.UnionWith(source.Customers);target.Products.UnionWith(source.Products);target.ProductPrices|=source.ProductPrices;
  foreach(var d in source.Documents)Remember(target,d.Kind,d.Id,d.Number,d.Amounts);
 }

 static async Task<bool> CanReadTurn(IWorkspace db,Actor a,AgentTurn t,IReadOnlyList<AgentProposal> proposals,Dictionary<string,HistorySourceAccess>? checkedAccess=null,Action<Actor,AgentTurn,string,RuleViolation>? onFailure=null)
 {
  var stage="sources";
  try{
   var guard=JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!;await CheckHistoryGuard(db,a,guard,checkedAccess,t.UnavailableSources);
   foreach(var p in proposals.Where(p=>p.TurnId==t.Id||p.Id==t.ContinuationProposalId)){stage=$"proposal/{p.Id}/{p.Kind}/{p.Operation}/{p.State}";await CheckHistoricalProposalRead(db,a,p,guard,t.UnavailableSources);}return true;
  }catch(RuleViolation ex){onFailure?.Invoke(a,t,ex.Data["HistorySource"] is string source?stage+"/"+source:stage,ex);return false;}
 }
 // 日志只记定位信息，不包含回复、提案参数或附件正文；同一服务实例的轮询限频。
 readonly Dictionary<string,long> historyFailures=[];
 void LogHistoryFailure(Actor a,AgentTurn turn,string source,RuleViolation error)
 {
  if(logger is null)return;
  var key=$"{a.Id}/{turn.Id}/{source}/{error.Code}";var now=Environment.TickCount64;
  lock(historyFailures){if(historyFailures.TryGetValue(key,out var logged)&&now-logged<300000)return;if(historyFailures.Count>=128)historyFailures.Clear();historyFailures[key]=now;}
  logger.LogWarning("Agent history access check failed: conversation={Conversation}, turn={Turn}, viewer={Viewer}, source={Source}, code={Code}, reason={Reason}",turn.ConversationId,turn.Id,a.Id,source,error.Code,error.Message);
 }
 async Task<AgentConversationView> AuthorizedView(IWorkspace db,Actor a,AgentConversation c,IReadOnlyList<AgentTurn> turns,IReadOnlyList<AgentProposal> proposals,string revision,bool allowChanges,bool deferHistory)
 {
  var visible=new List<AgentProposal>();var readableTurns=new HashSet<Guid>();var guard=new AgentGuard();var checkedAccess=new Dictionary<string,HistorySourceAccess>();
  IReadOnlyList<Actor> audience=[];try{audience=await Audience(db,a,c);}catch(RuleViolation){}var stamp=audience.Count>0?AudienceStamp(audience):"";
  async Task<bool> CommonRead(AgentTurn turn,IReadOnlyList<AgentProposal> pending)
  {
   async Task<bool> Check(){foreach(var viewer in audience)if(!await CanReadTurn(db,viewer,turn,pending,checkedAccess,LogHistoryFailure))return false;return true;}
   if(c.Kind!="group")return await Check();
   // Only the common verdict is shared, never a viewer's filtered content. Database commits,
   // audience changes and new sources invalidate the key; mutations stay in this transaction.
   var key=Hash(new{revision,a.CompanyId,Conversation=c.Id,c.ContextRevision,stamp,Turn=turn.Id,turn.GuardJson,turn.ContinuationProposalId,Pending=pending});
   return await AgentAudienceChecks.For(database).CheckAsync(key,Check);
  }
  if(c.Kind=="group")foreach(var t in turns.Where(t=>t.State=="running")){var valid=t.ContextRevision==c.ContextRevision&&t.AudienceStamp==stamp&&await CommonRead(t,[]);if(!valid){if(!allowChanges)throw new ViewNeedsWriteException();await db.FinishAgentTurnAsync(a,t.Id,"failed","","群聊成员、授权或业务范围已变化，请重新请求小易。");t.State="failed";t.Error="群聊成员、授权或业务范围已变化，请重新请求小易。";}}
  foreach(var p in proposals.Where(p=>p.State=="pending")){var turn=turns.SingleOrDefault(t=>t.Id==p.TurnId);if(turn is null){if(!allowChanges)throw new ViewNeedsWriteException();await db.ChangeAgentProposalAsync(a,p.Id,"superseded");p.State="superseded";continue;}var valid=c.Kind!="group"||p.ContextRevision==c.ContextRevision&&p.AudienceStamp==stamp;if(!await CommonRead(turn,[p]))valid=false;if(!valid){if(!allowChanges)throw new ViewNeedsWriteException();await db.ChangeAgentProposalAsync(a,p.Id,"superseded");p.State="superseded";}}
  foreach(var t in turns){if(await CanReadTurn(db,a,t,proposals,checkedAccess,LogHistoryFailure)){readableTurns.Add(t.Id);visible.AddRange(proposals.Where(p=>p.TurnId==t.Id));MergeGuard(guard,JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!);}else{t.ContentRestricted=true;t.UnavailableSources.Clear();t.Answer="";t.Error="本条小易内容涉及当前不可访问的业务资料。";t.GuardJson="{}";}}
  foreach(var p in visible.Where(p=>p.State=="pending"&&p.ApprovalReady)){
   LoadConfirmationCard(p,await db.AgentApprovalAsync(a,c.Id,p.Id));
   if(!await CanConfirmProposalAsync(db,a,p))p.ConfirmationBlockedReason="你可以查看此提案，请具备全部操作权限的成员确认。";
  }
  var messageFiles=await db.ConversationTurnFilesAsync(a,c.Id,turns.Select(t=>t.Id).ToArray());
  if(c.Kind=="group")c.GuardJson="{}";else{try{await CheckGuard(db,a,JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!,checkedAccess);}catch(RuleViolation){c.GuardJson=JsonSerializer.Serialize(guard);}}
  foreach(var t in turns){t.Answer=AgentReplyText.ForDisplay(t.Answer);if(c.Kind=="group"){t.GuardJson="{}";t.AudienceStamp="";}t.Attachments=messageFiles.Where(f=>f.TurnId==t.Id).ToArray();}
  // 已结束回合不再回传转发行：started/model 只服务直播中的进度标题，历史里占事件量近三成。
  var finishedTurns=turns.Where(t=>t.State!="running").Select(t=>t.Id).ToHashSet();
  var deferred=deferHistory?ConversationReplyGroup.Build(turns,visible).Where(r=>r.Last.State!="running")
   .SelectMany(r=>r.Turns).Select(t=>t.Id).Where(readableTurns.Contains).ToArray():[];
  var full=readableTurns.Except(deferred).ToArray();
  var events=full.Length==0?[]:await db.AgentEventsAsync(a,c.Id,full);
  var overview=deferred.Length==0?[]:await db.AgentEventsAsync(a,c.Id,deferred,AgentEventPart.Overview);
  return new(c,turns,visible){Events=events.Concat(overview).Where(e=>PublicHistoryEvent(e)&&!(finishedTurns.Contains(e.TurnId)&&e.Kind is "started" or "model")).ToArray(),ViewerId=a.Id,Knowledge=c.Kind=="private"&&c.HasDeletedTurns?[]:guard.Knowledge.DistinctBy(k=>k.ChunkId).Take(100).ToArray(),Members=c.Kind=="group"?await db.ConversationMembersAsync(a,c.Id):[],Documents=c.Kind=="private"&&c.HasDeletedTurns?[]:guard.Documents.DistinctBy(d=>(d.Kind,d.Id)).Take(100).ToArray()};
 }
 static bool PublicHistoryEvent(AgentProgressEvent e)=>e.Kind!="commentary"||!AgentReplyText.IsInternalSummary(e.Text);

 public Task<AgentEventDetails> HistoryDetailsAsync(Guid conversation,IReadOnlyList<Guid> turnIds,AgentEventPart part)=>run.AgentQuery(async(db,a)=>{
  if(part is not (AgentEventPart.Thoughts or AgentEventPart.Progress or AgentEventPart.Sources))throw new ArgumentOutOfRangeException(nameof(part));
  await Access(db,a,conversation);
  var ids=turnIds.Distinct().ToArray();
  var checks=new Dictionary<string,HistorySourceAccess>();
  var unavailable=new HashSet<string>();
  var turns=new List<AgentTurn>();
  foreach(var id in ids)
   turns.Add(await db.AgentTurnAsync(a,conversation,id)??throw new RuleViolation("本条小易内容涉及当前不可访问的业务资料。"));
  // A continuation also inherits the read check of its source proposal.
  var proposals=await db.AgentProposalsAsync(a,conversation,ids,turns.Select(t=>t.ContinuationProposalId).OfType<Guid>().ToArray());
  foreach(var turn in turns){
   if(!await CanReadTurn(db,a,turn,proposals,checks,LogHistoryFailure))throw new RuleViolation("本条小易内容涉及当前不可访问的业务资料。");
   unavailable.UnionWith(turn.UnavailableSources);
  }
  var events=await db.AgentEventsAsync(a,conversation,ids,part);
  return new AgentEventDetails(events.Where(PublicHistoryEvent).ToArray(),unavailable);
 });
 static async Task ValidateProposalAudience(IWorkspace db,Actor a,AgentConversation c,AgentProposal p)
 {
  var turn=(await db.AgentTurnsAsync(a,c.Id)).SingleOrDefault(t=>t.Id==p.TurnId)??throw new RuleViolation("提案来源已不可访问，请重新准备。");
  RuleViolation? failure=null;
  if(!await CanReadTurn(db,a,turn,[p],onFailure:(_,_,_,ex)=>failure=ex)){
   if(failure?.Code is "document_access_denied" or "document_integrity_failed")
    throw new RuleViolation("提案引用的原件已失效或无法访问，请重新选择原件并准备提案。",failure.Code);
   throw new RuleViolation("提案已不在当前授权范围，请核对资料访问权限。","access_denied");
  }
  if(c.Kind!="group"||p.State=="confirmed")return;var audience=await Audience(db,a,c);if(c.ContextRevision!=p.ContextRevision||AudienceStamp(audience)!=p.AudienceStamp)throw new RuleViolation("成员或授权已变化，请重新准备提案。");foreach(var viewer in audience)if(!await CanReadTurn(db,viewer,turn,[p]))throw new RuleViolation("提案已不在群聊共同可见范围。");
 }
}
