using System.Text.Json;
using Microsoft.Extensions.Logging;
using System.Text.Json.Serialization;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService(ICurrentUser current,IUnitOfWork database,IAgentModel model,IKnowledgeEmbedding? embedding=null,ConversationDocumentService? documents=null,IDocumentPageUnderstanding? pageUnderstanding=null,DocumentPrintService? printing=null,IAgentTokenCounter? tokenCounter=null,TemplateService? templates=null,IAgentChatClientFactory? chatClients=null,AgentArtifactService? artifacts=null,TemplateTrialService? templateTrials=null,SystemOperationsService? operations=null,AgentToolCatalog? toolCatalog=null,ILogger<AgentService>? logger=null,IPdfEditor? pdfEditor=null,IWordEditor? wordEditor=null,IExcelEditor? excelEditor=null,IImageOptimizer? images=null)
{
 readonly SemaphoreSlim approvalGate=new(1,1);
 readonly AgentToolCatalog toolSearch=toolCatalog??new(embedding);
 readonly BusinessExecutor run=new(current,database);
 readonly IDocumentPageUnderstanding pageReader=pageUnderstanding??new DocumentPageUnderstandingService(model);
 static readonly JsonSerializerOptions Json=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,NumberHandling=JsonNumberHandling.AllowReadingFromString};
 static string Hash(object value)=>AgentJson.Hash(value);
 static string Stamp(Actor a)=>Hash(a.Grants.OrderBy(x=>x.Permission).ThenBy(x=>x.Scope).Distinct().ToArray());
 static void RequireSession(Actor a){if(!a.Active)throw SessionErrors.Revoked();}
 // Model spend is charged per user; one account's loop must not consume everybody else's budget.
 // The limit lives on the account, so an admin can raise or reset it without touching roles or other users; 0 is unlimited.
 internal static async Task RequireModelBudgetAsync(IWorkspace db,Actor actor)
 {
  var quota=await db.ModelQuotaAsync(actor,BusinessDate.DayStartUtc);
  if(quota.Budget!=ModelQuotaDefaults.Unlimited&&quota.Used>=quota.Budget)
   throw new RuleViolation($"今天的小易模型额度已用完（上限 {quota.Budget:N0} tokens，已用 {quota.Used:N0}，按北京时间 0 点重置）。需要继续使用时，请管理员在「用户与权限」里重置当日额度或调整上限。","daily_token_budget");
 }
 static async Task<AgentConversation> Access(IWorkspace db,Actor a,Guid id)
 {
  RequireSession(a);var c=await db.AgentConversationAsync(a,id)??throw new RuleViolation("会话不存在、已解散，或当前账号无权访问。");
  return c;
 }
 public Task<IReadOnlyList<AgentConversation>> ListAsync(bool archived=false,int limit=100,bool personalOnly=false,Guid? templateId=null)=>run.AgentQuery(async(db,a)=>{RequireSession(a);return await db.AgentConversationsAsync(a,archived,limit,personalOnly,templateId);});
 public Task<AgentConversationPage> ListPageAsync(bool archived=false,AgentConversationCursor? before=null,AgentConversationCursor? through=null)=>run.AgentQuery(async(db,a)=>{RequireSession(a);return await db.AgentConversationsPageAsync(a,archived,before,through);});
 public Task<Guid> CreateAsync(Guid? templateId=null,string? title=null,bool temporary=false)=>run.Write(async(db,a)=>{RequireSession(a);var id=Guid.NewGuid();await db.CreateAgentConversationAsync(a,id,Stamp(a),templateId,title??(temporary?"临时会话":"独立对话"),temporary:temporary);return id;});
 public Task<AgentConversationView> GetAsync(Guid id,AgentTurnWindow? window=null,bool recoverExpired=true)=>RefreshAsync(id,null,window,recoverExpired);
 // A send acknowledgement can be lost after commit. Check the original identity before retrying.
 public async Task<bool> MessageSavedAsync(Guid conversation,Guid key)=>await OwnMessageAsync(conversation,key) is not null;
 public Task<AgentTurn?> OwnMessageAsync(Guid conversation,Guid key)=>run.AgentRead(async(db,a)=>{
  await Access(db,a,conversation);var turn=await db.AgentTurnAsync(a,conversation,key);return turn?.AuthorId==a.Id?turn:null;
 });
 // A previous view is reusable only by this service instance, for this viewer and window.
 // Read the database revision BEFORE loading: a concurrent commit must invalidate the next poll.
 readonly System.Runtime.CompilerServices.ConditionalWeakTable<AgentConversationView,ViewRead> viewReads=new();
 sealed record ViewRead(string Revision,AgentTurnWindow? Window,DateTime Until);
 sealed class ViewNeedsWriteException:Exception;
 public async Task<AgentConversationView> RefreshAsync(Guid id,AgentConversationView? previous,AgentTurnWindow? window=null,bool recoverExpired=true)
 {
  async Task<AgentConversationView> Load(IWorkspace db,Actor a,bool allowChanges)
  {
   var revision=await db.AgentReadRevisionAsync();var c=await Access(db,a,id);
   var viewerRevision=Hash(new{revision,Actor=a});
   if(previous?.Conversation.Id==id&&viewReads.TryGetValue(previous,out var read)&&read.Revision==viewerRevision&&read.Window==window&&DateTime.UtcNow<read.Until)return previous;
   var page=window is null?new AgentTurnPage(await db.AgentTurnsAsync(a,id),false):await db.AgentTurnsPageAsync(a,id,window);
   // 本进程仍有存活运行时，视图不抢先把租约判死；由心跳补续或自行收尾。
   if(recoverExpired&&page.Turns.Any(t=>t.State=="running"&&t.Deadline<=DateTime.UtcNow)){if(!allowChanges)throw new ViewNeedsWriteException();await db.RecoverAgentTurnsAsync(a,id);page=window is null?new AgentTurnPage(await db.AgentTurnsAsync(a,id),false):await db.AgentTurnsPageAsync(a,id,window);}
   var proposals=await db.AgentProposalsAsync(a,id,page.Turns.Select(t=>t.Id).ToArray());
   var result=(await AuthorizedView(db,a,c,page.Turns,proposals,revision,allowChanges,window?.DeferHistory==true)) with{HasEarlier=page.HasEarlier,EventAccessRevision=viewerRevision};
   // Time-based expiry and external file changes still get a bounded fallback refresh.
   var until=page.Turns.Where(t=>t.State=="running").Select(t=>t.Deadline).Concat(proposals.Where(p=>p.State=="pending"&&p.ExpiresAt>DateTime.UtcNow).Select(p=>p.ExpiresAt)).Append(DateTime.UtcNow.AddSeconds(15)).Min();
   viewReads.Add(result,new(viewerRevision,window,until));return result;
  }
  // 不需要回收过期回合的轮询走只读事务：视图本身不写，别和运行中的小易抢写锁。
  try{return await run.AgentQuery((db,a)=>Load(db,a,false));}
  catch(ViewNeedsWriteException){return await run.AgentWrite((db,a)=>Load(db,a,true));}
 }
 static async Task<AgentTurn> Running(IWorkspace db,Actor a,Guid conversation,Guid turn)
 {
  var c=await Access(db,a,conversation);var t=await db.AgentTurnAsync(a,conversation,turn);
  if(t is null||t.State!="running"||t.Deadline<=DateTime.UtcNow)throw new RuleViolation("回合已结束或超时，请刷新。");
  var audience=await Audience(db,a,c);
  if(c.Kind=="group"&&(t.AuthorId!=a.Id||t.ContextRevision!=c.ContextRevision||t.AudienceStamp!=AudienceStamp(audience)))throw new RuleViolation("群聊成员或授权已变化，请重新请求小易。");
  var guard=JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!;foreach(var viewer in audience)await CheckGuard(db,viewer,guard);return t;
 }
 public Task SendAsync(Guid conversation,Guid key,string input,CancellationToken token=default,Guid? executorUserId=null,Func<AgentProgressEvent,Task>? progress=null,IReadOnlyList<ConversationUpload>? uploads=null,AgentRunInput? liveInput=null)
  =>RunTurnAsync(conversation,key,MessageInput(input,uploads??[]),token,executorUserId,progress,uploads:uploads,liveInput:liveInput);
 public Task ReplyToGroupAsync(Guid conversation,Guid key,IReadOnlyList<Guid> messages,Guid executor,CancellationToken token=default,Func<AgentProgressEvent,Task>? progress=null,AgentRunInput? liveInput=null)
  =>RunTurnAsync(conversation,key,"",token,executor,progress,groupMessages:messages,liveInput:liveInput);
 async Task RunTurnAsync(Guid conversation,Guid key,string input,CancellationToken token=default,Guid? executorUserId=null,Func<AgentProgressEvent,Task>? progress=null,Guid? continuationProposalId=null,IReadOnlyList<ConversationUpload>? uploads=null,string? approvalHash=null,bool approvalAccepted=true,IReadOnlyList<Guid>? groupMessages=null,AgentRunInput? liveInput=null,Guid? recheckProposalId=null,AgentOperationsPrecheck? recheckPrecheck=null)
 {
  uploads??=[];if(key==Guid.Empty)throw new RuleViolation("缺少消息提交标识。");
  var start=await run.Write(async(db,a)=>
  {
   var c=await Access(db,a,conversation);RequireOpen(c);await db.RecoverAgentTurnsAsync(a,conversation);var turns=await db.AgentTurnsAsync(a,conversation);var old=turns.SingleOrDefault(t=>t.Id==key);
   if(old is not null){await CheckMessageFiles(db,a,conversation,key,uploads);if(groupMessages is not null&&!ConversationTurnMetadata.GroupMessageIds(old).SequenceEqual(groupMessages)||old.ContinuationProposalId!=continuationProposalId||continuationProposalId is null&&old.Input!=input||c.Kind=="group"&&(old.AuthorId!=a.Id||old.ExecutorUserId!=(executorUserId??a.Id)||!old.InvokeAgent))throw new RuleViolation("同一消息标识不能替换内容。");return(Connection:(ModelConnection?)null,Policy:(AgentRuntimePolicy?)null,Tools:(IReadOnlyList<AgentTool>)[],Context:(AgentModelContext?)null,ReplyLanguage:"zh-CN");}
   AgentProposal? resumed=null,rechecking=null;
   var groupReply=groupMessages is not null;var mentioned=false;var manualOnly=current is ITransactionalCurrentUser {ManualConfirmationOnly:true};var requestConfirmationMode=manualOnly?"manual":c.ConfirmationMode;
   if(groupReply){if(c.Kind!="group"||groupMessages!.Count is <1 or >100)throw new RuleViolation("群聊消息无效。");var members=(await db.ConversationMembersAsync(a,conversation)).Where(m=>m.Active).Select(m=>m.Id).ToHashSet();var sources=turns.Where(t=>groupMessages.Contains(t.Id)&&!t.InvokeAgent&&t.AuthorId is Guid author&&members.Contains(author)).ToArray();if(sources.Length!=groupMessages.Count||sources.SingleOrDefault(t=>t.Id==groupMessages[0])?.AuthorId!=a.Id)throw new RuleViolation("群聊消息已不可访问。");mentioned=sources.Any(t=>ConversationTurnMetadata.Mentions(t).Contains(ConversationMention.Xiaoyi));
    // 排队中的旧消息不因后续切换而获得自动授权；混合批次沿用人工确认。
    if(!sources.All(AutomaticConfirmation))requestConfirmationMode="manual";}
   if(continuationProposalId.HasValue){
    resumed=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==continuationProposalId&&p.State=="pending")??throw new RuleViolation("审批提案已失效或已处理。");
    await ValidateProposalAudience(db,a,c,resumed);
    if(turns.Single(t=>t.Id==resumed.TurnId).State!="ready")throw new RuleViolation("本轮尚未完成或已中断，不能保存提案。");
    if(resumed.Hash!=approvalHash)throw new RuleViolation("提案内容已修订，请刷新并核对最新确认卡。","proposal_conflict");
    if(resumed.ExpiresAt<=DateTime.UtcNow)throw new RuleViolation("确认卡已过期，请重新核对提案。","proposal_conflict");
    if(!resumed.ApprovalReady)throw new RuleViolation("该提案尚未请求确认，请让小易继续处理。");
   }
   if(recheckProposalId is Guid recheckId){
    var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==recheckId&&p.State=="pending")??throw new RuleViolation("提案已处理，不能重新核对。");
    if(c.Kind=="group"&&p.RequestedBy!=a.Id&&p.ExecutorUserId!=a.Id)throw new RuleViolation("请由提出人或原准备人重新核对提案。");
    await ValidateProposalAudience(db,a,c,p);if(p.Hash!=approvalHash)throw new RuleViolation("提案已变化，请刷新后重新核对。");
    executorUserId=p.ExecutorUserId;rechecking=p;
    input="重新核对这份提案，准备好后由我确认。";
   }
   if(turns.Any(t=>t.State=="running"))throw new RuleViolation("小易正在处理上一条消息，请完成或停止后再发送。","agent_busy");
   await RequireModelBudgetAsync(db,a);
   var version=await db.ActiveModelVersionAsync(a.CompanyId)??throw new RuleViolation("请管理员先配置、测试并启用模型。");var connection=(await db.ModelConnectionAsync(a.CompanyId,version))!;
   if(!connection.Tools)throw new RuleViolation("小易当前配置暂不可用，请联系管理员检查模型设置。");var policy=await db.AgentPolicyAsync(a.CompanyId);var replyLanguage=(await db.InterfaceLanguageAsync(a)).EffectiveLanguage;var policySnapshot=JsonSerializer.SerializeToNode(policy)!;policySnapshot["replyLanguage"]=replyLanguage;policySnapshot["responseProtocol"]="maf-v1";
   policySnapshot["executionOrigin"]=current is ITransactionalCurrentUser {IsAutomation:true}?"scheduled":"manual";policySnapshot["approvalProtocol"]="maf-rules-v1";policySnapshot["maximumParallelCalls"]=MaximumParallelCalls;policySnapshot["confirmationMode"]=resumed is null&&recheckProposalId is null&&(c.Kind!="group"||executorUserId is null||executorUserId==a.Id)?requestConfirmationMode:"manual";
   if(groupReply){policySnapshot["groupReply"]=mentioned?"mentioned":"automatic";policySnapshot["groupMessageIds"]=JsonSerializer.SerializeToNode(groupMessages);}
   policySnapshot["executionBudget"]="maf-iterations";policySnapshot["leaseSeconds"]=AgentTurnLease.Seconds;
   var audience=await Audience(db,a,c);var executor=c.Kind=="group"?audience.SingleOrDefault(v=>v.Id==(executorUserId??a.Id))??throw new RuleViolation("提案准备人须为当前启用成员。"):a;
   var guard=new AgentGuard();var context=await AuthorizedHistory(db,a,c,audience,turns);
   if(groupReply&&groupMessages!.Any(id=>!context.Any(t=>t.Id==id)))throw new RuleViolation("群聊消息已不在共同可见范围，请重新发送。");
   foreach(var t in context)MergeGuard(guard,JsonSerializer.Deserialize<AgentGuard>(t.GuardJson)!);await db.UpdateAgentGuardAsync(a,conversation,guard);
   var attached=await CommitMessageAttachmentsAsync(db,a,conversation,uploads,token);
   var sharedFiles=await SharedFilePage(db,a,c,audience,size:100);guard.Files.UnionWith(sharedFiles.Items.Select(f=>f.Id));await db.UpdateAgentGuardAsync(a,conversation,guard);
   var history=context.Where(t=>t.Id!=key&&t.State!="running"&&!ConversationTurnMetadata.IsSilentGroupReply(t)).ToArray();
   var historyIds=history.Select(t=>t.Id).ToHashSet();
   var historyProposals=(await db.AgentProposalsAsync(a,conversation)).Where(p=>historyIds.Contains(p.TurnId)).ToArray();
   var missingNotices=Array.Empty<PendingConfirmationNotice>();
   if(manualOnly&&current is ITransactionalCurrentUser {ConfirmationTarget:null}){
    var candidates=ConfirmationCandidates(historyProposals,history);
    missingNotices=historyProposals.Where(p=>candidates.ContainsKey(p.Id)).Select(p=>new PendingConfirmationNotice(p.TurnId,p.Id,p.Hash)).ToArray();
    if(missingNotices.Length>0)policySnapshot["pendingConfirmationNotices"]=JsonSerializer.SerializeToNode(missingNotices);
   }
   var interactive=current is not ITransactionalCurrentUser {IsAutomation:true}&&!c.TemporaryChat&&c.Origin!="scheduled"&&c.TemplateId is null;
   var profile=interactive&&PersonalMemoryChat(c)?await db.CollaborationProfileAsync(a):null;
   var company=interactive&&audience.All(v=>!v.IsCustomer);
   if(profile is not null)policySnapshot["memoryGeneration"]=profile.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
   await db.StartAgentTurnAsync(a,new(){Id=key,ConversationId=conversation,Input=input,ModelVersionId=version,PolicyJson=policySnapshot.ToJsonString(),AuthorId=a.Id,ExecutorUserId=executor.Id,Sequence=c.Kind=="group"?await db.NextConversationSequenceAsync(a,conversation):0,ContextRevision=c.ContextRevision,AudienceStamp=c.Kind=="group"?AudienceStamp(audience):"",GuardJson=JsonSerializer.Serialize(guard),ContinuationProposalId=continuationProposalId},AgentTurnLease.Seconds);
   await db.AddTurnFilesAsync(a,conversation,key,attached);
   var messageFiles=await db.ConversationTurnFilesAsync(a,conversation,[key]);
   var historyFiles=(await db.ConversationTurnFilesAsync(a,conversation,historyIds.ToArray())).ToLookup(f=>f.TurnId);
   foreach(var h in history)h.Attachments=historyFiles[h.Id].ToArray();
   var confirmationMessages=ConfirmationMessages(a,key,input,groupReply?groupMessages:null,history,historyProposals,resumed is not null||rechecking is not null);
   var memory=await MemoryContext(db,a,profile,company,input,history,guard);
   if(guard.InternalMemory)await db.UpdateAgentGuardAsync(a,conversation,guard);
   var evidenceTurns=AgentContinuationContext.SelectSourceTurns(history,historyProposals,resumed??rechecking);
   var previousProgress=await AgentContinuationContext.LoadEvidenceAsync(db,a,evidenceTurns);
   var snapshot=new AgentModelContext(c.Kind,a.Id,a.Name,executor.Id,executor.Name,DateTime.UtcNow,history,historyProposals,replyLanguage,profile is {Enabled:true,MemoryEnabled:true,Summary.Length:>0}?profile.ProfileJson:"",sharedFiles.Items,resumed,messageFiles,PreviousProgress:previousProgress,TurnId:key,ConfirmationMode:policySnapshot["confirmationMode"]!.GetValue<string>(),LegacyApproval:resumed is not null&&!TurnPolicyIs(turns.Single(t=>t.Id==resumed.TurnId),"approvalProtocol","maf-rules-v1"),GroupReply:groupReply,AllowSilence:groupReply&&!mentioned,GroupMessageIds:groupMessages,RecheckOperation:rechecking,RecheckPrecheck:recheckPrecheck,ConfirmationMessages:confirmationMessages,FilesNextBeforeSequence:sharedFiles.NextBeforeSequence,ConfirmationNoticeMissing:missingNotices.Length>0,Memory:memory);
   var tools=c.Kind=="group"?GroupTools(a,executor,audience,policy.EnableStateActions,policy.EnableArtifacts):CachedTools(a,stateActions:policy.EnableStateActions,artifacts:policy.EnableArtifacts,templateOnly:c.TemplateId is not null);
   tools=tools.Where(t=>t.Name=="search_company_memory"?company:!PersonalTool(t.Name)||(PastTool(t.Name)?profile?.RecallHistory==true:profile?.MemoryEnabled==true)).ToArray();
   if(current is ITransactionalCurrentUser {IsAutomation:true})tools=tools.Where(t=>!IsScheduleTool(t.Name)).ToArray();if(connection.Images&&documents?.CanRender==true)tools=tools.Append(PageImageTool).ToArray();
   return(Connection:(ModelConnection?)connection,Policy:(AgentRuntimePolicy?)policy,Tools:WithWebTools(groupReply&&!mentioned?tools.Append(SkipGroupReplyTool).ToArray():tools,connection),Context:(AgentModelContext?)snapshot,ReplyLanguage:replyLanguage);
  });
  if(start.Connection is null||start.Policy is null)return;
  try{await RunFrameworkAsync(conversation,key,input,start.Connection,start.Policy,start.Tools,start.Context!,token,progress,approvalAccepted,liveInput);}
  catch(Exception ex)when(ex is not OutOfMemoryException){
   // The start already committed. A failed final write must not keep this conversation busy.
   var error=ex is RuleViolation violation&&SessionErrors.Is(violation)?SessionErrors.Message(violation.Code):
    ex is OperationCanceledException&&token.IsCancellationRequested?"这轮已取消，之前的记录还在。":"这轮没完成，可以重试。";
   try{await database.RunBusinessAsync(async db=>{await db.FailOwnedAgentTurnAsync(start.Context!.UserId,conversation,key,error);return true;});}
   catch(Exception failure)when(failure is not OutOfMemoryException){logger?.LogWarning("Agent turn cleanup failed for turn {Turn}: {Type}",key,failure.GetType().Name);}
   throw;
  }
 }

 public async Task CancelProposalAsync(Guid conversation,Guid id,CancellationToken token=default,Func<AgentProgressEvent,Task>? progress=null,AgentRunInput? liveInput=null)
 {
  await run.Write(async(db,a)=>{
   var c=await Access(db,a,conversation);RequireOpen(c);var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==id)??throw new RuleViolation("提案不存在。");
   await ValidateProposalAudience(db,a,c,p);
   if(p.State!="pending")throw new RuleViolation("提案已处理。");
   if((await db.AgentTurnsAsync(a,conversation)).Any(t=>t.State=="running"))throw new RuleViolation("请先停止当前处理再取消提案。");
   // 取消是撤回这份草稿，不是把“审批被拒”交给模型继续改稿；新提案只由用户下一条消息发起。
   await db.ChangeAgentProposalAsync(a,id,"cancelled");await db.SaveAgentFrameworkStateAsync(a,conversation,"","");return true;
  });
 }
 // 重新核对是一条新的准备请求，始终保持人工确认，不恢复过期授权。
 public Task RecheckProposalAsync(Guid conversation,Guid id,string expectedHash,CancellationToken token=default,Func<AgentProgressEvent,Task>? progress=null,AgentRunInput? liveInput=null)
  =>RunTurnAsync(conversation,Guid.NewGuid(),"",token,progress:progress,approvalHash:expectedHash,liveInput:liveInput,recheckProposalId:id);
 // 组合提案的同卡重核：先做只读预检，有冲突才把冲突步骤交给模型重读并替换原卡；预检通过时不发起模型回合。
 public async Task<AgentOperationsPrecheck> RecheckOperationsAsync(Guid conversation,Guid id,string expectedHash,CancellationToken token=default,Func<AgentProgressEvent,Task>? progress=null,AgentRunInput? liveInput=null)
 {
  var precheck=await PrecheckOperationsAsync(conversation,id,expectedHash,token);
  if(precheck.Ready||precheck.Code=="proposal_conflict")return precheck;
  await RunTurnAsync(conversation,Guid.NewGuid(),"",token,progress:progress,approvalHash:expectedHash,liveInput:liveInput,recheckProposalId:id,recheckPrecheck:precheck);
  return precheck;
 }
 public async Task<Guid> ConfirmAsync(Guid conversation,Guid id,string expectedHash)
 {
  string? failure=null;
  await RespondToProposalAsync(conversation,id,expectedHash,true,progress:e=>{
   if(e is {Kind:"tool_completed",Tool:"commit_proposal",Summary:{} summary}&&e.Status!="completed")
    failure??=string.Format(System.Globalization.CultureInfo.InvariantCulture,summary.Key,summary.Values);
   if(e.Kind=="failed")failure??=e.Text;
   return Task.CompletedTask;
  });
  return await run.AgentRead(async(db,a)=>(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==id)?.ResultId??throw new RuleViolation(failure??"提案未保存，请让小易重新核对提案。"));
 }
 public async Task RespondToProposalAsync(Guid conversation,Guid proposal,string expectedHash,bool approved,CancellationToken token=default,Func<AgentProgressEvent,Task>? progress=null,AgentRunInput? liveInput=null)
 {
  await approvalGate.WaitAsync(token);try{
  // Use a fresh turn identity; failed transport can be retried without replaying an already committed write.
  var check=await run.Write(async(db,a)=>{
   var c=await Access(db,a,conversation);var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==proposal)??throw new RuleViolation("提案不存在。");await ValidateProposalAudience(db,a,c,p);if(p.Hash!=expectedHash)throw new RuleViolation("提案内容已修订，请刷新并核对最新确认卡。","proposal_conflict");
   if(p.State=="pending"&&p.ExpiresAt<=DateTime.UtcNow)throw new RuleViolation("确认卡已过期，请重新核对提案。","proposal_conflict");
   if(p.State=="pending"&&p.ApprovalReady&&BoundApproval(await db.AgentApprovalAsync(a,conversation,p.Id),p) is null)throw new RuleViolation(InvalidApprovalMessage,"proposal_conflict");
   // 换一位群成员确认时先复用回滚预演校验本人权限，拒绝不消耗其他成员的确认卡。
   if(approved){
    try{await ValidateConfirmationExecutorAsync(db,a,c,p);}
    catch(RuleViolation ex)when(ex.Code is "version_conflict" or "proposal_source_conflict" or "operation_conflict"){
     // 预演写入已回滚。仅永久性来源冲突淘汰原卡，先提交状态再报告错误。
     if(await CanConfirmProposalAsync(db,a,p)&&!(await db.AgentTurnsAsync(a,conversation)).Any(t=>t.State=="running"))
      await db.ChangeAgentProposalAsync(a,p.Id,"superseded");
     return (Confirmed:false,Conflict:(RuleViolation?)ex);
    }
   }
   return (Confirmed:p.State=="confirmed",Conflict:(RuleViolation?)null);
  });
  if(check.Conflict is {} conflict)throw conflict;
  if(check.Confirmed)return;
  await RunTurnAsync(conversation,Guid.NewGuid(),"",token,progress:progress,continuationProposalId:proposal,approvalHash:expectedHash,approvalAccepted:approved,liveInput:liveInput);
  }finally{approvalGate.Release();}
 }
 static Task<Guid> SaveProposalWithin(IWorkspace db,Actor a,AgentProposal p,bool record=true)=>Handler(p).Save(db,a,p,record);
 static async Task<Guid> SaveCommercialCreation(IWorkspace db,Actor a,AgentProposal p,bool record=true)
 {
  CommercialDraft draft=CommercialProposalDraft(p);
  var preview=await SalesService.PrepareAgentDraftAsync(db,a,p.Kind,draft);
  if(Hash(new{p.Kind,Payload=p.PayloadJson,Preview=JsonSerializer.Serialize(preview)})!=p.Hash){if(record)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return Guid.Empty;}
  var saved=await SalesService.SaveCommercialWithinAsync(db,a,draft,p.Id);
  var document=p.Kind=="quotation"?(await db.QuoteAsync(a.CompanyId,saved))!:(await db.OrderAsync(a.CompanyId,saved))!;
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",saved,document.Number);return saved;
 }

}
