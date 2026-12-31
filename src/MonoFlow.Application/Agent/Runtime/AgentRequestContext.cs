#pragma warning disable MAAI001 // 复用 MAF 的调用分组与摘要能力。
using Microsoft.Agents.AI.Compaction;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
using System.Security.Cryptography;
using System.Text.Json;
using System.Diagnostics;
namespace MonoFlow.Application;

// 检查实际发给模型的完整请求，防止指令、工具定义与回执一起撑满上下文。
public static class AgentRequestContext
{
 const string ToolsPrefix="[当前可调用工具]\n";
 // 历史前缀必须跨轮稳定；每轮会变的内容统一插在当前请求之前，不能放回指令区。
 internal static IReadOnlyList<ChatMessage> InsertBeforeCurrentRequest(IReadOnlyList<ChatMessage> messages,IEnumerable<ChatMessage> items,Guid? turn)
 {
  var list=messages.ToList();var at=CurrentRequestIndex(list,turn);list.InsertRange(at,items);return list;
 }
 static int CurrentRequestIndex(IReadOnlyList<ChatMessage> messages,Guid? turn)
 {
  for(var i=0;i<messages.Count;i++)if(IsCurrentRequest(messages[i],turn))return i;
  for(var i=messages.Count-1;i>=0;i--)if(messages[i].Role==ChatRole.User)return i;
  return messages.Count;
 }
 // 清单来自实际定义，临时卸载后重建；历史搜索记录不能充当可用状态。
 internal static IReadOnlyList<ChatMessage> WithToolAvailability(IReadOnlyList<ChatMessage> messages,ChatOptions? options,Guid? turn=null)
 {
  var clean=messages.Where(m=>m.Role!=ChatRole.System||!m.Text.StartsWith(ToolsPrefix,StringComparison.Ordinal)).ToList();
  var manifest=new ChatMessage(ChatRole.System,ToolsPrefix+JsonSerializer.Serialize((options?.Tools??[]).Select(t=>t.Name).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))+"\n此清单仅表示本次请求实际提供的定义，已列出的工具直接调用。缺少所需能力时，先用 search_tools 按任务或工具名查找，无匹配再浏览相关分组，核实后才能判断无法办理。历史工具名不表示当前已加载；群成员补充不重置工具定义。");
  return InsertBeforeCurrentRequest(clean,[manifest],turn);
 }
 static bool IsInstruction(ChatMessage m)=>m.Role==ChatRole.System||m.Role.Value=="developer";
 static string Fingerprint(IEnumerable<ChatMessage> messages)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(AgentMessages.ToProvider(messages))));
 static ChatMessage Copy(ChatMessage message){var copy=message.Clone();copy.Contents=message.Contents.Select(c=>c is FunctionResultContent r?new FunctionResultContent(r.CallId,r.Result):c).ToList();return copy;}
 // 指令（含当前请求前的运行时事实）留在原位，只替换历史前缀，不能把它们重新提到最前。
 static IReadOnlyList<ChatMessage> ReplacePrefix(IReadOnlyList<ChatMessage> input,int count,IReadOnlyList<ChatMessage> replacement)
 {
  var result=new List<ChatMessage>(input.Count+replacement.Count);var seen=0;var replaced=false;
  foreach(var message in input)
  {
   if(IsInstruction(message)){
    // 指令（当前请求前的运行时事实）留在原位；替代摘要落在被替换历史的末尾、它们之前。
    if(!replaced&&seen>=count){result.AddRange(replacement.Select(Copy));replaced=true;}
    result.Add(message);continue;
   }
   if(seen>=count){
    if(!replaced){result.AddRange(replacement.Select(Copy));replaced=true;}
    result.Add(message);
   }
   seen++;
  }
  if(!replaced)result.AddRange(replacement.Select(Copy));
  return result;
 }
 // 审批及其原始调用作为不可拆分的尾部，不参与摘要或普通消息指纹转换。
 static int ApprovalStart(IReadOnlyList<ChatMessage> messages)
 {
  var start=messages.Count;var calls=new HashSet<string>();
  for(var i=0;i<messages.Count;i++)foreach(var content in messages[i].Contents){
   if(content is ToolApprovalRequestContent request){start=Math.Min(start,i);calls.Add(request.ToolCall.CallId);}
   else if(content is ToolApprovalResponseContent response){start=Math.Min(start,i);calls.Add(response.ToolCall.CallId);}
  }
  for(var i=0;i<start;i++)if(messages[i].Contents.OfType<FunctionCallContent>().Any(c=>calls.Contains(c.CallId)))start=i;
  return start;
 }
 // 补充输入必须进入当前请求，不能因框架合并历史而丢失。
 internal static IReadOnlyList<ChatMessage> PreserveRequests(IReadOnlyList<ChatMessage> messages,IReadOnlyList<ChatMessage> requests)
 {
  var missing=requests.Where(r=>!messages.Any(m=>m.MessageId==r.MessageId)).ToArray();if(missing.Length==0)return messages;
  var list=messages.ToList();var at=list.FindIndex(m=>requests.Any(r=>r.MessageId==m.MessageId));if(at<0)at=list.Count;
  list.InsertRange(at,missing.OrderBy(m=>m.MessageId?.Contains("/append/",StringComparison.Ordinal)==true?1:0));return list;
 }
 // 压缩副本随 MAF 会话保存；外层会话范围负责成员、权限和可见历史的失效检查。
 public sealed class Session
 {
  // 仅在这次运行中保留，不写入跨回合的摘要检查点。
  internal HashSet<string> ActiveTools{get;}=new(StringComparer.Ordinal);
  const string StateKey="monoflow.request_context.v2";
  // 仅用于清理旧持久化状态；不再启用旧压缩管线，不能直接删掉迁移识别键。
  const string LegacyStateKey="monoflow.request_context.v1";
  static readonly string[] LegacyCompactionKeys=new CompactionProvider(new TruncationCompactionStrategy(CompactionTriggers.GroupsExceed(int.MaxValue))).StateKeys.ToArray();
  public sealed record Checkpoint(string SourceHash,string ReducedHash,int SourceCount,string Scope,ChatMessage[] Messages,AgentToolReadback[] Readbacks);
  // 摘要后的回执位置仍随检查点跨轮保留，模型每次请求都能看到回读入口。
  internal IReadOnlyList<AgentToolReadback> Readbacks=>checkpoint?.Readbacks??[];
  sealed record RetryCheckpoint(string PrefixHash,int Count,string Scope,int Limit,string ToolHash,Guid? Turn,int Tokens,bool CanSummarize);
  Checkpoint? checkpoint;RetryCheckpoint? retry;AgentSessionStateBag? state;
  internal string CheckpointStatus{get;private set;}="missing";
  static string Scope(ModelConnection c)=>$"{c.CompanyId}/{c.VersionId}/{c.BaseUrl}/{c.Model}/{c.ApiFormat}/{c.ContextWindow}";
  // 复用现有会话状态，不另存一份历史或增加数据库表。
  internal void Bind(AgentSessionStateBag bag){
   // 自动压缩入口已移除，按 MAF 自己的键清掉旧索引，保留审批等其他状态。
   foreach(var key in LegacyCompactionKeys)bag.TryRemoveValue(key);
   bag.TryRemoveValue(LegacyStateKey);
   state=bag;checkpoint=bag.TryGetValue<Checkpoint>(StateKey,out var saved)?saved:null;retry=null;
  }
  void Clear(){checkpoint=null;retry=null;state?.TryRemoveValue(StateKey);}
  // 新回合可追加消息；任何已覆盖内容的修改都会使摘要失效。
  internal IReadOnlyList<ChatMessage> Apply(IReadOnlyList<ChatMessage> input,ModelConnection connection)
  {
   CheckpointStatus="missing";
   if(checkpoint is not {} saved)return input;
   var body=input.Where(m=>!IsInstruction(m)).ToArray();
   var stable=ApprovalStart(body);
   if(saved.Scope==Scope(connection)){
    if(stable>=saved.SourceCount&&Fingerprint(body.Take(saved.SourceCount))==saved.SourceHash){CheckpointStatus="prefix_reused";return ReplacePrefix(input,saved.SourceCount,saved.Messages);}
    if(stable>=saved.Messages.Length&&Fingerprint(body.Take(saved.Messages.Length))==saved.ReducedHash){CheckpointStatus="already_reduced";return input;}
   }
   CheckpointStatus=saved.Scope==Scope(connection)?"history_changed":"scope_changed";
   Clear();return input;
  }
  static string ToolHash(IReadOnlyList<AgentTool> tools)=>Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(tools)));
  // 整理后仍偏大时，小幅追加不立即重做；接近硬上限或累计增长 5% 输入预算时重新尝试。
  internal bool ShouldDefer(IReadOnlyList<ChatMessage> input,ModelConnection connection,IReadOnlyList<AgentTool> tools,int limit,int tokens,Guid? turn,bool canSummarize)
  {
   if(retry is not {} saved)return false;
   if(tokens>=limit*0.9||tokens>=saved.Tokens+limit/20||saved.Scope!=Scope(connection)||saved.Limit!=limit||saved.Turn!=turn||saved.CanSummarize!=canSummarize||saved.ToolHash!=ToolHash(tools)){retry=null;return false;}
   var body=input.Where(m=>!IsInstruction(m)).ToArray();
   if(ApprovalStart(body)>=saved.Count&&Fingerprint(body.Take(saved.Count))==saved.PrefixHash)return true;
   retry=null;return false;
  }
  // 只记本次运行的重试水位；系统指令仍用最新内容，每次请求仍做完整容量检查。
  internal void RememberAttempt(IReadOnlyList<ChatMessage> result,ModelConnection connection,IReadOnlyList<AgentTool> tools,int limit,int tokens,Guid? turn,bool canSummarize)
  {
   retry=null;if(tokens<limit*AgentContextPolicy.HistoryTriggerRatio)return;
   var body=result.Where(m=>!IsInstruction(m)).ToArray();var stable=ApprovalStart(body);if(stable==0)return;
   retry=new(Fingerprint(body.Take(stable)),stable,Scope(connection),limit,ToolHash(tools),turn,tokens,canSummarize);
  }
  // 只记录实际发生的压缩，并复制可变回执，避免影响持久化消息。
  internal void Remember(IReadOnlyList<ChatMessage> source,IReadOnlyList<ChatMessage> reduced,ModelConnection connection,Guid? protectedTurn)
  {
   var body=source.Where(m=>!IsInstruction(m)).ToArray();var output=reduced.Where(m=>!IsInstruction(m)).ToArray();
   var sourceEnd=ApprovalStart(body);var outputEnd=ApprovalStart(output);
   if(sourceEnd==0)return;
   var before=Fingerprint(body.Take(sourceEnd));var after=Fingerprint(output.Take(outputEnd));if(before==after)return;
   var readbacks=AgentToolResultMemory.Merge(checkpoint?.Readbacks,AgentToolResultMemory.Readbacks(source)).TakeLast(16).ToArray();
   checkpoint=new(before,after,sourceEnd,Scope(connection),output.Take(outputEnd).Select(Copy).ToArray(),readbacks);
   // 群聊下一轮会重新组织本轮发言；跨回合只保存本轮请求之前的稳定历史。
   var request=body.FirstOrDefault(m=>IsCurrentRequest(m,protectedTurn))??body.LastOrDefault(m=>m.Role==ChatRole.User);
   var start=Array.IndexOf(body,request);var end=Array.FindIndex(output,m=>m==request||request?.MessageId is not null&&m.MessageId==request.MessageId);
   if(sourceEnd<body.Length&&(start<0||sourceEnd<start)){start=sourceEnd;end=outputEnd;}
   if(start<=0||end<0)return;
   var older=body.Take(start).ToArray();var condensed=output.Take(end).ToArray();
   var oldHash=Fingerprint(older);var newHash=Fingerprint(condensed);
   if(oldHash!=newHash)state?.SetValue(StateKey,new Checkpoint(oldHash,newHash,older.Length,Scope(connection),condensed.Select(Copy).ToArray(),readbacks));
  }
 }
 // MAF 组装请求后再核算容量；必要时缩减模型输入，不重跑业务工具。
 public static async Task<IReadOnlyList<ChatMessage>> PrepareAsync(IReadOnlyList<ChatMessage> input,ChatOptions? options,ModelConnection connection,IAgentTokenCounter? counter,IChatClient? summarizer,CancellationToken token,Session? session=null,Guid? protectedTurn=null,Action<AgentContextTiming>? report=null,bool includeToolAvailability=false,IReadOnlyDictionary<string,AITool>? pinnedTools=null)
 {
  token.ThrowIfCancellationRequested();counter??=FallbackCounter;
  if(includeToolAvailability)input=WithToolAvailability(input,options,protectedTurn);
  var watch=Stopwatch.StartNew();long summaryMs=0;var before=0;var after=0;var triggered=false;var deferred=false;var compacted=false;var released=new List<string>();
  var currentStart=Enumerable.Range(0,input.Count).FirstOrDefault(i=>IsCurrentRequest(input[i],protectedTurn),-1);
  if(currentStart<0)currentStart=Enumerable.Range(0,input.Count).LastOrDefault(i=>input[i].Role==ChatRole.User,-1);
  var currentRun=input.Skip(Math.Max(0,currentStart)).ToArray();
  var activeTools=session?.ActiveTools??new HashSet<string>(StringComparer.Ordinal);
  foreach(var call in currentRun.SelectMany(m=>m.Contents.OfType<FunctionCallContent>()))activeTools.UnionWith(AgentToolCatalog.InvocationToolNames(call.Name,JsonSerializer.Serialize(call.Arguments)));
  var discoveryIds=currentRun.SelectMany(m=>m.Contents.OfType<FunctionCallContent>()).Where(c=>c.Name=="search_tools").Select(c=>c.CallId).ToHashSet();
  foreach(var result in currentRun.SelectMany(m=>m.Contents.OfType<FunctionResultContent>()).Where(r=>discoveryIds.Contains(r.CallId)))activeTools.UnionWith(AgentToolCatalog.LoadedToolNames(result.Result?.ToString()??"{}"));
  // 失败组合只需保留修正位置和步骤身份；完整参数仍可按 repairOf 从回执还原。
  input=AgentToolResultProjection.TightenFailedOperations(input);
  var source=input;
  input=session?.Apply(input,connection)??input;
  // 正常工作副本不预先压缩；只有实际接近容量时，下面的整理分支才缩短旧回执。
  AgentTool[] Definitions()=>options?.Tools?.OfType<AIFunctionDeclaration>().Select(t=>new AgentTool(t.Name,t.Description,t.JsonSchema)).ToArray()??[];
  var tools=Definitions();
  var limit=AgentContextPolicy.RequestLimit(connection,options?.MaxOutputTokens);
  var threshold=(int)(limit*AgentContextPolicy.HistoryTriggerRatio);var target=(int)(limit*AgentContextPolicy.CompactionTargetRatio);
  IReadOnlyList<object> Provider(IEnumerable<ChatMessage> messages)=>AgentMessages.ToProvider(string.IsNullOrWhiteSpace(options?.Instructions)?messages:messages.Prepend(new(ChatRole.System,options.Instructions)));
  // 同一份消息集合在同一工具集下只算一次：容量判断会在压缩分支里对同一个候选反复核对。
  var counted=new Dictionary<(object,object),int>();
  int Count(IEnumerable<ChatMessage> messages){token.ThrowIfCancellationRequested();var key=((object)messages,(object)tools);if(counted.TryGetValue(key,out var cached))return cached;var value=counter.CountForCompaction(connection,Provider(messages),tools);counted[key]=value;return value;}
  var fullCounts=new Dictionary<(object,object),int>();
  int FullCount(IReadOnlyList<ChatMessage> messages){token.ThrowIfCancellationRequested();var key=((object)messages,(object)tools);if(fullCounts.TryGetValue(key,out var cached))return cached;return fullCounts[key]=counter.Count(connection,Provider(messages),tools);}
  var readbacks=AgentToolResultMemory.Merge(session?.Readbacks,AgentToolResultMemory.Readbacks(source));
  IReadOnlyList<ChatMessage> WithReleasedNotice(IReadOnlyList<ChatMessage> result)
  {
   if(released.Count==0)return result;
   var unique=released.Distinct(StringComparer.Ordinal).ToArray();var shown=unique.Take(8).ToArray();
   var suffix=unique.Length>shown.Length?" 等 "+unique.Length+" 个":"";
   var notice=new ChatMessage(ChatRole.System,"[工具定义调整] 为避免上下文超限，以下工具定义在本次请求中已临时卸载："+string.Join("、",shown)+suffix+"。需要时先用 search_tools 按名称或能力重新加载；不要直接调用未加载的工具。");
   return InsertBeforeCurrentRequest(result,[notice],protectedTurn);
  }
  IReadOnlyList<ChatMessage> WithReadbackNotice(IReadOnlyList<ChatMessage> result,IReadOnlyList<AgentToolReadback> readbacks)
  {
   var relevant=triggered||session?.Readbacks.Count>0||readbacks.Any(item=>item.Compressed)?readbacks.TakeLast(8).ToArray():Array.Empty<AgentToolReadback>();
   if(relevant.Length==0)return result;
   var payload=JsonSerializer.Serialize(new{
    total=readbacks.Count,
    shown=relevant.Length,
    items=relevant.Select(item=>new{item.Tool,item.TurnId,item.Round,item.FileId,item.FileName})
   },AgentService.ContextJson);
   var notice=new ChatMessage(ChatRole.System,"[工具回执回读索引]\n较早回执在上下文中可能只保留了摘录，或已被摘要替代；摘录不是全文，fieldsShortened/resultTruncated/omittedFields 表示内容有缺失。涉及原文、金额、日期、条款、页码或未显示字段时，先用 read_conversation_message 的 part=progress 按 turnId/round/offset 回读；压缩或省略不代表不存在。可回读位置：\n"+payload);
   return InsertBeforeCurrentRequest(result,[notice],protectedTurn);
  }
  IReadOnlyList<ChatMessage> Finish(IReadOnlyList<ChatMessage> result){
   if(includeToolAvailability)result=WithToolAvailability(result,options,protectedTurn);
   result=WithReleasedNotice(result);
   result=WithReadbackNotice(result,AgentToolResultMemory.Merge(readbacks,AgentToolResultMemory.Readbacks(result)));
   after=FullCount(result);compacted=triggered&&after<before;
   if(after>=limit)throw new RuleViolation("这次内容仍然较多，已保留已完成的结果；请缩小本次需求后继续。","context_capacity");
   if(triggered)session?.Remember(source,result,connection,protectedTurn);
   if(triggered)session?.RememberAttempt(result,connection,tools,limit,after,protectedTurn,summarizer is not null);return result;
  }
  try{
  bool Protected(ChatMessage message)=>IsCurrentRequest(message,protectedTurn);
  // 待确认组合的子工具定义跨回合恢复，避免模型靠名称重新搜索而丢失当前计划。
  if(options?.Tools is {Count:>0}&&pinnedTools is {Count:>0}){
   var names=options.Tools.Select(t=>t.Name).ToHashSet(StringComparer.Ordinal);
   var missing=pinnedTools.Where(p=>!names.Contains(p.Key)).Select(p=>p.Value).ToArray();
   if(missing.Length>0){options.Tools=options.Tools.Concat(missing).ToArray();tools=Definitions();}
  }
  // 分段估算只作快速筛选；真正达到触发线才整理，避免保守估算反复误触发。
  before=Count(input);if(before<threshold)return Finish(input);
  before=FullCount(input);if(before<threshold)return Finish(input);
  if(session?.ShouldDefer(input,connection,tools,limit,before,protectedTurn,summarizer is not null)==true){deferred=true;return Finish(input);}
  triggered=true;
  // 历史摘要不会缩减工具定义；超限时其他常驻工具可临时卸载，search_tools 始终保留作为重载入口。
  if(options?.Tools is {Count:>0}){
   var keep=new HashSet<string>(pinnedTools?.Keys??Enumerable.Empty<string>(),StringComparer.Ordinal);
   keep.UnionWith(input.SelectMany(m=>m.Contents.OfType<FunctionCallContent>()).Select(c=>c.Name).Reverse().Distinct(StringComparer.Ordinal).Take(AgentToolCatalog.ProtectedToolLimit));
   foreach(var call in input.SelectMany(m=>m.Contents.OfType<FunctionCallContent>()).Reverse().Take(AgentToolCatalog.ProtectedToolLimit).Where(c=>c.Name=="prepare_operations"))
    keep.UnionWith(AgentToolCatalog.InvocationToolNames(call.Name,JsonSerializer.Serialize(call.Arguments)));
   var searches=input.LastOrDefault(m=>m.Contents.OfType<FunctionCallContent>().Any(c=>c.Name=="search_tools"))?.Contents.OfType<FunctionCallContent>().Where(c=>c.Name=="search_tools").Select(c=>c.CallId).ToHashSet()??[];
   foreach(var discovery in input.SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Where(r=>searches.Contains(r.CallId)))keep.UnionWith(AgentToolCatalog.LoadedToolNames(discovery.Result?.ToString()??"{}"));
   keep.Add("search_tools");
   var currentUser=input.LastOrDefault(m=>m.Role==ChatRole.User);
   var fixedMessages=input.Where(m=>IsInstruction(m)||m==currentUser||Protected(m)).ToArray();
   var retained=options.Tools.ToList();
   foreach(var candidate in retained.OrderBy(t=>activeTools.Contains(t.Name)).ToArray()){
    if(Count(fixedMessages)<target)break;
    if(candidate is not AIFunctionDeclaration function||keep.Contains(function.Name))continue;
    // 优先保留本轮工具；接近硬上限时仍可释放，不能挤掉当前请求或审批尾部。
    if(activeTools.Contains(function.Name)&&Count(fixedMessages)<limit*0.9)continue;
    retained.Remove(candidate);tools=tools.Where(t=>t.Name!=function.Name).ToArray();released.Add(function.Name);
   }
   options.Tools=retained;
   if(Count(fixedMessages)>=limit){
    after=counter.Count(connection,Provider(fixedMessages),tools);
    if(after>=limit)throw new RuleViolation("这次内容较多，暂时超出可处理范围；请缩小本次需求后继续。","context_capacity");
   }
   // 卸载工具已使请求低于触发线时，不为追求压缩目标再次调用摘要模型。
   if(Count(input)<target||released.Count>0&&FullCount(input)<threshold)return Finish(input);
  }
  var approvalBoundary=ApprovalStart(input);var approvalTail=input.Skip(approvalBoundary).ToArray();
  ChatMessage[] Tighten(bool keepLatest)=>AgentToolResultProjection.Tighten(input.Take(approvalBoundary).ToArray(),keepLatest).Select(Copy).Concat(approvalTail).ToArray();
  var messages=Tighten(true);
  if(Count(messages)>=target)messages=Tighten(false);
  if(Count(messages)<target)return Finish(messages);
  var user=messages.LastOrDefault(m=>m.Role==ChatRole.User);
  var requests=messages.Where(m=>m==user||Protected(m)).ToArray();
  var current=messages.Skip(requests.Length==0?0:Array.IndexOf(messages,requests[0])).ToArray();
  var commits=current.Where(m=>m.Contents.OfType<FunctionCallContent>().Any(c=>c.Name=="commit_proposal")).ToArray();
  var committedCalls=commits.SelectMany(m=>m.Contents.OfType<FunctionCallContent>()).Select(c=>c.CallId).ToHashSet();
  var receipts=current.Where(m=>commits.Contains(m)||m.Contents.OfType<FunctionResultContent>().Any(r=>committedCalls.Contains(r.CallId))).ToArray();
  IReadOnlyList<ChatMessage> WithRequest(IEnumerable<ChatMessage> items){
   var list=items.ToList();bool Contains(ChatMessage message)=>list.Contains(message)||list.Any(m=>message.MessageId is not null&&m.MessageId==message.MessageId);
   foreach(var request in Enumerable.Reverse(requests))if(!Contains(request))list.Insert(list.TakeWhile(IsInstruction).Count(),request);
   foreach(var receipt in receipts)if(!Contains(receipt))list.Add(receipt);
   // 截断器可能只保留尾部的一部分；统一按原顺序放回，不能把调用补到响应之后。
   if(approvalTail.Length>0){list.RemoveAll(m=>approvalTail.Any(original=>m==original||original.MessageId is not null&&m.MessageId==original.MessageId));list.AddRange(approvalTail);}
   return list;
  }
  var budget=new AgentCompactionBudget(connection,counter,token,tools,options?.Instructions);budget.Calibrate(messages,Count(messages));
  var trigger=new CompactionTrigger(index=>budget.Count(WithRequest(index.GetIncludedMessages()))>=target);
  IReadOnlyList<ChatMessage> reduced=messages;
  if(summarizer is not null){
   // 先摘要本轮之前的历史，当前请求和回执不混入可跨回合复用的摘要。
   var start=requests.Length==0?0:Array.IndexOf(messages,requests[0]);
   if(approvalTail.Length>0)start=start>0?Math.Min(start,ApprovalStart(messages)):ApprovalStart(messages);
   var split=start>0||approvalTail.Length>0;
   var older=split?messages.Take(start).ToArray():messages;
   var tail=split?messages.Skip(start).ToArray():[];
   var hasHistory=split&&older.Any(message=>!IsInstruction(message));
   using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(TimeSpan.FromSeconds(AgentContextPolicy.SummaryTimeoutSeconds));
   var summaryWatch=Stopwatch.StartNew();
   try{
    if(hasHistory){
     var excluded=new HashSet<ChatMessage>(ReferenceEqualityComparer.Instance);
     foreach(var request in requests)excluded.Add(request);
     foreach(var item in approvalTail)excluded.Add(item);
     // 与 Codex 一致：较早历史全部进摘要，摘要前按预算保留最近用户消息，助手和工具过程不逐条保留。
     var always=new CompactionTrigger(_=>true);
     var never=new CompactionTrigger(_=>false);
     var reducer=new SummarizationCompactionStrategy(summarizer,always,0,AgentContextPolicy.HistorySummaryPrompt,never).AsChatReducer();
     var summarized=(await reducer.ReduceAsync(older,deadline.Token)).ToArray();
     foreach(var message in summarized.Where(message=>message.Role==ChatRole.User))excluded.Add(message);
     var retainedBudget=Math.Min(AgentContextPolicy.RetainedUserMessageTokens,Math.Max(0,target-budget.Count(summarized.Concat(tail))));
     var retained=RecentUserMessages(older,budget.MessageCost,retainedBudget,excluded);
     reduced=WithRequest(WithRetained(summarized,retained).Concat(tail));
    }
    else{
     // 没有可拆分的历史时沿用原有摘要/截断，当前轮不引入用户消息保留。
     var summaryTrigger=new CompactionTrigger(index=>budget.Count(WithRequest(index.GetIncludedMessages().Concat(tail)))>=target);
     var reducer=new SummarizationCompactionStrategy(summarizer,summaryTrigger,1,AgentContextPolicy.HistorySummaryPrompt).AsChatReducer();
     reduced=WithRequest((await reducer.ReduceAsync(older,deadline.Token)).Concat(tail));
    }
   }
   catch(OperationCanceledException)when(!token.IsCancellationRequested&&deadline.IsCancellationRequested){reduced=messages;}
   finally{summaryMs=summaryWatch.ElapsedMilliseconds;}
  }
  if(Count(reduced)>=target)reduced=WithRequest(await new TruncationCompactionStrategy(trigger,1).AsChatReducer().ReduceAsync(reduced,token));
  return Finish(reduced);
  }finally{
   if(report is not null){
   var lastUser=input.LastOrDefault(m=>m.Role==ChatRole.User);
   var footprint=AgentToolFootprint.Measure(tools);
   report(new(before,after,watch.ElapsedMilliseconds,summaryMs,compacted,session?.CheckpointStatus is "prefix_reused" or "already_reduced"){
    Attempted=triggered,Deferred=deferred,CheckpointStatus=session?.CheckpointStatus??"none",
    ToolCount=footprint.Count,ToolDefinitionBytes=footprint.TotalBytes,ToolEstimatedTokens=tools.Length==0?0:counter.CountForCompaction(connection,[],tools),
    InputLimit=limit,InstructionCharacters=(options?.Instructions?.Length??0)+input.Where(IsInstruction).Sum(m=>m.Text.Length),ToolCharacters=tools.Sum(t=>t.Description.Length+t.Schema.GetRawText().Length),RequestCharacters=input.Where(m=>IsCurrentRequest(m,protectedTurn)||m==lastUser).Sum(m=>m.Text.Length)
   });
   }
  }
 }
 static bool IsCurrentRequest(ChatMessage message,Guid? turn)=>turn is Guid id&&
  (message.Role==ChatRole.User&&message.MessageId?.StartsWith(id+"/",StringComparison.Ordinal)==true||message.MessageId==id+"/approval-call");
 // 最近用户消息按 token 预算保留；返回顺序仍按原始时间顺序，摘要随后。
 internal static IReadOnlyList<ChatMessage> RecentUserMessages(IReadOnlyList<ChatMessage> messages,Func<ChatMessage,int> cost,int budget,IReadOnlySet<ChatMessage>? excluded=null)
 {
  var selected=new List<ChatMessage>();
  if(budget<=0)return selected;
  var used=0;
  for(var i=messages.Count-1;i>=0;i--)
  {
   var message=messages[i];
   if(message.Role!=ChatRole.User||IsInstruction(message)||message.Contents.Any(c=>c is ToolApprovalResponseContent)||Excluded(message,excluded))continue;
   var tokens=Math.Max(0,cost(message));
   if(selected.Count>0&&tokens>budget-used)break;
   selected.Add(message);used+=tokens;
   if(used>=budget)break;
  }
  selected.Reverse();return selected;
 }
 static bool Excluded(ChatMessage message,IReadOnlySet<ChatMessage>? excluded)=>excluded is not null&&excluded.Any(item=>ReferenceEquals(item,message)||message.MessageId is not null&&item.MessageId==message.MessageId);
 static IReadOnlyList<ChatMessage> WithRetained(IReadOnlyList<ChatMessage> reduced,IReadOnlyList<ChatMessage> retained)
 {
  if(retained.Count==0)return reduced;
  var list=reduced.ToList();
  var add=retained.Where(message=>!list.Contains(message)&&(message.MessageId is null||!list.Any(item=>item.MessageId==message.MessageId))).ToArray();
  if(add.Length==0)return reduced;
  list.InsertRange(list.TakeWhile(IsInstruction).Count(),add);
  return list;
 }
 // 未提供供应商计数器的适配器仍有容量检查，正式请求使用实际注入的分词器。
 internal static readonly IAgentTokenCounter FallbackCounter=new FrameworkCounter();
 sealed class FrameworkCounter:IAgentTokenCounter
 {
  public int Count(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)=>System.Text.Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(new{messages,tools},new JsonSerializerOptions{Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}))/4+16*(messages.Count+tools.Count);
 }
}
// 摘要耗时包含 MAF 摘要策略及请求预处理；是否尝试与实际缩减分开记录。
public sealed record AgentContextTiming(int BeforeTokens,int AfterTokens,long DurationMs,long SummaryMs,bool Compacted,bool Reused)
{
 public bool Attempted{get;init;}
 public bool Deferred{get;init;}
 public string CheckpointStatus{get;init;}="none";
 // 只记录额度和各部分长度，不把业务正文写入日志；容量失败也保留实际计数。
 public int InputLimit{get;init;}
 public int InstructionCharacters{get;init;}
 public int ToolCharacters{get;init;}
 public int ToolCount{get;init;}
 public int ToolDefinitionBytes{get;init;}
 // Estimated tool-only input, not the provider's billed usage.
 public int ToolEstimatedTokens{get;init;}
 public int RequestCharacters{get;init;}
}
