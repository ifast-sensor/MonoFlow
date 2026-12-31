using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static readonly AgentTool DiscardProposalTool=new("discard_proposal","撤回尚未保存的提案。省略参数只撤回本轮草稿；撤回历史待确认卡须同时指定 proposalId 和最新 expectedHash。修订可由原准备工具携带 expectedHash 直接替换；已结束提案直接返回最终状态；已保存结果可继续复用。不删除业务记录、不撤销已保存操作。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"proposalId":{"type":"string","format":"uuid","description":"要撤回的待确认提案 outcome.proposalId"},"expectedHash":{"type":"string","description":"指定提案最新 proposalHash，防止撤回已修订内容"}},"required":[]}"""));
 static object Outcome(AgentProposal p,bool automatic=false)=>new{proposalId=p.Id,p.TurnId,p.Kind,p.Operation,p.State,p.ResultId,p.ResultNumber,proposalHash=p.State=="pending"?p.Hash:null,p.ExpiresAt,expiresInSeconds=p.State=="pending"?Math.Max(0,(int)Math.Ceiling((p.ExpiresAt-DateTime.UtcNow).TotalSeconds)):(int?)null,businessSaved=p.State=="confirmed",approvalRequested=p.HasConfirmationCard(),confirmationCardUrl=p.ConfirmationCardUrl(),requiresUserConfirmation=p.IsOpenForReview()&&(p.ApprovalReady||!automatic)};
 sealed record ProposalStatus(object? Outcome,string? ProposalHash,bool ActiveProposal,bool ProposalChanged,object[] CurrentOperations);
 static object[] ProposalOperations(AgentProposal p)
 {
  object Item(AgentProposal item,string? key=null){var preview=ModelPreview(item);return new{key,item.Kind,item.Operation,target=preview.TryGetProperty("name",out var name)?name.GetString():null};}
  return p.Operation=="batch"?JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!.Steps.Select(s=>Item(s.Proposal,s.Key)).ToArray():[Item(p,p.Operation=="create"?"prior":null)];
 }
 static ProposalStatus ProposalState(AgentProposal? p,bool changed,bool automatic=false)=>new(p is null?null:Outcome(p,automatic),p?.State=="pending"?p.Hash:null,p?.State=="pending",changed,p?.State=="pending"?ProposalOperations(p):[]);
 static AgentTool WithProposalContract(AgentTool tool)
 {
  // 提案控制字段由工具声明决定，名字/前缀只用于路由；批量容器自己定义父级字段，跳过注入。
  if(!tool.SupportsRevision||tool.Batchable)return tool;
  var schema=System.Text.Json.Nodes.JsonNode.Parse(tool.Schema.GetRawText())!;
  schema["properties"]!["replaceProposalId"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":["string","null"],"format":"uuid","description":"历史提案 outcome.proposalId，与 expectedHash 同传。"}""");
  // 这段文案同时是模型契约和 Published_definitions 测试的断言：父级替换用 expectedHash，
  // prepare_operations 子项必须省略。改文案时不能只保留“子项”而丢掉“父级”。
  schema["properties"]!["expectedHash"]=System.Text.Json.Nodes.JsonNode.Parse("""{"type":["string","null"],"description":"父级修订用最新 proposalHash；新建或 prepare_operations 子项省略/null。"}""");
  return tool with{Schema=JsonSerializer.SerializeToElement(schema)};
 }
 // 字段名只在这里定义一次：schema 注入、参数读取和业务参数剥离共用，避免三处字符串漂移。
 const string PrepareControlField="expectedHash";
 static string? ReadExpectedHash(JsonElement args)=>args.TryGetProperty(PrepareControlField,out var value)&&value.ValueKind!=JsonValueKind.Null?ReadText(value,"$."+PrepareControlField):null;
 // 控制字段不是业务参数：先剥离再交给 Prepare* 解析，避免它们混进草稿或单据。
 // 子项显式传非 null 属于契约错误，必须报错而不是静默丢弃，否则模型会误以为子项修订生效。
 static JsonElement WithoutProposalControls(JsonElement args,string path,bool batchChild)
 {
  if(!args.TryGetProperty(PrepareControlField,out _)&&!args.TryGetProperty("replaceProposalId",out _))return args;
  var node=System.Text.Json.Nodes.JsonNode.Parse(args.GetRawText())!.AsObject();
  foreach(var field in new[]{PrepareControlField,"replaceProposalId"}){
   if(!args.TryGetProperty(field,out var value))continue;
   if(batchChild&&value.ValueKind!=JsonValueKind.Null)throw ArgumentError(path+"."+field,"作为 prepare_operations 子项请省略或填 JSON null；提案修订字段只提交在父级",value);
   node.Remove(field);
  }
  return JsonSerializer.SerializeToElement(node);
 }
 // null 表示新建；非 null 必须精确等于当前 pending hash。空串和旧 hash 都拒绝，
 // 因为替换错卡比拒绝更难恢复。
 static void ValidateProposalReplacement(AgentProposal? pending,string? expectedHash)
 {
  if(pending is null?expectedHash is not null:expectedHash!=pending.Hash)
   throw new RuleViolation("当前提案未改变。替换须提交当前 proposalHash；多项操作可用 prepare_operations 组合。","proposal_conflict");
 }
 // 哈希明确指向待修订提案；只有成功准备才迁移原卡，失败会随事务回滚。
 static async Task<AgentProposal?> PrepareProposalRevision(IWorkspace db,Actor a,Guid conversation,Guid turn,string? expectedHash,Guid? replaceProposalId=null,bool move=true)
 {
  var proposals=await db.AgentProposalsAsync(a,conversation);
  var pending=proposals.SingleOrDefault(p=>p.TurnId==turn&&p.State=="pending");
  if(replaceProposalId is not null&&(expectedHash is null||pending is not null&&pending.Id!=replaceProposalId))throw new RuleViolation("目标提案与本轮修订不匹配，请核对 replaceProposalId 和 expectedHash。","proposal_conflict");
  if(pending is null&&expectedHash is not null){
   var matches=proposals.Where(p=>p.State=="pending"&&p.Hash==expectedHash&&(!replaceProposalId.HasValue||p.Id==replaceProposalId)).ToArray();
   if(matches.Length!=1)throw new RuleViolation("未找到唯一的待修订提案，请指定 replaceProposalId 和最新 proposalHash。","proposal_conflict");
   pending=matches[0];
  }
  ValidateProposalReplacement(pending,expectedHash);
  if(pending is not null&&pending.TurnId!=turn){
   var running=await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);
   if(pending.RequestedBy!=a.Id&&pending.ExecutorUserId!=a.Id||pending.ExecutorUserId!=running.ExecutorUserId)throw new RuleViolation("只能修订本人提出或准备且准备人未变的提案。","proposal_conflict");
   var executor=(await Audience(db,a,c)).Single(v=>v.Id==pending.ExecutorUserId);await ValidateProposalAudience(db,executor,c,pending);
   if(move){await db.RebaseAgentProposalAsync(a,pending.Id,turn,pending.Hash);pending.TurnId=turn;pending.ApprovalReady=false;}
  }
  return pending;
 }
 static string WithProposalState(object receipt,ProposalStatus state)
 {
  var fields=JsonSerializer.SerializeToNode(receipt,ContextJson)!.AsObject();
  foreach(var field in JsonSerializer.SerializeToNode(state,ContextJson)!.AsObject())fields[field.Key]=field.Value?.DeepClone();
  return fields.ToJsonString(ContextJson);
 }
 Task<string> FailureReceipt(Guid conversation,Guid turn,object feedback,bool proposalChanged=false,object? repairOf=null)=>run.AgentRead(async(db,a)=>{
  var running=await Running(db,a,conversation,turn);var continuation=running.ContinuationProposalId;
  var current=(await db.AgentProposalsAsync(a,conversation)).LastOrDefault(p=>p.TurnId==turn)??(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.Id==continuation);
  var receipt=JsonSerializer.SerializeToNode(feedback,ContextJson)!.AsObject();
  if(repairOf is not null)receipt["repairOf"]=JsonSerializer.SerializeToNode(repairOf,ContextJson);
  if(current is not null)receipt["proposalContextMeaning"]="outcome/currentOperations 仅描述现有提案状态，不代表本次失败原因或本次执行成功；失败依据 code、reason、context。已确认提案不阻止准备新的操作。";
  if(current is {State:"pending"})receipt["replacement"]=JsonSerializer.SerializeToNode(new{proposalId=current.Id,proposalHash=current.Hash,tool=current.Kind=="operations"?"prepare_operations":"prepare_"+current.Kind,instruction="用 replaceProposalId + expectedHash 更新原卡；不要新建第二张待确认卡。"},ContextJson);
  if(receipt["recovery"] is null&&receipt["code"]?.GetValue<string>() is {} code&&Recovery(code) is {} recovery)receipt["recovery"]=JsonSerializer.SerializeToNode(recovery,ContextJson);
  return WithProposalState(receipt,ProposalState(current,proposalChanged,current is not null&&AutomaticConfirmation(running)));
 });
 // A transaction failure says nothing about permissions, source readability or business facts.
 // Do not query/invalidate pending proposals while the database itself is unavailable.
 internal static string TemporaryToolFailure(RuleViolation error,string? diagnosticId=null,string? tool=null)=>JsonSerializer.Serialize(new{
  status="temporarily_unavailable",code=error.Code,businessSaved=false,proposalChanged=false,
  diagnosticId,tool,context=error.Data["businessContext"],attempts=error.Data["attempts"] is int attempts?attempts:1,
  reason="服务暂时未完成本次操作；不表示权限不足、原件不可读或业务数据已被其他人修改。",
  recovery=new{action="pause_affected_operation",scope="affected_operation",condition="attempts 是服务端实际尝试次数：大于 1 表示已自动重试，等于 1 表示未重试或未进入可安全重试阶段。服务端负责安全重试；不要自行重复调用、换工具试探或要求用户重复授权重试。仅暂停本次失败操作及依赖其结果的步骤，明确说明本次修订未生效；独立的已授权读取可以继续。已保存结果和待确认提案保留；需要确认当前业务状态时先只读核验。读取失败不能视为原件缺失、已核验或替代业务事实。"}
 },ContextJson);
 sealed record ToolRecovery(string Action,string Condition);
 // 描述恢复条件供模型选择下一步；不自动重试、替换参数或绕过校验。
 static ToolRecovery? Recovery(string code)=>code switch{
  "invalid_tool_arguments" or "invalid_tool_json"=>new("correct_arguments","按 path、expected、context 和 errors 修正参数后再调用，保留用户的业务要求。"),
  "reference_not_in_results" or "product_not_found"=>new("query_reference","重新查询并核对同类型标识；不得猜测 ID 或自动选择候选。"),
  "proposal_schema_conflict"=>new("apply_migrations","需管理员更新服务并执行待应用数据库迁移；改变文件名、正文或重复调用不能解除此约束。"),
  "proposal_conflict"=>new("review_proposal","核对当前提案状态；修订须使用目标最新 proposalHash，必要时指定 replaceProposalId。"),
  "operation_conflict" or "proposal_source_conflict"=>new("recheck_operations","按 context.stepKey/tool 重新读取冲突来源；context.previewDifferences 列出变化字段。修正后重新准备；回执含 replacement 时用 replaceProposalId + expectedHash 更新原卡，不新建第二张待确认卡，原卡已失效时除外。context.unvalidatedSteps 尚未校验，不代表没有其他问题。"),
  "version_conflict"=>new("refresh_conflicting_reference","按 context.target 指定的工具重新读取冲突对象，核对变化后重新准备；不要改用无关客户、删减业务行或重复原调用来试探。context.unvalidatedSteps 尚未校验，不代表没有其他问题。"),
  "required_parameters_missing"=>new("verify_required_parameters","一次核对 context.missingParameters 中的全部缺项及参数适用范围；型号参数不能用某个 SKU 的值或推测值替代。单据校验使用保存的参数快照，修改目录不会自动更新已有单据。"),
  "order_customization_blocked"=>new("resolve_linked_business","依据 context.reason 核对该行的具体限制或补录依据；待发货单可随订单同步。条件未变时不要重复提交或改产品目录绕过限制。取消、替代或终止业务须有用户明确授权。"),
  "order_adjustment_context_changed"=>new("refresh_adjustment","关联单据或版本已变化，重新读取订单并准备完整调整，核对受影响草稿后再提交。"),
  "order_adjustment_restricted"=>new("review_order_changes",SalesService.OrderAdjustmentRestriction+" 不自动取消或替代订单。"),
  "document_integrity_failed" or "pdf_stale_text" or "word_stale_text" or "excel_stale_value"=>new("inspect_source","重新检查原件并核对最新哈希、原文和位置，再准备修改。"),
  "pdf_unsupported" or "word_unsupported" or "excel_unsupported"=>new("choose_supported_operation","依据检查结果选择受支持的操作或其他工具；条件未变时重复同一修改不能解决。"),
  "pdf_text_overflow" or "pdf_text_layout" or "pdf_parameters" or "pdf_page_range"=>new("revise_edit","依据错误原因核对页码、文字块、原文及替换范围，修正修改方案后再调用。"),
  _=>null
 };
 // 失败可能来自其他操作；在回滚事务中校验现有提案，确实失效才撤销。
 Task<bool> InvalidateChangedProposal(Guid conversation,Guid turn)=>run.Write(async(db,a)=>{
  await Running(db,a,conversation,turn);
  var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(p=>p.TurnId==turn&&p.State=="pending");if(p is null)return false;
  var changed=p.ExpiresAt<=DateTime.UtcNow;
  if(!changed)try{
   var c=await Access(db,a,conversation);await ValidateProposalAudience(db,a,c,p);
   var executor=(await Audience(db,a,c)).Single(v=>v.Id==p.ExecutorUserId);
   changed=await db.PreviewAgentOperationsAsync(a,turn,async()=>await SaveProposalWithin(db,executor,p,false)==Guid.Empty);
  }catch(Exception ex)when(ex is RuleViolation or MasterDataConflictException){changed=true;}
  if(changed)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");return changed;
 });
 static bool HasModelAnswer(AgentTurn turn)
 {
  using var policy=JsonDocument.Parse(turn.PolicyJson.Length==0?"{}":turn.PolicyJson);
  return policy.RootElement.TryGetProperty("responseProtocol",out var version)&&version.GetString() is "tool-results-v2" or "tool-results-v3" or "maf-v1";
 }
 static string ProposalReceipt(AgentProposal p,string change,bool automatic,Dictionary<string,object>? afterSteps)
 {
  automatic=automatic&&!RequiresAdjustmentConfirmation(p);
  var preview=ModelPreview(p);AgentOperationsPlan? plan=null;if(p.Kind=="operations")try{plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson);}catch(JsonException){}
  return WithProposalState(new{
   status="prepared",proposalChange=change,preview,
   changes=p.Operation is "update" or "prices" or "parameters" or "specifications" or "specification_delete" or "link" or "unlink"?ChangedFields(preview):null,
   requiresUserConfirmation=!automatic,businessSaved=false,stagingAdvice=plan is null?null:StagingAdvice(plan),
   afterSteps=afterSteps is {Count:>0}?afterSteps:null,
   guidance=AgentToolResultProjection.ProposalGuidance+"currentOperations 列出全部操作。replaced 表示替换，appended 表示追加。追加用 appendTo=outcome.proposalId 和 expectedHash=proposalHash，仅传新增 steps，旧 key 保留，单项新建转组合时旧 key 为 prior。"
  },ProposalState(p,true,automatic));
 }
 async Task<bool> InvalidateCurrentProposal(Guid conversation,Guid turn,Guid? resumedProposal=null)=>await run.Write(async(db,a)=>
 {
  await Running(db,a,conversation,turn);
  var pending=(await db.AgentProposalsAsync(a,conversation)).Where(p=>(p.TurnId==turn||p.Id==resumedProposal)&&p.State=="pending").ToArray();
  foreach(var p in pending)await db.ChangeAgentProposalAsync(a,p.Id,"superseded");
  return pending.Length>0;
 });
}
