#pragma warning disable MAAI001 // Pinned MAF session store and context compaction APIs.
using System.Text;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 const int MaximumParallelCalls=3;
 static readonly AgentTool SkipGroupReplyTool=new("skip_group_reply","本次群聊无需小易回复时使用。只可单独调用，不输出文字、不调用其他工具。",JsonSerializer.SerializeToElement(new{type="object",properties=new{},additionalProperties=false}));
 static readonly AgentTool CommitProposalTool=new("commit_proposal","提交已准备的业务提案，或请求用户确认该提案。历史提案尚未发卡且仍有效时，用原 proposalId 和 expectedHash 请求确认即可；已有有效卡可通过 confirmationCardUrl 定位。用户本次回复语义明确同意已有待审批提案时，直接提交原提案，无需重新准备：requireConfirmation=false，并填写 confirmationMessages 中的 confirmationMessageId 和完整 confirmationText；结合上下文选择具体提案，不能只凭单个词判断同意。含修改条件先修订，指代不清先澄清；旧消息不能确认新修订。本回合需要用户审核且范围明确时，可据审核摘要发卡，不因明细折叠反复查询；直接保存前须核实完整内容。proposalId 和 expectedHash 使用准备结果中的真实标识和 proposalHash；过期、可提交性与审批状态以回执的 expiresInSeconds、approvalRequested 为准，不自行比较时间。自动确认模式下，依据用户授权、上下文和操作影响决定 requireConfirmation：信息充分且请求明确时为 false；有歧义、超出授权或需要用户选择时为 true，并说明具体待决事项。综合当前授权、信息和操作影响作出判断后，仅在出现新信息、范围或风险变化时重新评估，避免反复权衡同一确认问题。每次询问模式也接受用户本次明确的自然语言确认，其余情况请求用户确认；群聊自动确认仅使用本次发起人的权限。是否保存以执行回执为准。",JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{proposalId=new{type="string",format="uuid"},expectedHash=new{type="string"},requireConfirmation=new{type="boolean",description="是否先请用户确认本次提交；由模型根据上下文决定，省略时须人工确认。"},confirmationMessageId=new{type="string",format="uuid",description="仅自然语言确认：confirmationMessages 中本次确认人的消息 ID；其 targets 中须包含所选 proposalId 和 expectedHash。"},confirmationText=new{type="string",description="对应消息的完整原文，不摘取局部或改写；必须语义上明确同意所选提案，且没有未处理的修改条件。"},confirmationReason=new{type="string",maxLength=500,description="请求确认时说明需要用户决定的事项；直接提交时留空，省略默认为空。"}},required=new[]{"proposalId","expectedHash"}}));
 // MAF 负责模型、工具和审批循环；此入口接入授权上下文、动态工具及界面进度，不另建重试循环。
 async Task RunFrameworkAsync(Guid conversation,Guid key,string input,ModelConnection connection,AgentRuntimePolicy policy,IReadOnlyList<AgentTool> tools,AgentModelContext context,CancellationToken token,Func<AgentProgressEvent,Task>? progress,bool approvalAccepted,AgentRunInput? liveInput=null)
 {
  AgentContextTiming? requestTiming=null;
  void ContextTiming(AgentContextTiming timing){
   requestTiming=timing;
   if(timing.Attempted||timing.Deferred||timing.Reused||timing.DurationMs>=1000||timing.AfterTokens>=timing.InputLimit)logger?.LogInformation("Agent context: turn={Turn}, before={BeforeTokens}, after={AfterTokens}, total_ms={TotalMs}, local_ms={LocalMs}, summary_ms={SummaryMs}, compacted={Compacted}, attempted={Attempted}, deferred={Deferred}, reused={Reused}, checkpoint={CheckpointStatus}, window={Window}, input_limit={InputLimit}, model_version={ModelVersion}, api={Api}, instruction_chars={InstructionChars}, tool_chars={ToolChars}, request_chars={RequestChars}",key,timing.BeforeTokens,timing.AfterTokens,timing.DurationMs,timing.DurationMs-timing.SummaryMs,timing.SummaryMs,timing.Compacted,timing.Attempted,timing.Deferred,timing.Reused,timing.CheckpointStatus,connection.ContextWindow,timing.InputLimit,connection.VersionId,connection.ApiFormat,timing.InstructionCharacters,timing.ToolCharacters,timing.RequestCharacters);
  }
  Task CheckRequestBudget()=>run.AgentRead(async(db,a)=>{await Running(db,a,conversation,key);await RequireModelBudgetAsync(db,a);return true;});
  using var execution=CancellationTokenSource.CreateLinkedTokenSource(token);
  var vectors=new AgentQueryVectors(embedding,execution.Token);
  using var events=new SemaphoreSlim(1);using var referenceGate=new SemaphoreSlim(1);using var commentaryGate=new SemaphoreSlim(1,1);using var concurrency=new AgentToolConcurrency(MaximumParallelCalls);
  var sequence=0;var receiptIndex=0;var modelRound=0;var answer=new StringBuilder();var error="";var awaitingApproval=false;var responseHasTools=false;var capped=false;var silent=false;var participating=context.AllowSilence?0:1;var conflictTransient=false;var partialNoted=false;
  var replyText=new AgentReplyText.StreamFilter();var correctedInternalReply=false;var runningCheckAt=0L;
  ConversationPresentation? presentation=null;var nativeSeen=new System.Collections.Concurrent.ConcurrentDictionary<string,byte>();
  var references=RestoreReferences(context.PreviousProgress);
  var readProgress=new AgentReadProgress();var observedInputs=0;
  var automaticApprovals=new System.Collections.Concurrent.ConcurrentDictionary<Guid,string>();
  var messageApprovals=new System.Collections.Concurrent.ConcurrentDictionary<Guid,MessageApproval>();
  IReadOnlyDictionary<string,AITool> functions=new Dictionary<string,AITool>();
  var loadedDefinitions=new HashSet<string>(StringComparer.Ordinal);
  FunctionInvokingChatClient? toolInvoker=null;
  var protectedInputs=new List<ChatMessage>();
  var runtimeContext=context;var runtimeDirty=0;
  MessageInjectingChatClient? injector=null;AgentSession? activeSession=null;
  async Task<IReadOnlyList<ChatMessage>> CaptureInputs(IReadOnlyList<ChatMessage> messages,WorkspaceChatHistoryProvider provider){
   var pending=injector is not null&&activeSession is not null?(await injector.GetPendingMessagesAsync(activeSession)).Select(m=>m.MessageId).ToHashSet():[];
   messages=AgentRequestContext.PreserveRequests(messages,protectedInputs.Where(m=>!pending.Contains(m.MessageId)).ToArray());
   // 同一请求中的多人补充按落库顺序呈现，调用与结果仍占原来的位置。
   var groupOrder=protectedInputs.Where(m=>m.MessageId?.Contains("/group/",StringComparison.Ordinal)==true).ToDictionary(m=>m.MessageId!,m=>JsonSerializer.Deserialize<JsonElement>(m.Text).GetProperty("sequence").GetInt64());
   if(groupOrder.Count>1){var ordered=new Queue<ChatMessage>(messages.Where(m=>m.MessageId is not null&&groupOrder.ContainsKey(m.MessageId)).OrderBy(m=>groupOrder[m.MessageId!]));messages=messages.Select(m=>m.MessageId is not null&&groupOrder.ContainsKey(m.MessageId)?ordered.Dequeue():m).ToArray();}
   await provider.CaptureRequestAsync(messages,key);var ids=AppendedMessageIds(messages,key);
   if(ids.Length>0)await run.AgentWrite(async(db,a)=>{await Running(db,a,conversation,key);await db.ReceiveAgentInputsAsync(a,key,ids);return true;});
   if(ids.Length>observedInputs){observedInputs=ids.Length;readProgress.Reset();}
   liveInput?.Observe(ids.Length);return messages;
  }
  // 进度事件按批落库：一条事件一个事务会把一轮小易变成上千次写入排队，也会让每行都排在公司销售锁上。
  // 同一回合的 sequence 唯一，缓冲里重复的思考行按最后一条覆盖后再提交。
  var buffered=new List<AgentProgressEvent>();var bufferedSince=0L;
  async Task FlushBuffered(){if(buffered.Count==0)return;var batch=buffered.Count>1?buffered.GroupBy(e=>e.Sequence).Select(g=>g.Last()).ToList():[buffered[0]];buffered.Clear();await PersistProgress(conversation,batch);}
  async Task Publish(AgentProgressEvent item,bool durable=true,int sequenceOverride=0){await events.WaitAsync();try{if(sequenceOverride>0)item=item with{Sequence=sequenceOverride};else if(durable)item=item with{Sequence=Interlocked.Increment(ref sequence)};if(durable){if(buffered.Count==0)bufferedSince=Environment.TickCount64;buffered.Add(item);if(item.Kind is "started" or "model" or "compacting" or "proposal" or "completed" or "failed"||buffered.Count>=24||Environment.TickCount64-bufferedSince>=400)await FlushBuffered();}if(progress is not null)await progress(item);}finally{events.Release();}}
  Task Step(string kind,string text,string status="running",string tool="",int round=0,int? callIndex=null)=>Publish(new(key,0,round,kind,tool,text,status){CallIndex=callIndex});
  var thoughts=new System.Collections.Concurrent.ConcurrentDictionary<string,string>();var thoughtClock=System.Diagnostics.Stopwatch.StartNew();string lastThought="";var thoughtHeartbeat=0;
  var reasoningSequences=new System.Collections.Concurrent.ConcurrentDictionary<int,int>();var reasoningSaves=new System.Collections.Concurrent.ConcurrentDictionary<int,(long At,string Text)>();
  async Task FlushThoughts(bool force=false){
   // 参与判断阶段不展示推理正文（可能最终保持沉默）；首次收到思考时发一个不带正文的心跳，让等待可见。
   if(Volatile.Read(ref participating)==0){if(!thoughts.IsEmpty&&Interlocked.Exchange(ref thoughtHeartbeat,1)==0)await Step("model","模型正在思考",round:modelRound);return;}
   if(!force&&thoughtClock.ElapsedMilliseconds<600)return;var text=string.Join("\n\n",thoughts.OrderBy(p=>p.Key).Select(p=>p.Value));if(text.Length>32000)text=text[..32000];if(text.Length==0)return;
   // 思考只保留每轮一条事件：直播按 600ms 更新，落库每 4 秒和轮次边界原地覆盖。
   var storedSequence=reasoningSequences.GetOrAdd(modelRound,_=>Interlocked.Increment(ref sequence));
   var known=reasoningSaves.TryGetValue(modelRound,out var lastSave);
   var save=(!known||lastSave.Text!=text)&&(force||!known||Environment.TickCount64-lastSave.At>=4000);
   if(text==lastThought&&!save)return;
   if(lastThought.Length==0)await Step("model","模型正在思考",round:modelRound);
   lastThought=text;thoughtClock.Restart();
   await Publish(new(key,0,modelRound,"reasoning","",text,"running"),save,storedSequence);if(save)reasoningSaves[modelRound]=(Environment.TickCount64,text);
  }
  async Task Participate(){if(Interlocked.Exchange(ref participating,1)==0)await Step("participation","我来处理","participating",round:modelRound);await FlushThoughts(true);}
  async Task PublicText(string text){if(text.Length==0)return;await Participate();/* 分片流不逐片做全量鉴权；轮次起点、工具调用和租约已覆盖，这里最多每 2 秒核一次存活。 */if(Environment.TickCount64-runningCheckAt>=2000){runningCheckAt=Environment.TickCount64;if(!await run.AgentRead((db,a)=>db.AgentTurnRunningAsync(a,conversation,key)))throw new RuleViolation("回合已结束或超时，请刷新。");}answer.Append(text);await Publish(new(key,0,modelRound,"text_delta","",text,"running"),false);}
  // 工具执行前落库刚生成的正文，持久化顺序才是“先说明、后执行”；并行工具只能提交一次。
  async Task FlushCommentary()
  {
   await commentaryGate.WaitAsync();
   try{await PublicText(replyText.Complete());replyText=new();if(answer.Length>0){await Step("commentary",answer.ToString(),"completed",round:modelRound);answer.Clear();}}
   finally{commentaryGate.Release();}
  }
  async Task Native(AgentNativeEvent item){
   if(item.Tool=="model_reasoning"){thoughts[item.Id]=item.Text;await FlushThoughts(lastThought.Length==0);return;}
   if(item.Tool=="model_activity"){if(nativeSeen.TryAdd(modelRound+"/activity/"+item.Status,0)){Interlocked.Exchange(ref thoughtHeartbeat,1);await Step("model",item.Status switch{"thinking"=>"模型正在思考","tool"=>"正在准备工具调用",_=>"模型已响应"},round:modelRound);}return;}
   if(!nativeSeen.TryAdd(modelRound+"/"+item.Id+"/"+item.Tool+"/"+item.Status+"/"+string.Join("|",item.Sources.Select(s=>s.Url+s.Description)),0))return;
   readProgress.Reset();
   await Participate();if(item.Status!="running")await RememberNativeToolResult(conversation,key,modelRound,item);
   await Publish(new(key,0,modelRound,"native_tool",item.Tool,"互联网资料",item.Status){NativeId=item.Id,Web=item.Sources,Summary=item.Text.Length>0?new("网页读取摘要：{0}",item.Text):null});
  }
  async ValueTask<bool> AutoApprove(ToolAutoApprovalRuleContext rule)
  {
    var call=rule.FunctionCallContent;if(call.Name!=CommitProposalTool.Name||liveInput?.HasUnobserved==true)return false;
    var args=JsonSerializer.SerializeToElement(call.Arguments);
    if(RequestsConfirmation(args)||ApprovalArgumentError(call,args) is not null)return false;
    var id=args.GetProperty("proposalId").GetGuid();var hash=args.GetProperty("expectedHash").GetString()!;
    var allowed=await run.AgentRead(async(db,a)=>{
     var turn=await Running(db,a,conversation,key);var c=await Access(db,a,conversation);
     var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==id);if(p is null)return false;
     if(args.TryGetProperty("confirmationMessageId",out _)||args.TryGetProperty("confirmationText",out _)){
      var message=ReadMessageApproval(args,hash);if(message is null)return false;
      if(p.State=="confirmed"&&p.ConfirmationSource=="manual"&&messageApprovals.TryGetValue(id,out var boundMessage)&&boundMessage==message){await ValidateProposalAudience(db,a,c,p);return true;}
      if(!await CanApproveMessageAsync(db,a,c,turn,p,message,context))return false;
      messageApprovals[id]=message;return true;
     }
     if(p.State=="confirmed"&&p.TurnId==key&&p.Hash==hash&&p.ConfirmationSource=="automatic"&&automaticApprovals.TryGetValue(id,out var bound)&&bound==hash){await ValidateProposalAudience(db,a,c,p);return true;}
     return await CanAutoApproveAsync(db,a,c,turn,p,hash);
    });
    if(allowed&&!messageApprovals.ContainsKey(id))automaticApprovals[id]=hash;return allowed;
  }
  async ValueTask<object?> Invoke(AgentTool definition,AIFunctionArguments arguments,CancellationToken cancellation)
  {
   await Participate();
   await FlushCommentary();
   using var access=await concurrency.EnterAsync(definition.Effect==AgentToolEffect.Read,cancellation);
   var index=Interlocked.Increment(ref receiptIndex);var call=new AgentCall(Guid.NewGuid().ToString("N"),definition.Name,JsonSerializer.Serialize(arguments));
   var titleDetail=AgentProgressTitles.ForCall(call.Name,call.Arguments);
   await Publish(new(key,0,index,"tool_started",call.Name,AgentProgressTitles.Label(call.Name),"running"){TitleDetail=titleDetail,CallIndex=index});
   using var trace=new System.Diagnostics.Activity("agent-tool").AddTag("tool",call.Name).Start();
   var clock=System.Diagnostics.Stopwatch.StartNew();
   using var timeout=CancellationTokenSource.CreateLinkedTokenSource(cancellation);timeout.CancelAfter(TimeSpan.FromSeconds(policy.TimeoutSeconds));
   string result;(string Text,bool Prepared)? observedResult=null;bool prepared=false;AgentProgressEvent? sources=null;
   try{
    CheckToolFields(definition.Schema,ValidationInput(call.Name,JsonSerializer.Deserialize<JsonElement>(call.Arguments)));
    if(call.Name==SearchToolsTool.Name){await CheckRequestBudget();result=await SearchToolsAsync(tools,functions,JsonSerializer.Deserialize<JsonElement>(call.Arguments),timeout.Token);lock(loadedDefinitions)loadedDefinitions.UnionWith(AgentToolCatalog.LoadedToolNames(result));}
    else if(call.Name=="set_conversation_presentation"){presentation=ReadPresentation(call);result="{\"status\":\"recorded\"}";}
    else if(call.Name==CommitProposalTool.Name){
     var args=JsonSerializer.Deserialize<JsonElement>(call.Arguments);var id=args.GetProperty("proposalId").GetGuid();var hash=args.GetProperty("expectedHash").GetString();
     Task<(Guid ResultId,string Receipt)> Save()=>run.Write(async(db,a)=>{
      var turn=await Running(db,a,conversation,key);var c=await Access(db,a,conversation);var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==id)??throw new RuleViolation("提案不存在或不可访问。");await ValidateProposalAudience(db,a,c,p);
      // 即使消息刚落库、尚未来得及通知注入队列，也先阻止以旧上下文保存。
      if(c.Kind=="group"&&(await db.AgentTurnsAsync(a,conversation)).Any(t=>!t.InvokeAgent&&t.Sequence>turn.Sequence&&!ConversationTurnMetadata.InputReceived(t)))throw new RuleViolation("收到新的群聊补充，请先处理后再提交。","new_input_pending");
      var source=await ValidateCommitApprovalAsync(db,a,c,turn,p,hash!,context.ConfirmedOperation,approvalAccepted,RequestsConfirmation(args),automaticApprovals,messageApprovals,context);
      if(p.Hash!=hash||p.State is not("pending" or "confirmed")||p.State=="pending"&&p.ExpiresAt<=DateTime.UtcNow)throw new RuleViolation("提案已变化或失效。","proposal_conflict");
      if(messageApprovals.ContainsKey(id))await ValidateConfirmationExecutorAsync(db,a,c,p);
      var alreadySaved=p.State=="confirmed";var resultId=alreadySaved?p.ResultId!.Value:await SaveConfirmedProposal(db,a,c,p);
      if(!alreadySaved&&resultId!=Guid.Empty){
       var externalMessage=current is ITransactionalCurrentUser {ManualConfirmationOnly:true}&&messageApprovals.ContainsKey(id)?turn.Id:(Guid?)null;
       await db.RecordAgentConfirmationAsync(a,p,source,externalMessage);
      }
      // Preserve the existing transaction boundary: an invalidated proposal may
      // have been marked superseded; report the conflict after that state commits.
      if(resultId==Guid.Empty){timeout.Token.ThrowIfCancellationRequested();return(resultId,"");}
      var completed=(await db.AgentProposalsAsync(a,conversation)).Single(x=>x.Id==id);
      var receipt=await BuildCommitReceipt(db,a,completed,alreadySaved);
      timeout.Token.ThrowIfCancellationRequested();return(resultId,receipt);
     });
     var saved=await (liveInput is null?Save():liveInput.WriteAsync(Save));
     if(saved.ResultId==Guid.Empty)throw new RuleViolation("提案未保存。来源资料或预览内容已变化，请重新核对提案。","version_conflict");
     result=saved.Receipt;
     await referenceGate.WaitAsync(cancellation);try{ObserveCommitResult(references,JsonSerializer.Deserialize<JsonElement>(result));}finally{referenceGate.Release();}
    }else{
     AgentTurnReferences local;await referenceGate.WaitAsync(cancellation);try{local=definition.Effect==AgentToolEffect.Read?new():references.Copy();}finally{referenceGate.Release();}
     var response=call.Name==AgentWebTools.ReadPage?await ReadWebPage(conversation,key,index,connection,call,Native,timeout.Token,cancellation):await ExecuteTool(conversation,key,call,local,vectors,timeout.Token,p=>Publish(new(key,0,index,"document_progress",call.Name,"正在读取附件页面","running"){Page=p.Page,Total=p.Total,CallIndex=index}));
     observedResult=response;result=response.Text;prepared=response.Prepared;timeout.Token.ThrowIfCancellationRequested();
     await referenceGate.WaitAsync(cancellation);try{if(ReusableQuery(call.Name))ObserveReferences(references,call.Name,JsonSerializer.Deserialize<JsonElement>(result));MergeReferences(references,local);}finally{referenceGate.Release();}
     sources=ProjectSources(key,0,index,call.Name,result)with{CallIndex=index};
    }
   }
   catch(MissingInputException ex){result=await FailureReceipt(conversation,key,new{status="needs_input",missingFields=ex.Fields,businessSaved=false});}
   catch(MasterDataConflictException ex){result=await FailureReceipt(conversation,key,new{status="existing_candidates",kind=ex.Kind,candidates=ex.Candidates,businessSaved=false});}
   catch(ToolArgumentsException ex){Console.Error.WriteLine($"[tool:{call.Name}] invalid {ex.Path} expected={ex.Expected} actual={ex.Actual}");var repair=OperationRepairHint(call.Name,key,call.Arguments,index,ex.Path,ex.Context,ex.Expected);result=await FailureReceipt(conversation,key,new{status="invalid_arguments",error=ex.Code,code=ex.Code,path=ex.Path,missingRequiredFields=ex.Missing,expected=ex.Expected,actual=ex.Actual,context=ex.Context,errors=ex.Errors,errorsTruncated=ex.ErrorsTruncated,correctionHint="一次修正 errors 中全部已报告问题；errorsTruncated=true 时仍可能有遗漏。反复遇到相同参数错误时，用 search_tools 按子工具精确名称重新加载定义，不照抄历史调用或重复提交原值。",businessSaved=false},repairOf:repair);}
   catch(Exception ex)when(!cancellation.IsCancellationRequested&&(ex is OperationCanceledException&&timeout.IsCancellationRequested||IsTimeout(ex))){await InvalidateCurrentProposal(conversation,key,context.ConfirmedOperation?.Id);result=ToolTimeoutResult(policy.TimeoutSeconds,observedResult);if(observedResult is {Prepared:false} saved)sources=ProjectSources(key,0,index,call.Name,saved.Text)with{CallIndex=index};}
   catch(RuleViolation ex)when(BusinessExecutor.IsTransient(ex)){
    var diagnosticId=Guid.NewGuid().ToString("N");
    logger?.LogWarning("Agent tool temporarily unavailable: diagnostic={DiagnosticId}, conversation={Conversation}, turn={Turn}, tool={Tool}, code={Code}, database_state={DatabaseState}, attempts={Attempts}, context={Context}",diagnosticId,conversation,key,call.Name,ex.Code,ex.Data["databaseState"],ex.Data["attempts"]??1,JsonSerializer.Serialize(ex.Data["businessContext"],ContextJson));
    if(logger is null)Console.Error.WriteLine($"[tool:{call.Name}] temporary_failure diagnostic={diagnosticId} conversation={conversation} turn={key} code={ex.Code} database_state={ex.Data["databaseState"]} attempts={ex.Data["attempts"]??1} context={JsonSerializer.Serialize(ex.Data["businessContext"],ContextJson)}");
    result=TemporaryToolFailure(ex,diagnosticId,call.Name);
   }
   catch(RuleViolation ex){Console.Error.WriteLine($"[tool:{call.Name}] blocked {ex.Code} {ex.Message}");var repair=OperationRepairHint(call.Name,key,call.Arguments,index,OperationRepairPath(ex.Data["businessContext"]),ex.Data["businessContext"],ex.Message);var changed=ex.Code is "new_input_pending" or "access_denied"?false:call.Name==CommitProposalTool.Name?await InvalidateCurrentProposal(conversation,key,context.ConfirmedOperation?.Id):await InvalidateChangedProposal(conversation,key);var terminal=ex.Code is "document_access_denied" or "image_unavailable";result=terminal?await FailureReceipt(conversation,key,new{status="blocked",code=ex.Code,reason=ex.Message,context=ex.Data["businessContext"],businessSaved=false,terminal=true,next="访问已终止：不要换页码、换文件或换工具反复重试。需要原文时请用户重新上传，或在授权范围内重新选择文件。"},changed,repair):await FailureReceipt(conversation,key,new{status="blocked",code=ex.Code,reason=ex.Message,context=ex.Data["businessContext"],businessSaved=false},changed,repair);}
   if(definition.Effect!=AgentToolEffect.Read)Interlocked.Exchange(ref runtimeDirty,1);
   await RememberToolResult(conversation,key,index,call,result,sources);
   readProgress.Observe(definition,result);
   await Publish(new(key,0,index,"tool_completed",call.Name,AgentProgressTitles.Label(call.Name),AgentProgressSummaries.Status(result)){TitleDetail=AgentProgressTitles.FromResult(call.Name,result)??titleDetail,Summary=AgentProgressSummaries.FromResult(call.Name,result),CallIndex=index,DurationMs=clock.ElapsedMilliseconds});
   if(sources is not null)await Publish(sources);
   if(prepared)await Step("proposal","已准备提案","pending",call.Name,index,callIndex:index);
   // 历史和记忆回读没有可再次定位的持久化副本，不能给模型一个指向自身的回读地址。
   return AgentToolResult.TransientTools.Contains(call.Name)
    ?AgentToolResultProjection.Reduce(result,null,null)
    :AgentToolResultProjection.Reduce(result,key,index);
  }
  await using var lease=new AgentTurnLease(async()=>{
   // 先续期再鉴权：鉴权查询变慢或瞬时失败时，不能先让同一个存活回合的租期过期。
   var userId=await current.GetIdAsync();
   return await database.RunBusinessAsync(async db=>{
    var a=await db.ActorAsync(userId);
    if(!await db.RenewAgentTurnAsync(a,conversation,key,AgentTurnLease.Seconds))return false;
    await Running(db,a,conversation,key);return true;
   });
  },execution,$"conversation={conversation:N} turn={key:N}");
  try{
   await Step("started","正在理解任务并选择下一步");
   await Step("model","正在读取会话上下文");
   if(context.AllowSilence)await Step("participation","先看看要不要接话…");
   var authorizedIds=context.History.Select(t=>t.Id).ToHashSet();
   var records=await run.AgentRead((db,a)=>db.AgentMessagesAsync(a,conversation,authorizedIds.ToArray()));
   var stored=records.ToDictionary(r=>r.TurnId);
   var history=new List<ChatMessage>();
   foreach(var turn in context.History){
    // The current group batch belongs to the protected request, just like a private message.
    if(context.GroupMessageIds?.Contains(turn.Id)==true)continue;
    var groupParent=ConversationTurnMetadata.ReceivedByTurn(turn);
    var appendedTo=ConversationTurnMetadata.AppendedTo(turn)??groupParent;
    var userId=appendedTo is Guid parent?parent+(groupParent is null?"/append/":"/group/")+turn.Id:turn.Id+"/user";
    if(appendedTo is not null&&history.Any(m=>m.MessageId==userId))continue;
    if(stored.TryGetValue(turn.Id,out var record)){
     var messages=JsonSerializer.Deserialize<List<ChatMessage>>(record.Json)??[];
     // 只更新原请求；审批回合可能只有审批响应和成员补充，不能拿首条文本覆盖补充。
     if(turn.ContinuationProposalId is null&&(context.Kind=="group"||turn.Attachments.Count>0)){var user=messages.FirstOrDefault(m=>m.Role==ChatRole.User&&m.MessageId==userId);if(user is not null)user.Contents=[new TextContent(JsonSerializer.Serialize(new{kind=ConversationTurnMetadata.IsGroupReply(turn)?"group_attention":turn.InvokeAgent?"agent_request":"group_discussion",turn.AuthorId,turn.AuthorName,turn.CreatedAt,content=turn.Input,attachments=turn.Attachments,mentions=ConversationTurnMetadata.Mentions(turn)},ContextJson))];}
     if(messages.SelectMany(m=>m.Contents).OfType<FunctionResultContent>().Any(r=>r.Result?.ToString()?.Length>12000))
      AgentToolResultProjection.ReduceHistory(messages,turn.Id,await run.AgentRead((db,a)=>db.AgentToolResultsAsync(a,turn.Id,true)));
     messages.RemoveAll(m=>m.MessageId?.Contains("/append/",StringComparison.Ordinal)==true&&!context.History.Any(t=>m.MessageId==ConversationTurnMetadata.AppendedTo(t)+"/append/"+t.Id));
     // 独立群消息被删除或变得不可见后，运行历史中的注入副本也不能复活。
     messages.RemoveAll(m=>m.MessageId?.Contains("/group/",StringComparison.Ordinal)==true&&!context.History.Any(t=>m.MessageId==ConversationTurnMetadata.ReceivedByTurn(t)+"/group/"+t.Id));
     history.AddRange(AgentToolResultProjection.WithoutTransientTools(messages));
    }
    else{
     if((turn.Input.Length>0||turn.Attachments.Count>0)&&turn.ContinuationProposalId is null)history.Add(new(ChatRole.User,context.Kind=="group"||turn.Attachments.Count>0?JsonSerializer.Serialize(new{kind=ConversationTurnMetadata.IsGroupReply(turn)?"group_attention":turn.InvokeAgent?"agent_request":"group_discussion",turn.AuthorId,turn.AuthorName,turn.CreatedAt,content=turn.Input,attachments=turn.Attachments,mentions=ConversationTurnMetadata.Mentions(turn)},ContextJson):turn.Input){MessageId=userId});
     if(turn.Answer.Length>0&&(HasModelAnswer(turn)||turn.ContinuationProposalId is null&&!context.Proposals.Any(p=>p.TurnId==turn.Id)))history.Add(new(ChatRole.Assistant,turn.Answer){MessageId=turn.Id+"/answer"});
    }
   }
   // Framework history contains no caller-supplied system messages. Current context is always regenerated.
   history.RemoveAll(m=>m.Role==ChatRole.System||m.Role.Value=="developer");
   NormalizeApprovalHistory(history);
   // 执行引用与模型可见历史对齐，避免旧查询仍可见、引用却只恢复了近期三轮。
   MergeReferences(references,RestoreReferences(history));
   var provider=new WorkspaceChatHistoryProvider(history,items=>run.AgentWrite(async(db,a)=>{await Running(db,a,conversation,key);await db.SaveAgentMessagesAsync(a,key,JsonSerializer.Serialize(AgentToolResultProjection.WithoutTransientTools(items)));return true;}));
   var origin=(context.ConfirmedOperation??context.RecheckOperation)?.TurnId;
   var evidence=context.PreviousProgress??[];
   var recentTools=AgentToolCatalog.RecentToolNames(evidence.Where(r=>r.TurnId!=origin).Concat(evidence.Where(r=>r.TurnId==origin)).ToArray());
   var preloadCounter=tokenCounter??AgentRequestContext.FallbackCounter;
   var initialTools=AgentToolCatalog.InitialTools(tools,recentTools,AgentContextPolicy.ToolRetentionBudget(connection),definitions=>preloadCounter.CountForCompaction(connection,[],definitions),context.Files?.Count>0).Append(SearchToolsTool).ToArray();
   loadedDefinitions.UnionWith(initialTools.Select(t=>t.Name));
   // 历史回合会继承来源；同一失效来源只说明一次，避免系统消息随回合数重复膨胀。
   var unavailableSources=context.History.SelectMany(t=>t.UnavailableSources).Distinct().Order().ToArray();
   var historyNotices=unavailableSources.Length==0?Array.Empty<ChatMessage>():[new ChatMessage(ChatRole.System,"[历史来源状态] 当前访问权限已核验，以下原件已删除或引用失效。引用这些来源的历史内容只作当时的记录，不能当成当前证据或新的执行授权；需要原文时须重新查询。\n"+JsonSerializer.Serialize(new{sources=unavailableSources},ContextJson))];
   var directory=AgentToolCatalog.Capabilities(tools,AgentContextPolicy.RequestLimit(connection)/20,loadedDefinitions);
   var capabilities=new ChatMessage(ChatRole.System,"[可用能力分组]\n"+directory+"\n分组后附本轮开始时可按需加载的工具名。优先直接调用当前可调用清单中的工具。缺少定义（含组合操作的子工具）时才用 search_tools，优先用空格分隔的精确名称一次加载。");
   var contextMessages=BuildContext(context,policy).Select(AgentMessages.FromLegacy).Concat(historyNotices).Append(capabilities).ToArray();
   // 回合级事件与运行时事实一起放在当前请求之前，不再进入跨回合的指令区。
   var turnFactMessages=TurnFacts(context).Select(AgentMessages.FromLegacy).ToArray();
   // 容量统一在实际请求组装完成后检查，使用同一压缩入口和诊断日志。
   var scope=await run.AgentRead(async(db,a)=>{
    var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);
    var cutoff=await SharedHistoryCutoff(db,a,c);var turns=await db.AgentTurnsAsync(a,conversation);var startedAt=turns.Single(t=>t.Id==key).Sequence;
    // 启动后到达的补充由插话流程核验，不是此前被权限过滤的历史。
    var hidden=turns.Where(t=>t.Id!=key&&(c.Kind!="group"||t.Sequence>cutoff&&t.Sequence<startedAt)&&!authorizedIds.Contains(t.Id)&&!ConversationTurnMetadata.IsSilentGroupReply(t)).Select(t=>t.Id).Order();
    // 旧会话可能含暂停的审批，直接接收新消息会让框架向历史注入一次拒绝回执。
    return Hash(new{ApprovalHistory=2,connection.VersionId,Audience=AudienceStamp(audience),c.ContextRevision,hidden,c.HasDeletedTurns,unavailableSources});
   });
   var store=new WorkspaceAgentSessionStore(()=>run.AgentRead((db,a)=>db.AgentFrameworkStateAsync(a,conversation)),json=>run.AgentWrite(async(db,a)=>{await Running(db,a,conversation,key);await db.SaveAgentFrameworkStateAsync(a,conversation,json,scope);return true;}),scope);
   using var transport=(chatClients??model as IAgentChatClientFactory)?.Create(connection)??new AgentModelChatClient(model,connection);
   using var summaryTransport=(chatClients??model as IAgentChatClientFactory)?.CreateSummary(connection)??new AgentModelChatClient(model,connection,true);
   var requestContext=new AgentRequestContext.Session();
   using var summaryRequests=new AgentRunChatClient(summaryTransport,Math.Min(policy.TimeoutSeconds,AgentContextPolicy.SummaryTimeoutSeconds),()=>Task.CompletedTask,o=>RecordAuxiliaryObservation(conversation,key,modelRound,connection.VersionId,o with{Phase="history_compaction",Status=o.Status=="cancelled"&&!execution.IsCancellationRequested?"timeout":o.Status}),_=>Task.CompletedTask,authorize:CheckRequestBudget,prepare:(messages,options,ct)=>AgentRequestContext.PrepareAsync(messages,options,connection,tokenCounter,null,ct),ready:()=>Step("compacting","正在整理较早上下文"));
   using var compactor=new AgentSummaryChatClient(summaryRequests,connection:connection,counter:tokenCounter);
   async Task<IReadOnlyList<ChatMessage>> PrepareRequest(IReadOnlyList<ChatMessage> messages,ChatOptions? options,CancellationToken ct)
   {
    requestTiming=null;
    var preparation=System.Diagnostics.Stopwatch.StartNew();long stateMs=0,captureMs=0;var phase="state";
    try{
    await Step("model","正在准备模型请求",round:modelRound);
    // MAF 的审批和插话接续可能重新克隆初始选项；沿用本次运行已加载的同一函数对象。
    // 空工具集是框架的收尾请求，不重新打开工具调用。
    if(options?.Tools is {Count:>0})lock(loadedDefinitions)options.Tools=options.Tools.Concat(loadedDefinitions.Where(functions.ContainsKey).Order(StringComparer.Ordinal).Select(n=>functions[n])).DistinctBy(t=>t.Name).ToList();
    // 只在工具可能改变提案后读一次状态；普通查询轮次不额外访问数据库。
    if(Interlocked.Exchange(ref runtimeDirty,0)!=0){
     var visible=context.History.Select(t=>t.Id).Append(key).ToHashSet();
     var proposals=await run.AgentRead(async(db,a)=>(await db.AgentProposalsAsync(a,conversation)).Where(p=>visible.Contains(p.TurnId)).ToArray());
     runtimeContext=runtimeContext with{Proposals=proposals};
    }
    stateMs=preparation.ElapsedMilliseconds;phase="capture";
    messages=await (liveInput is null?CaptureInputs(messages,provider):liveInput.InspectAsync(()=>CaptureInputs(messages,provider),ct));
    captureMs=preparation.ElapsedMilliseconds-stateMs;ct.ThrowIfCancellationRequested();phase="context";
    // 历史前缀保持稳定：事件、轮次与运行时事实统一插在当前请求之前。
    var stable=messages.Where(m=>m.Role!=ChatRole.System||!m.Text.StartsWith(RuntimeFactsPrefix,StringComparison.Ordinal)).ToArray();
    ChatMessage[] turn=[new(ChatRole.System,RuntimeFacts(runtimeContext,policy,key)),..RoundBudget(policy,modelRound),..turnFactMessages];
    if(readProgress.EndRound()&&options?.Tools is {Count:>0}){
     turn=[..turn,new(ChatRole.System,AgentReadProgress.Reminder)];
     logger?.LogInformation("Agent repeated read results: turn={Turn}, round={Round}",key,modelRound);
    }
    messages=AgentRequestContext.InsertBeforeCurrentRequest(stable,turn,key);
    var prepared=await AgentRequestContext.PrepareAsync(messages,options,connection,tokenCounter,compactor,ct,requestContext,protectedTurn:key,report:ContextTiming,includeToolAvailability:true,pinnedTools:PendingOperationFunctions(runtimeContext.Proposals,functions));
    if(options?.Tools is {Count:>0})lock(loadedDefinitions){loadedDefinitions.Clear();loadedDefinitions.UnionWith(options.Tools.Select(t=>t.Name));}
    // 审批接续会克隆初始选项；模型看到的动态定义必须也能被外层 FICC 找到。
    // 复用框架执行目录，只登记本次实际暴露的普通工具；审批工具仍走原生审批管线。
    if(toolInvoker is not null)toolInvoker.AdditionalTools=options?.Tools?.Where(t=>t.GetService<ApprovalRequiredAIFunction>() is null).ToArray()??[];
    ct.ThrowIfCancellationRequested();phase="ready";
    return prepared;
    }finally{
     // 准备耗时与供应商耗时分开，定位状态读取、插话队列/回执落库及上下文整理。
     logger?.LogInformation("Agent request preparation: turn={Turn}, round={Round}, total_ms={TotalMs}, state_ms={StateMs}, capture_ms={CaptureMs}, context_ms={ContextMs}, phase={Phase}, model={Model}, messages={Messages}, tools={Tools}, tool_definition_bytes={ToolDefinitionBytes}, tool_estimated_tokens={ToolEstimatedTokens}",key,modelRound,preparation.ElapsedMilliseconds,stateMs,captureMs,phase is "context" or "ready"?preparation.ElapsedMilliseconds-stateMs-captureMs:0,phase,connection.Model,messages.Count,requestTiming?.ToolCount??options?.Tools?.Count??0,requestTiming?.ToolDefinitionBytes,requestTiming?.ToolEstimatedTokens);
    }
   }
   using var observed=new AgentRunChatClient(transport,policy.TimeoutSeconds,async()=>{
    if(modelRound>policy.MaximumRounds)throw new AgentRoundCappedException();
    // 请求级授权已由 authorize 在紧贴供应商调用处完成，这里不再重复一次全量核对。
    await FlushCommentary();await FlushThoughts(true);thoughts.Clear();lastThought="";modelRound++;responseHasTools=false;
   },o=>RecordResponseObservation(conversation,key,modelRound,connection.VersionId,o,""),Native,authorize:CheckRequestBudget,prepare:PrepareRequest,textOutput:text=>PublicText(replyText.Append(text)),reasoningOutput:async text=>{thoughts["chat"]=((thoughts.GetValueOrDefault("chat")??"")+text);if(thoughts["chat"].Length>32000)thoughts["chat"]=thoughts["chat"][..32000];await FlushThoughts(lastThought.Length==0);},ready:async()=>{await Step("model",modelRound==1?"等待模型响应":"正在组织回复或选择工具",round:modelRound);});
   functions=tools.Append(SearchToolsTool).ToDictionary(t=>t.Name,t=>(AITool)(t.Name==CommitProposalTool.Name?new ApprovalRequiredAIFunction(new AgentBusinessFunction(t,(args,ct)=>Invoke(t,args,ct))):new AgentBusinessFunction(t,(args,ct)=>Invoke(t,args,ct))));
   var agent=observed.AsHarnessAgent(new(){Id="xiaoyi",Name="小易",HarnessInstructions="",ChatOptions=new(){Tools=initialTools.Select(t=>functions[t.Name]).ToList(),AllowMultipleToolCalls=true},ChatHistoryProvider=provider,AIContextProviders=[new WorkspaceAgentContextProvider(contextMessages.Where(m=>m.Role==ChatRole.System).ToArray())],MaximumIterationsPerRequest=policy.MaximumRounds,DisableFileMemory=true,DisableTodoProvider=true,DisableAgentModeProvider=true,DisableAgentSkillsProvider=true,DisableToolAutoApproval=context.LegacyApproval,ToolApprovalAgentOptions=new(){MaxAutoApprovalIterations=policy.MaximumRounds,AutoApprovalRules=[AutoApprove]},DisableWebSearch=true,DisableCompaction=true,OpenTelemetrySourceName="MonoFlow.Xiaoyi"});
   // A call to a tool outside the authorized catalog ends the request instead of being fed back as "not found".
   if(agent.GetService<FunctionInvokingChatClient>() is {} invoker){invoker.AllowConcurrentInvocation=true;invoker.IncludeDetailedErrors=false;invoker.MaximumConsecutiveErrorsPerRequest=3;invoker.TerminateOnUnknownCalls=true;
    toolInvoker=invoker;
    var next=invoker.FunctionInvoker;
    invoker.FunctionInvoker=async(call,ct)=>{
     if(call.CallContent.Name==SkipGroupReplyTool.Name){
      if(liveInput?.HasUnobserved==true||!context.AllowSilence||call.FunctionCount!=1||receiptIndex!=0||answer.Length!=0||Volatile.Read(ref participating)!=0)return "请完成当前回应；保持安静只能在尚未回应或调用工具时单独选择。";
      silent=true;call.Terminate=true;await Step("participation","这次不插话","silent",round:modelRound);return "silent";
     }
     if(call.CallContent.Exception is not null)return JsonSerializer.Serialize(new{status="invalid_arguments",code="invalid_tool_arguments",businessSaved=false});
     return next is null?await call.Function.InvokeAsync(call.Arguments,ct):await next(call,ct);
    };
   }
   var sessionKey=new AgentSessionStoreKey(conversation.ToString("N"));
   AgentSession session;FunctionCallContent? resumeCall=null;
   var requestText=context.GroupReply?GroupRequest(context.History,context.GroupMessageIds!):context.Kind=="group"||context.MessageFiles?.Count>0?JsonSerializer.Serialize(new{kind="agent_request",authorId=context.UserId,authorName=context.UserName,createdAt=context.StartedAt,content=input,attachments=context.MessageFiles},ContextJson):input.Length>0?input:"[用户本次仅发送了附件，尚未说明处理要求。]";
   IList<ChatMessage> request=[new(ChatRole.User,requestText){MessageId=key+"/user"}];
   if(context.ConfirmedOperation is {} proposal){
    var json=await run.AgentRead((db,a)=>db.AgentApprovalAsync(a,conversation,proposal.Id));
    var approval=BoundApproval(json,proposal)??throw new RuleViolation(InvalidApprovalMessage,"proposal_conflict");
    // 人工卡跨回合独立确认。框架能反序列化的快照也可能没有相应暂停调用，
    // 或已被后续对话越过。只执行原卡约束的调用，并把它与真实回执一起交给当前会话。
    session=await agent.CreateSessionAsync(cancellationToken:execution.Token);
    resumeCall=(FunctionCallContent)approval.ToolCall;
    if(!approvalAccepted)await run.Write(async(db,a)=>{await db.ChangeAgentProposalAsync(a,proposal.Id,"cancelled");return true;});
   }else{
    protectedInputs.Add(request[0]);
    session=await store.GetOrCreateSessionAsync(agent,sessionKey,execution.Token);
   }
   requestContext.Bind(session.StateBag);
   if(liveInput is not null){
    activeSession=session;injector=agent.GetService<MessageInjectingChatClient>()??throw new InvalidOperationException("Harness message injection is unavailable.");
    liveInput.Open(async message=>{var added=await AppendInputAsync(conversation,key,message,execution.Token);if(added is null)return;protectedInputs.Add(added);liveInput.Received();await injector.EnqueueMessagesAsync(session,[added]);});
   }
   if(resumeCall is not null){
    // 和原生审批共用提交事务、插话互斥、执行回执与进度。只将这一对调用和结果交给当前授权历史。
    object? result="Tool call invocation rejected.";
    if(approvalAccepted){
     var commit=tools.SingleOrDefault(t=>t.Name==CommitProposalTool.Name)??throw new RuleViolation("当前账号无权提交这份提案。","access_denied");
     result=await Invoke(commit,new AIFunctionArguments(resumeCall.Arguments!),execution.Token);
    }
    request=[new(ChatRole.Assistant,[resumeCall]){MessageId=key+"/approval-call"},
             new(ChatRole.Tool,[new FunctionResultContent(resumeCall.CallId,result)]){MessageId=key+"/approval-result"}];
   }
   // Invalid approval arguments are rejected through the native protocol so the model can correct them.
   // MAF still owns tool invocation, approval binding and continuation; modelRound bounds all retries.
   while(true){
   var approvals=new List<ToolApprovalRequestContent>();
   await foreach(var update in agent.RunStreamingAsync(request,session,cancellationToken:execution.Token)){
    foreach(var content in update.Contents){
     if(content is FunctionCallContent){responseHasTools=true;}
     if(content is ToolApprovalRequestContent approval)approvals.Add(approval);
    }
   }
   await PublicText(replyText.Complete());
   // Close admission atomically with checking for unseen input. MAF owns delivery on each continuation.
   if(liveInput is not null&&!await liveInput.TryCloseAsync()){
    request=approvals.Count==0?[]:[new(ChatRole.User,approvals.Select(p=>(AIContent)p.CreateResponse(false,"收到新的补充指令，请先处理后再提交。")).ToList()){MessageId=key+"/input-approval/"+modelRound}];
    continue;
   }
   if(approvals.Count==0){
    if(replyText.Internal&&!correctedInternalReply&&!responseHasTools&&!silent){
     if(liveInput is not null)await liveInput.ResumeAsync();correctedInternalReply=true;
     request=[new(ChatRole.System,"上一条输出是内部工具历史摘要，未展示给用户。请依据已取得的结果回答当前请求，给出简洁可读的答复，不要复述 [Tool Calls] 或原始工具回执。")];
     continue;
    }
    break;
   }
   var rejection=await BindApprovalRequestsAsync(conversation,key,approvals,context,new((await agent.SerializeSessionAsync(session,cancellationToken:execution.Token)).GetRawText(),scope));
   if(rejection is null){awaitingApproval=true;break;}
   if(liveInput is not null)await liveInput.ResumeAsync();
   // A rejection never invokes commit_proposal and never invalidates the retained proposal.
   foreach(var approval in approvals){
    var call=(FunctionCallContent)approval.ToolCall;
    var index=Interlocked.Increment(ref receiptIndex);
    await RememberToolResult(conversation,key,index,new(call.CallId,call.Name,JsonSerializer.Serialize(call.Arguments)),rejection,null);
    await Publish(new(key,0,index,"tool_completed",call.Name,AgentProgressTitles.Label(call.Name),AgentProgressSummaries.Status(rejection)){Summary=AgentProgressSummaries.FromResult(call.Name,rejection),CallIndex=index});
   }
   request=[new(ChatRole.User,approvals.Select(p=>(AIContent)p.CreateResponse(false,rejection)).ToList()){MessageId=key+"/approval-rejected/"+modelRound}];
   }
   await FlushThoughts(true);
   // 暂停状态只属于原卡。普通追问不能替用户拒绝或消费任何一张待确认卡。
   if(awaitingApproval)await store.DeleteSessionAsync(agent,sessionKey,execution.Token);
   else await store.SaveSessionAsync(agent,sessionKey,session,execution.Token);
   if(awaitingApproval){if(answer.Length==0)answer.Append(context.Language=="en-US"?"Take a look, and I'll save it once you confirm.":"你核对一下，确认后我再保存。");await Step("proposal","等你确认","pending");}
   else if(!silent&&(answer.Length==0||responseHasTools))
   {
    // 只有预算确实用完才受控收尾；仍有轮次却没拿到终答属于协议故障，照常失败。
    if(modelRound>policy.MaximumRounds)capped=true;
    else throw new RuleViolation("这轮还没处理完，已有的结果我先保留着，你可以接着让我继续。");
   }
  }
  // The round budget is a plan boundary, not a fault: the turn still delivers what it completed and
  // keeps the prepared draft confirmable. A provider call arriving after tools were withdrawn is the
  // same boundary, so both end through this path instead of failing the turn and discarding the draft.
  catch(Exception ex) when(ex is AgentRoundCappedException || ex.InnerException is AgentRoundCappedException){capped=true;}
  catch(RuleViolation ex) when(ex.Code is "tools_withdrawn"){
   if(ex.Data[nameof(ModelObservation)] is ModelObservation o)await RecordInterruptedResponse(conversation,key,modelRound,connection.VersionId,o,"failed");
   capped=true;
  }
  catch(OperationCanceledException ex){if(ex.Data[nameof(ModelObservation)] is ModelObservation o)await RecordInterruptedResponse(conversation,key,modelRound,connection.VersionId,o,token.IsCancellationRequested?"cancelled":"timeout");error=token.IsCancellationRequested?"这轮已取消，之前的记录还在。":lease.Failure??"这次没等到结果，执行记录已保留，可以重试或接着处理。";}
  catch(RuleViolation ex){if(ex.Data[nameof(ModelObservation)] is ModelObservation o)await RecordInterruptedResponse(conversation,key,modelRound,connection.VersionId,o,IsTimeout(ex)?"timeout":"failed");conflictTransient=ex.Code=="data_conflict";error=conflictTransient?(answer.Length>0?"这次遇到并发写入，本轮未完成；已完成部分已保留，可以继续让我处理。":"这次遇到并发写入，本轮未完成；可以继续让我处理。"):ex.Message;}
  catch(Exception ex)when(ex is not OutOfMemoryException){if(ex.Data[nameof(ModelObservation)] is ModelObservation o)await RecordInterruptedResponse(conversation,key,modelRound,connection.VersionId,o,"failed");error="这轮没完成，可以重试。";System.Diagnostics.Trace.TraceError("Xiaoyi framework run failed: {0}",ex.GetType().FullName);}
  if(liveInput is not null)await liveInput.CloseAsync();
  if(lease.Failure is not null)error=lease.Failure;
  // 收尾事务前把缓冲的进度落库，事件顺序由 sequence 决定，与插入时刻无关；
  // 回合已被回收时丢掉缓冲即可，收尾事务会写出真正的终态。
  await events.WaitAsync();try{await FlushBuffered();}catch(RuleViolation){}catch(OperationCanceledException){}finally{events.Release();}
  if(capped&&error.Length==0)answer.Append(answer.Length>0?"\n\n":"").Append(RoundCapNote(policy));
  if(!awaitingApproval&&!silent&&!capped&&replyText.HasSuggestionMetadata)
   presentation=new(presentation?.Title??"",replyText.Suggestions);
  var terminal=new AgentProgressEvent(key,Interlocked.Increment(ref sequence),modelRound,error.Length==0?"completed":"failed","",error.Length==0?"已完成":error,error.Length==0?(silent?"silent":"completed"):"failed");
  // A group whose membership or grants changed mid-run must fail durably and still surface to the
  // caller: rolling the rejection back would leave the turn running forever in the UI.
  var rejected=(RuleViolation?)null;
  var finished=await RetryConflict(()=>run.Write(async(db,a)=>{
   var c=await Access(db,a,conversation);var t=await db.AgentTurnAsync(a,conversation,key);
   if(t is null)throw new RuleViolation("回合不存在或不可访问。");
   if(t.Deadline<=DateTime.UtcNow){await db.RecoverAgentTurnsAsync(a,conversation);return false;}
   if(c.Kind=="private"&&t.State!="running")return false;
   if(c.Kind=="group")try{await Running(db,a,conversation,key);}catch(RuleViolation ex){rejected=ex;}
   else if(error.Length==0)try{await Running(db,a,conversation,key);}catch(RuleViolation ex){conflictTransient=ex.Code=="data_conflict";error=conflictTransient?(answer.Length>0?"这次遇到并发写入，本轮未完成；已完成部分已保留，可以继续让我处理。":"这次遇到并发写入，本轮未完成；可以继续让我处理。"):ex.Message;}
   if(rejected is {} violation)error=violation.Message;
   // 瞬时续租或内部写入冲突不丢弃已完成内容；会话、权限或回合结束类失败仍按原文清空。
   var keepPartial=error.Length>0&&(lease.Transient||conflictTransient);
   if(keepPartial&&answer.Length>0&&!partialNoted){answer.Append("\n\n本轮中断，以上为已完成部分；未完成的操作可以继续让我处理。");partialNoted=true;}
   if(error.Length>0&&!keepPartial){answer.Clear();terminal=terminal with{Kind="failed",Text=error,Status="failed"};foreach(var proposal in (await db.AgentProposalsAsync(a,conversation)).Where(p=>p.TurnId==key&&p.State=="pending"))await db.ChangeAgentProposalAsync(a,proposal.Id,"superseded");}
   else if(error.Length>0)terminal=terminal with{Kind="failed",Text=error,Status="failed"};
   await db.FinishAgentTurnAsync(a,key,error.Length==0?"ready":"failed",keepPartial||error.Length==0?answer.ToString():"",error);await db.AppendAgentEventAsync(a,terminal);
   if(error.Length==0&&context.ConfirmedOperation is null&&PersonalMemoryChat(c)&&current is not ITransactionalCurrentUser {IsAutomation:true})await db.ObserveCollaborationProfileTurnAsync(a,key);return true;
  }));
  if(finished&&progress is not null)await progress(terminal);
  if(finished&&error.Length==0&&presentation is not null)await SaveReplyExtras(conversation,key,sequence+1,presentation,progress);
  if(rejected is {} rejectedRun)throw new RuleViolation(rejectedRun.Message,rejectedRun.Code);
 }
 internal static string GroupRequest(IReadOnlyList<AgentTurn> history,IReadOnlyList<Guid> ids)=>JsonSerializer.Serialize(new{kind="group_attention",messageIds=ids,messages=history.Where(t=>ids.Contains(t.Id)).Select(t=>new{t.Id,t.AuthorId,t.AuthorName,t.CreatedAt,content=t.Input,attachments=t.Attachments,mentions=ConversationTurnMetadata.Mentions(t)})},ContextJson);
 // Budget is a fact the model weighs, not an instruction to hurry. The round number is the
 // framework's own iteration count, surfaced per request at the transport boundary. Nothing here
 // tells the model what to do; "工具已收回" is a capability statement, true because the framework
 // withdraws Tools on the request after MaximumIterationsPerRequest. The boundary sentences are
 // mechanism facts too: which round can still call tools, and that the turn ends at the cap.
 internal static IReadOnlyList<ChatMessage> RoundBudget(AgentRuntimePolicy policy,int round)
 {
  var remaining=policy.MaximumRounds-round;
  return [new(ChatRole.System,round>policy.MaximumRounds
   ? "[本轮工具轮次] 第"+round+"轮，上限"+policy.MaximumRounds+"轮；工具已收回，只能依据已有结果作答。"
   : "[本轮工具轮次] 第"+round+"轮，上限"+policy.MaximumRounds+"轮；工具可用。"+(remaining==0
    ? " 本轮是最后一个可调用工具的轮次，下一轮工具收回。"
    : remaining<=5?" 剩余 "+remaining+" 轮；到达上限时本轮结束，已准备但未确认的提案不会自动提交。":""))];
 }
 internal static string RoundCapNote(AgentRuntimePolicy policy)=>"这轮到了处理上限（"+policy.MaximumRounds+" 轮），任务还没完；已保存的结果和待确认提案都在，继续发消息就能接着做。";
 // 收尾事务只做状态与记录更新；遇到行锁冲突时整段重放是安全的，不能把已完成的一轮丢在未收尾状态。
 internal static Task<T> RetryConflict<T>(Func<Task<T>> action)=>BusinessExecutor.RetryConflict(action,"agent-turn");
 // A pending composite plan must keep its child definitions across context compaction; otherwise the
 // model reloads them by name and loses the plan while retrying.
 static IReadOnlyDictionary<string,AITool> PendingOperationFunctions(IReadOnlyList<AgentProposal> proposals,IReadOnlyDictionary<string,AITool> functions)
 {
  var pending=proposals.Where(p=>p.State=="pending"&&p.Kind=="operations").ToArray();
  if(pending.Length==0)return new Dictionary<string,AITool>();
  var names=new HashSet<string>(StringComparer.Ordinal){"prepare_operations","commit_proposal"};
  foreach(var p in pending){
   try{var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson);if(plan is not null)foreach(var step in plan.Steps)names.Add(CurrentToolName(step.Tool));}catch(JsonException){}
  }
  return names.Where(functions.ContainsKey).ToDictionary(n=>n,n=>functions[n],StringComparer.Ordinal);
 }
}
// Thrown at the transport boundary when the turn-level budget is spent. It is deliberately not a
// RuleViolation: reaching the cap must not fail the turn or discard the draft the user already has.
internal sealed class AgentRoundCappedException:Exception;

internal sealed class AgentToolConcurrency(int maximum):IDisposable
{
 readonly SemaphoreSlim slots=new(maximum),writers=new(1);
 public async Task<IDisposable> EnterAsync(bool read,CancellationToken token){var count=read?1:maximum;var acquired=0;var writer=false;try{if(!read){await writers.WaitAsync(token);writer=true;}for(;acquired<count;acquired++)await slots.WaitAsync(token);return new Release(()=>{slots.Release(count);if(!read)writers.Release();});}catch{if(acquired>0)slots.Release(acquired);if(writer)writers.Release();throw;}}
 sealed class Release(Action release):IDisposable{public void Dispose()=>release();}
 public void Dispose(){slots.Dispose();writers.Dispose();}
}
