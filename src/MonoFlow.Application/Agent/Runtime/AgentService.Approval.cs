using System.Text.Json;
using Microsoft.Extensions.AI;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 sealed record MessageApproval(Guid MessageId,string Text,string Hash);
 sealed record ConfirmationMessage(Guid MessageId,string Text,IReadOnlyDictionary<Guid,string> Proposals);
 // 固定消息发出时已展示的提案版本；语义由模型判断，服务端不匹配确认关键词。
 static Dictionary<Guid,string> ConfirmationCandidates(IReadOnlyList<AgentProposal> proposals,IReadOnlyList<AgentTurn> turns)
  =>proposals.Where(p=>p.HasConfirmationCard()&&turns.Any(t=>t.Id==p.TurnId&&t.State=="ready")).ToDictionary(p=>p.Id,p=>p.Hash);
 IReadOnlyList<ConfirmationMessage> ConfirmationMessages(Actor actor,Guid messageId,string text,IReadOnlyList<Guid>? groupMessages,
  IReadOnlyList<AgentTurn> history,IReadOnlyList<AgentProposal> proposals,bool resumed)
 {
  if(resumed||current is ITransactionalCurrentUser {IsAutomation:true})return [];
  if(current is ITransactionalCurrentUser {ManualConfirmationOnly:true} external)
  {
   if(groupMessages is not null||external.ConfirmationTarget is not {} target)return [];
   var eligible=ConfirmationCandidates(proposals,history);
   return eligible.TryGetValue(target.ProposalId,out var hash)&&hash==target.ExpectedHash
    ?[new(messageId,text,new Dictionary<Guid,string>{{target.ProposalId,hash}})]:[];
  }
  if(groupMessages is null)return [new(messageId,text,ConfirmationCandidates(proposals,history))];
  return history.Where(t=>groupMessages.Contains(t.Id)&&t.AuthorId==actor.Id)
   .Select(t=>new ConfirmationMessage(t.Id,t.Input,MessageCandidates(t).Where(pair=>proposals.Any(p=>p.Id==pair.Key&&p.Hash==pair.Value)).ToDictionary(pair=>pair.Key,pair=>pair.Value))).ToArray();
 }
 static IReadOnlyDictionary<Guid,string> MessageCandidates(AgentTurn message)
 {
  using var json=JsonDocument.Parse(message.PolicyJson);
  return json.RootElement.TryGetProperty("confirmationCandidates",out var candidates)?candidates.Deserialize<Dictionary<Guid,string>>()??[]:new Dictionary<Guid,string>();
 }
 static MessageApproval? ReadMessageApproval(JsonElement args,string hash)
 {
  if(!args.TryGetProperty("confirmationMessageId",out var id)||id.ValueKind!=JsonValueKind.String||!id.TryGetGuid(out var message)||!args.TryGetProperty("confirmationText",out var text)||text.ValueKind!=JsonValueKind.String||string.IsNullOrWhiteSpace(text.GetString()))return null;
  return new(message,text.GetString()!,hash);
 }
 // 预览时确认人对具体记录无写权限，或数据库暂时不可用，都不能当成全员共享的版本冲突。
 static bool IsInvalidProposalPreview(RuleViolation error)=>error.Code!="access_denied"&&!BusinessExecutor.IsTransient(error);
 static async Task ValidateConfirmationExecutorAsync(IWorkspace db,Actor a,AgentConversation c,AgentProposal p)
 {
  if(c.Kind!="group"||p.State!="pending"||p.ExecutorUserId==a.Id)return;
  if(!p.HasConfirmationCard())throw new RuleViolation("提案尚未请求确认或已过期，请重新核对。");
  var copy=JsonSerializer.Deserialize<AgentProposal>(JsonSerializer.Serialize(p))!;
  if(await db.PreviewAgentOperationsAsync(a,Guid.Empty,()=>SaveConfirmedProposal(db,a,c,copy))==Guid.Empty)throw new RuleViolation("提案未保存。来源资料或预览内容已变化，请重新核对提案。","version_conflict");
 }
 static async Task<bool> CanApproveMessageAsync(IWorkspace db,Actor a,AgentConversation c,AgentTurn turn,AgentProposal p,MessageApproval approval,AgentModelContext context)
 {
  var message=context.ConfirmationMessages?.SingleOrDefault(m=>m.MessageId==approval.MessageId);
  if(message is null||message.Text!=approval.Text||!message.Proposals.TryGetValue(p.Id,out var expected)||expected!=approval.Hash||p.Hash!=expected||p.TurnId==turn.Id||!p.HasConfirmationCard())return false;
  var source=await db.AgentTurnAsync(a,c.Id,message.MessageId);
  if(source?.AuthorId!=a.Id||source.Input!=message.Text||source.ContextRevision!=c.ContextRevision)return false;
  var origin=await db.AgentTurnAsync(a,c.Id,p.TurnId);
  if(origin?.State!="ready"||BoundApproval(await db.AgentApprovalAsync(a,c.Id,p.Id),p) is null)return false;
  await ValidateProposalAudience(db,a,c,p);
  return true;
 }
 async Task<string?> BindApprovalRequestsAsync(Guid conversation,Guid turn,IReadOnlyList<ToolApprovalRequestContent> approvals,AgentModelContext context,AgentFrameworkState session)
 {
  var result=await run.Write(async(db,a)=>{
   var running=await Running(db,a,conversation,turn);
   var proposals=await db.AgentProposalsAsync(a,conversation);
   var matches=new List<(AgentProposal Proposal,ToolApprovalRequestContent Approval)>();
   static string StateReason(AgentProposal p)=>p.State switch{"confirmed"=>"提案已确认，不能重复请求确认。","cancelled"=>"提案已取消。","superseded"=>"提案已被新版本替换，请重新核对最新提案。",_=>"提案状态不允许确认。"};
   // A batch that contains a confirmation call can surface sibling calls as approvals too. They are
   // ordinary tools, not confirmation requests; reject them through the native protocol instead of
   // failing the turn and discarding progress the user already confirmed.
   var commits=approvals.Where(item=>item.ToolCall is FunctionCallContent call&&call.Name==CommitProposalTool.Name).ToArray();
   if(commits.Length==0)return (Bound:false,Reason:"这些调用不需要逐次确认；请在后续请求中按普通工具单独调用，不要改为提交审批响应。",Proposal:(AgentProposal?)null,ApprovalTool:false);
   foreach(var approval in commits){
    var call=(FunctionCallContent)approval.ToolCall!;
    var args=JsonSerializer.SerializeToElement(call.Arguments);
    if(ApprovalArgumentError(call,args) is {} error)
     return (Bound:false,Reason:error,Proposal:(AgentProposal?)null,ApprovalTool:true);
    var id=args.GetProperty("proposalId").GetGuid();var hash=args.GetProperty("expectedHash");
    var p=proposals.SingleOrDefault(p=>p.Id==id&&(p.TurnId==turn||context.History.Any(t=>t.Id==p.TurnId&&t.State=="ready")));
    var reason=p switch{
     null=>"提案不存在或已不可见。",
     _ when p.State!="pending"=>StateReason(p),
     _ when !p.IsOpenForReview()=>"提案已过期，请重新核对。",
     _ when p.Hash!=hash.GetString()=>"提案内容已修订，请核对最新版本后再请求确认。",
     _ when p.TurnId!=turn&&(args.TryGetProperty("confirmationMessageId",out _)||args.TryGetProperty("confirmationText",out _))=>"本次确认依据未通过校验：须使用 confirmationMessages 中实际确认人的完整消息及消息发出时绑定的提案版本；有修订或歧义请重新核对，不能引用旧授权。",
     _ when p.HasConfirmationCard()=>"这份提案已有有效确认卡。",
     _ when p.TurnId!=turn&&(p.RequestedBy!=a.Id&&p.ExecutorUserId!=a.Id||p.ExecutorUserId!=running.ExecutorUserId)=>"请由原提出人或准备人在其权限范围内发起确认。",
     _ when p.TurnId!=turn&&(commits.Length!=1||proposals.Any(other=>other.TurnId==turn&&other.State is "pending" or "superseded"))=>"本轮已有其他提案或提交目标不唯一；请单独核对要发卡的原提案。",
     _=>null
    };
    if(reason is not null)return (Bound:false,Reason:reason,Proposal:p,ApprovalTool:true);
    matches.Add((p!,approval));
   }
   // Bind the whole batch only after every request matches; never leave a partial confirmation card.
   foreach(var (p,approval) in matches){
    // 兼容旧版本的存储格式。确认依据是卡片绑定的调用，快照不参与授权或重新执行。
    var saved=JsonSerializer.Deserialize<AIContent>(JsonSerializer.Serialize<AIContent>(approval))!;
    if(p.TurnId!=turn)await PrepareProposalRevision(db,a,conversation,turn,p.Hash,p.Id);
    (saved.AdditionalProperties??=new())["monoflow.approvalSession"]=session;
    await db.SaveAgentApprovalAsync(a,p.Id,p.Hash,JsonSerializer.Serialize(saved));
   }
   return (Bound:true,Reason:"",Proposal:(AgentProposal?)null,ApprovalTool:true);
  });
  if(result.Bound)return null;
  var p=result.Proposal;
  var cardUrl=p?.ConfirmationCardUrl();
  var recovery=!result.ApprovalTool?"按对应工具的参数单独调用。"
   :cardUrl is not null?"用 confirmationCardUrl 定位并核对原卡。本次消息明确同意且绑定该版本时，可自然语言确认；内容或版本变化后需重新核对。"
   :p?.IsOpenForReview()==true?"尚未发出可确认的卡；核对拒绝原因。需要发卡时，单独使用原提案 ID、最新哈希和 requireConfirmation=true 请求确认，不附旧消息授权。"
   :p?.State=="confirmed"?"提案已经保存，请核对保存结果。":"当前没有这份提案的有效确认卡；核对目标和最新内容后，再决定是否准备新的确认请求。";
  return await FailureReceipt(conversation,turn,new{status="invalid_arguments",code="proposal_conflict",reason=result.Reason,businessSaved=false,proposalId=p?.Id,proposalHash=p?.Hash,expectedHash=p?.Hash,proposalTurnId=p?.TurnId,proposalState=p?.State,approvalRequested=cardUrl is not null,confirmationCardUrl=cardUrl,expiresInSeconds=p is {State:"pending"}?Math.Max(0,(int)Math.Ceiling((p.ExpiresAt-DateTime.UtcNow).TotalSeconds)):(int?)null,currentTurn=turn,recovery=new ToolRecovery("review_proposal",recovery)});
 }
 // 仅整理已授权历史的模型副本。原卡尚无紧邻回执时，保留文字和同批其他调用。
 // 旧数据可能跨消息才返回审批结果，在结果处补回该调用。新调用复用同一 ID 时先解除旧关联。
 internal static void NormalizeApprovalHistory(List<ChatMessage> history)
 {
  var commits=new Dictionary<string,FunctionCallContent?>(StringComparer.Ordinal);
  for(var i=0;i<history.Count;i++){
   var message=history[i];
   void Remove(AIContent content){
    message.Contents=message.Contents.Where(c=>c!=content).ToList();
    message.AdditionalProperties?.Remove("monoflow.provider");
   }
   foreach(var call in message.Contents.OfType<FunctionCallContent>()){
    if(call.Name!=CommitProposalTool.Name){commits.Remove(call.CallId);continue;}
    commits[call.CallId]=call;
    var paired=false;
    for(var j=i+1;j<history.Count&&history[j].Role==ChatRole.Tool;j++)
     if(history[j].Contents.OfType<FunctionResultContent>().Any(r=>r.CallId==call.CallId)){paired=true;break;}
    if(!paired)Remove(call);
   }
   foreach(var result in message.Contents.OfType<FunctionResultContent>()){
    if(!commits.TryGetValue(result.CallId,out var call))continue;
    if(call is null){Remove(result);continue;}
    // object 读回为 JsonElement。恢复原字符串，避免 Chat 客户端再次把 JSON 编成带引号的字符串。
    if(result.Result is JsonElement {ValueKind:JsonValueKind.String} json)result.Result=json.GetString();
    commits[result.CallId]=null;
    var start=i;
    while(start>0&&history[start-1].Role==ChatRole.Tool)start--;
    if(start>0&&history[start-1].Contents.Contains(call))continue;
    history.Insert(i++,new(ChatRole.Assistant,[call]){MessageId=message.MessageId+"/approval-call"});
   }
   if(message.Contents.Count==0)history.RemoveAt(i--);
  }
 }
 const string InvalidApprovalMessage="确认卡与提案内容不匹配，请让小易重新核对后发卡。";
 // 发卡、自动授权和读取旧卡都使用实际提交的参数约束，错误交回模型修正，不代填或删字段。
 static string? ApprovalArgumentError(FunctionCallContent call,JsonElement args)
 {
  if(string.IsNullOrWhiteSpace(call.CallId)||call.Exception is not null)return "审批调用格式无效，请按工具定义重新提交。";
  try{CheckToolFields(CommitProposalTool.Schema,args);}
  catch(ToolArgumentsException ex){return $"审批参数 {ex.Path} 无效，要求 {ex.Expected}。请核对工具定义后修正。";}
  if(args.ValueKind!=JsonValueKind.Object||!args.TryGetProperty("proposalId",out var id)||id.ValueKind!=JsonValueKind.String||!id.TryGetGuid(out _)||
     !args.TryGetProperty("expectedHash",out var hash)||hash.ValueKind!=JsonValueKind.String)return "审批参数缺少有效的 proposalId 或 expectedHash。";
  return null;
 }
 static ToolApprovalRequestContent? BoundApproval(string? json,AgentProposal proposal)
 {
  if(string.IsNullOrEmpty(json))return null;
  try{
   if(JsonSerializer.Deserialize<AIContent>(json) is not ToolApprovalRequestContent {ToolCall:FunctionCallContent call} approval||
      call.Name!=CommitProposalTool.Name)return null;
   var args=JsonSerializer.SerializeToElement(call.Arguments);
   return ApprovalArgumentError(call,args) is null&&args.GetProperty("proposalId").GetGuid()==proposal.Id&&
    args.GetProperty("expectedHash").GetString()==proposal.Hash?approval:null;
  }catch(JsonException){return null;}
 }
 // The model requests confirmation through tool arguments; MAF owns suspension and continuation.
 internal static bool RequestsConfirmation(JsonElement args)=>args.ValueKind!=JsonValueKind.Object||!args.TryGetProperty("requireConfirmation",out var value)||value.ValueKind!=JsonValueKind.False;
 static void LoadConfirmationCard(AgentProposal proposal,string? json)
 {
  if(BoundApproval(json,proposal)?.ToolCall is not FunctionCallContent call){
   proposal.ConfirmationBlockedReason=InvalidApprovalMessage;
   return;
  }
  var args=JsonSerializer.SerializeToElement(call.Arguments);
  var text=args.TryGetProperty("confirmationReason",out var reason)&&reason.ValueKind==JsonValueKind.String?reason.GetString()??"":"";
  proposal.ConfirmationReason=text[..Math.Min(text.Length,500)];
 }
 internal static bool AutomaticConfirmation(AgentTurn turn)=>TurnPolicyIs(turn,"confirmationMode","automatic");
 public static Guid? ConfirmedProposalByMessage(AgentTurn turn)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty("confirmedProposalId",out var value)&&value.ValueKind==JsonValueKind.String&&value.TryGetGuid(out var id)?id:null;
 }
 static bool TurnPolicyIs(AgentTurn turn,string name,string expected)
 {
  using var json=JsonDocument.Parse(string.IsNullOrEmpty(turn.PolicyJson)?"{}":turn.PolicyJson);
  return json.RootElement.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String&&value.GetString()==expected;
 }
 // Settlement, receipt and invoice changes always need the same explicit review, including inside a batch.
 static bool RequiresFinancialConfirmation(AgentProposal p)=>p.Operation switch{
  "receipt" or "invoice"=>p.Kind is "contract" or "order",
  _ when p.Kind!="contract"=>false,
  "archive_import"=>JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!.Contract.OpeningReceived.HasValue,
  "action"=>JsonSerializer.Deserialize<AgentActionPreview>(p.PreviewJson)!.Action=="archive",
  _=>false
 };
 internal static bool RequiresAdjustmentConfirmation(AgentProposal p)=>p.Kind=="operations"
  ?JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!.Steps.Any(s=>RequiresAdjustmentConfirmation(s.Proposal))
  :RequiresFinancialConfirmation(p)||p is {Kind:"shipment",Operation:"overage_release"}||IsDocumentCorrection(p)||p.Kind=="order"&&p.Operation=="update"&&JsonSerializer.Deserialize<CommercialUpdatePreview>(p.PreviewJson) is {} preview&&preview.AdjustmentReason is not null&&(preview.RelatedContracts?.Count>0||SalesService.HasSkuCorrections(preview));
 static async Task<bool> CanAutoApproveAsync(IWorkspace db,Actor a,AgentConversation c,AgentTurn turn,AgentProposal p,string hash)
 {
  // 群聊也只使用发起人自己的自动授权，不能借用其他成员的准备或确认身份。
  if((c.Kind=="private"&&c.OwnerId!=a.Id)||c.ConfirmationMode!="automatic"||!AutomaticConfirmation(turn)||turn.ContinuationProposalId.HasValue||p.TurnId!=turn.Id||p.RequestedBy!=a.Id||p.ExecutorUserId!=a.Id||p.State!="pending"||p.Hash!=hash||p.ExpiresAt<=DateTime.UtcNow)return false;
  if(RequiresAdjustmentConfirmation(p))return false;
  await ValidateProposalAudience(db,a,c,p);return true;
 }
 static async Task<string> ValidateCommitApprovalAsync(IWorkspace db,Actor a,AgentConversation c,AgentTurn turn,AgentProposal p,string hash,AgentProposal? approved,bool accepted,bool requireConfirmation,IReadOnlyDictionary<Guid,string> automatic,IReadOnlyDictionary<Guid,MessageApproval> messages,AgentModelContext context)
 {
  if(approved is not null&&accepted&&approved.Id==p.Id&&approved.Hash==hash){
   if(p.State=="pending"&&(p.TurnId!=approved.TurnId||BoundApproval(await db.AgentApprovalAsync(a,c.Id,p.Id),p) is null))
    throw new RuleViolation(InvalidApprovalMessage,"proposal_conflict");
   return "manual";
  }
  if(!requireConfirmation&&messages.TryGetValue(p.Id,out var message)&&message.Hash==hash&&(p.State=="confirmed"&&p.ConfirmationSource=="manual"||await CanApproveMessageAsync(db,a,c,turn,p,message,context)))return "manual";
  // Only calls approved by this run's native MAF rule can use automatic authorization.
  if(!requireConfirmation&&automatic.TryGetValue(p.Id,out var bound)&&bound==hash&&
   (p.State=="confirmed"&&p.ConfirmationSource=="automatic"&&p.TurnId==turn.Id||await CanAutoApproveAsync(db,a,c,turn,p,hash)))return "automatic";
  throw new RuleViolation("缺少当前提案的有效确认授权。","approval_required");
 }
}
