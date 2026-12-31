using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Application;
// 组合操作共用子工具契约：先预演整组，确认后重查权限和版本并原子保存；前项引用不提前落库。
public sealed partial class AgentService
{
 // 执行单据动作会更新版本，依赖新版本的单据可能需要分步准备。
 static string? StagingAdvice(AgentOperationsPlan plan)
 {
  var actions=plan.Steps.Where(s=>s.Proposal.Operation=="action").Select(s=>s.Key).ToHashSet(StringComparer.Ordinal);
  if(actions.Count==0)return null;
  var downstream=plan.Steps.Any(s=>s.DependsOn.Any(actions.Contains));
  return downstream?"有后续单据依赖前一步的结果。如果确认时来源版本仍冲突，请依次保存草稿、执行单据动作，再准备依赖它的单据，并用 replaceProposalId 更新原卡；不要新建第二张待确认卡。":"确认后会执行卡中列出的单据动作。";
 }
 static void AddOperationsTool(List<AgentTool> tools)
 {
  var names=tools.Where(t=>ToolCapabilities(t).Effect==AgentToolEffect.Prepare&&!ToolCapabilities(t).Batchable).Select(t=>t.Name).ToArray();if(names.Length==0)return;
  tools.Add(new("prepare_operations","准备由你选择的操作组合；仅预演，调用 commit_proposal 后按当前授权确认并在同一事务保存。步骤按数组顺序执行，key 唯一；tool 使用已加载的准备工具，状态动作使用其 arguments.action。工具名枚举不代表已加载参数，缺少定义时用 search_tools 查询。首次准备用 steps；失败回执带 repairOf 时，可原样带回 repairOf 并只提交 changes 局部修正，服务端按回执还原整组并重新预演。changes 每项只含 stepKey、相对该步 arguments 的 JSON Pointer path，赋值传 value，移除多余字段传 remove=true；不要重复未改步骤，也不要自行构造 repairOf。需要改步骤顺序、依赖、工具或增删步骤时，重新提交完整 steps。首次准备省略 appendTo/expectedHash；替换用目标最新 expectedHash。可连续追加：appendTo 和 expectedHash 取最近成功回执的 outcome.proposalId、proposalHash，只传新增步骤；旧步骤重新校验并合并预览。单项新建提案追加后保留为 prior，已有组合保留原 key。用对象 {\"$ref\":\"key.id\"} 引用前项结果，也可引用 code、specifications.0.code 等实际字段路径；不引用未来项，不猜测各工具的返回字段或列表内容。前项尚未保存时仍可作为后项来源。追加状态动作参考 afterSteps 中目标单据最近一步的 availableActions，无需查询其他单据。子项遵守对应工具契约；子项不提交 expectedHash、replaceProposalId、appendTo，整组修订由父级控制。确认前的独立提案不能互相引用；相互依赖的操作放在同一组合。创建、修改、状态动作和原件关联分别展示，须符合用户意图及权限。失败时按回执中的 stepKey、path、unvalidatedSteps 处理；已通过的步骤也未保存。",JsonSerializer.SerializeToElement(new{
   type="object",additionalProperties=false,properties=new{
    tool=new{type="string",@enum=names,description="本次 steps 的公共准备工具名，步骤省略 tool 时使用；不是 arguments.action；不影响追加前的步骤。"},
    appendTo=new{type=new[]{"string","null"},description="可连续追加；使用最近一次成功回执的 outcome.proposalId，expectedHash 同步使用该回执的 proposalHash；单项新建保留为 prior 步骤；省略或 null 表示新建或明确替换"},
    replaceProposalId=new{type=new[]{"string","null"},format="uuid",description="替换历史确认卡时指定目标 proposalId，并传 expectedHash；追加请用 appendTo，不同时填写。"},
    expectedHash=new{type=new[]{"string","null"},description="追加或替换时提交当前回执的 proposalHash，防止追加到已改变的提案；错误回执也返回当前 outcome.proposalId / proposalHash"},
    steps=new{type="array",minItems=1,maxItems=AgentOperationLimits.MaximumSteps,description="完整组合；局部修正时省略并使用 repairOf + changes。",items=new{
     type="object",additionalProperties=false,properties=new{
      key=new{type="string",pattern="^[a-zA-Z][a-zA-Z0-9_]{0,29}$"},
      tool=new{type="string",@enum=names,description="仅需覆盖公共工具时填写；未设公共工具时必填；填 prepare_* 工具名，review/confirm 等属于 arguments.action。"},
      dependsOn=new{type="array",items=new{type="string"},maxItems=AgentOperationLimits.MaximumSteps-1,description="可省略，默认无额外依赖；$ref 的前项依赖自动记录。显式依赖仅填写前项 key，不重复。"},
      arguments=new{type="object",additionalProperties=true,description="对应 tool 的字段契约，只提交该工具声明的字段，选填字段可省略；子项不提交 expectedHash、replaceProposalId 或 appendTo，替换与追加只由本工具父级统一控制"}
     },required=new[]{"key","arguments"}
    }},
    repairOf=new{type="object",additionalProperties=false,description="原样复制失败回执中的 repairOf；turnId 和 round 必填。",properties=new{
     turnId=new{type="string",format="uuid"},
     round=new{type="integer",minimum=1},
     stepIndex=new{type="integer",minimum=0},
     stepKey=new{type="string"},
     tool=new{type="string"},
     path=new{type="string"},
     unvalidatedSteps=new{type="integer",minimum=0},
     reason=new{type="string"}
    },required=new[]{"turnId","round"}},
    changes=new{type="array",minItems=1,maxItems=MaximumRepairChanges,description="只提交修改字段；服务端还原整组并重新校验。",items=new{
     type="object",additionalProperties=false,properties=new{
      stepKey=new{type="string"},
      path=new{type="string",description="相对步骤 arguments 的 JSON Pointer，例如 /lines/2/skuCode"},
      value=new{description="字段的新 JSON 值"},
      remove=new{type="boolean",@enum=new[]{true},description="删除已有对象字段；与 value 二选一"}
     },required=new[]{"stepKey","path"},oneOf=new[]{new{required=new[]{"value"}},new{required=new[]{"remove"}}}
    }}
   },required=Array.Empty<string>()
  })));
 }
 // 公共工具只补齐省略的工具名；依赖解析、逐项预览和整组保存沿用同一条执行链。
 static async Task<(string Text,bool Prepared)> PrepareOperations(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,AgentConversation conversation,AgentTurn running,JsonElement args,AgentTurnReferences references,CancellationToken token,Dictionary<string,object>? afterSteps)
 {
  if(args.TryGetProperty("repairOf",out var repair)&&repair.ValueKind!=JsonValueKind.Null){
   CheckOptional(args,["repairOf","changes"]);
   args=await ResolveOperationRepairAsync(db,requester,conversation,running.Id,audience,args,token);
  }
  CheckOptional(args,["steps"],"tool","appendTo","expectedHash","replaceProposalId");
  if(!args.TryGetProperty("steps",out var input))throw new ToolArgumentsException("$.steps",expected:"完整 steps，或失败回执的 repairOf + changes",actual:"缺少组合步骤");
  if(input.ValueKind!=JsonValueKind.Array||input.GetArrayLength()<1||input.GetArrayLength()>AgentOperationLimits.MaximumSteps)throw new ToolArgumentsException("$.steps",expected:$"1～{AgentOperationLimits.MaximumSteps}项操作",actual:"操作数量无效");
  var policy=await db.AgentPolicyAsync(executor.CompanyId);var available=conversation.Kind=="group"?GroupTools(requester,executor,audience,policy.EnableStateActions,policy.EnableArtifacts):CachedTools(executor,stateActions:policy.EnableStateActions,artifacts:policy.EnableArtifacts);
  string ReadTool(JsonElement value,string path){var name=ReadText(value,path);var candidate=available.SingleOrDefault(t=>t.Name==name);if(candidate is null||candidate.Effect!=AgentToolEffect.Prepare||candidate.Batchable){var allowed=available.Where(t=>t.Effect==AgentToolEffect.Prepare&&!t.Batchable).Select(t=>t.Name);throw new RuleViolation("组合操作使用了未授权的准备工具；tool 只能填 "+string.Join("、",allowed)+" 之一；review/confirm 等动作应放在 arguments.action。","operation_not_authorized");}return name;}
  var defaultTool=args.TryGetProperty("tool",out var commonTool)?ReadTool(commonTool,"$.tool"):null;
  AgentOperationsPlan? prior=null;
  var appendTo=OptionalReference(args,"appendTo");
  if(appendTo.HasValue&&OptionalReference(args,"replaceProposalId").HasValue)throw new ToolArgumentsException("$.replaceProposalId",expected:"追加只用 appendTo；替换只用 replaceProposalId",actual:"同时指定两个目标");
  var expectedHash=ReadExpectedHash(args);
  if(appendTo.HasValue){
   var pending=(await db.AgentProposalsAsync(requester,conversation.Id)).SingleOrDefault(p=>p.Id==appendTo&&p.TurnId==running.Id&&p.State=="pending");
   if(pending is null||string.IsNullOrEmpty(expectedHash)||pending.Hash!=expectedHash)throw new RuleViolation("追加标识或哈希未匹配当前提案，请核对回执中的当前状态。","proposal_conflict");
   if(pending.Kind=="operations")prior=JsonSerializer.Deserialize<AgentOperationsPlan>(pending.PayloadJson)!;
   else{
    // 单项新建也能接上后续操作；保留原草稿及编码，复用同一条预演链。
    var tool="prepare_"+(pending.Kind=="category"?"product_category":pending.Kind);
    if(pending.Operation!="create"||!available.Any(t=>t.Name==tool&&t.Effect==AgentToolEffect.Prepare&&!t.Batchable))throw new RuleViolation("此单项提案不能直接追加，请用 prepare_operations 重新准备完整组合。","proposal_conflict");
    prior=new([new("prior",tool,[],pending,Guid.Empty,0)]);
   }
   if(prior.Steps.Count+input.GetArrayLength()>AgentOperationLimits.MaximumSteps)throw new RuleViolation("组合操作数量超出单份提案上限。","operation_conflict");
  }
  CheckOperationArguments(input,available,defaultTool,prior?.Steps.Select(s=>s.Key));
  var steps=await db.PreviewAgentOperationsAsync(requester,running.Id,async()=>{
   var localReferences=references.Copy();
   var list=new List<AgentOperationStep>();var results=new Dictionary<string,JsonNode>();
   var showActions=available.Any(t=>t.Name=="prepare_business_action");
   async Task<OperationResult> ObserveStep(string key,AgentProposal proposal,Guid id)
   {
    var output=await ObserveOperationResult(db,requester,executor,conversation.Id,proposal,id,localReferences,audience);
    results.Add(key,JsonSerializer.SerializeToNode(output,ContextJson)!);
    if(showActions&&output.BusinessState is {} state)afterSteps?.Add(key,state);
    return output;
   }
   // Reapply the prior plan under the same rollback-only preview, then extend it.
   // Concurrent edits, permissions and every preview fingerprint are rechecked.
   var priorInPlan=new HashSet<Guid>();
   if(prior is not null)for(var priorIndex=0;priorIndex<prior.Steps.Count;priorIndex++){
    token.ThrowIfCancellationRequested();var step=prior.Steps[priorIndex];
    var unvalidated=prior.Steps.Skip(priorIndex+1).Select(s=>s.Key).Concat(input.EnumerateArray().Select(s=>s.GetProperty("key").GetString()!)).ToArray();
    try{
    if(!available.Any(t=>t.Name==CurrentToolName(step.Tool)))throw new RuleViolation("组合操作使用了未授权的准备工具。","operation_not_authorized");
    object preview;
    try{preview=await CurrentOperationPreview(db,executor,step.Proposal);}
    catch(MasterDataConflictException){throw new RuleViolation("原提案的新建对象已出现匹配记录，请重新核对。","proposal_source_conflict");}
    var json=JsonSerializer.Serialize(preview,preview.GetType());
    if(OperationPreviewFingerprint(json,priorInPlan)!=OperationPreviewFingerprint(step.Proposal.PreviewJson,priorInPlan))throw new RuleViolation("组合操作的来源或明细已变化，请重新准备。","proposal_source_conflict");
    var p=step.Proposal;p.PreviewJson=json;p.Hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=json}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json});
    var id=await SaveProposalWithin(db,executor,step.Proposal,false);
    if(id==Guid.Empty)throw new RuleViolation("组合操作内容已变化，请重新准备。","proposal_source_conflict");
    var output=await ObserveStep(step.Key,step.Proposal,id);
    RememberInPlan(priorInPlan,output);list.Add(step with{ResultId=id,ResultVersion=output.Version});
    }catch(MasterDataConflictException){throw WithStepContext(new RuleViolation("原提案的新建对象已出现匹配记录，请重新核对。","proposal_source_conflict"),step,priorIndex,unvalidated,"$.prior["+priorIndex+"].arguments");}
    catch(RuleViolation ex){throw WithStepContext(ex,step,priorIndex,unvalidated,"$.prior["+priorIndex+"].arguments");}
    catch(System.Data.Common.DbException ex){throw WithStepContext(ex,step,priorIndex,unvalidated,$"$.prior[{priorIndex}].arguments");}
   }
   var stepIndex=0;
   foreach(var item in input.EnumerateArray())
   {
    token.ThrowIfCancellationRequested();var path=$"$.steps[{stepIndex}]";
    if(item.ValueKind!=JsonValueKind.Object)throw ArgumentError(path,"JSON 对象",item);
    CheckFields(item,path,["key","arguments"],["tool","dependsOn"]);
    var key=ReadText(item.GetProperty("key"),path+".key");
    if(!Regex.IsMatch(key,"^[a-zA-Z][a-zA-Z0-9_]{0,29}$")||results.ContainsKey(key))throw new ToolArgumentsException(path+".key",expected:"不重复的字母开头短标识",actual:key);
    var tool=item.TryGetProperty("tool",out var selectedTool)?ReadTool(selectedTool,path+".tool"):defaultTool??throw new ToolArgumentsException(path+".tool",["tool"],expected:"填写当前步骤的 tool，或在顶层指定公共 tool",actual:"步骤和顶层均未指定工具");
    var dependencies=new List<string>();
    if(item.TryGetProperty("dependsOn",out var declaredDependencies)){
     if(declaredDependencies.ValueKind!=JsonValueKind.Array)throw ArgumentError(path+".dependsOn","字符串数组；无额外依赖时省略或使用 []，null 不表示省略",declaredDependencies);
     var dependencyIndex=0;foreach(var dependency in declaredDependencies.EnumerateArray())dependencies.Add(ReadText(dependency,$"{path}.dependsOn[{dependencyIndex++}]"));
    }
    if(dependencies.Any(d=>!results.ContainsKey(d))||dependencies.Distinct().Count()!=dependencies.Count)throw new ToolArgumentsException(path+".dependsOn",expected:"已声明前项，不重复、不循环",actual:"依赖不存在或重复");
    var used=new HashSet<string>(dependencies);
    string AtStepPath(string value)=>value.StartsWith("$.steps[",StringComparison.Ordinal)?value:$"$.steps[{stepIndex}].arguments"+value[1..];
    ToolArgumentsException AtStep(ToolArgumentsException ex)=>new(AtStepPath(ex.Path),ex.Missing,ex.Expected+(ex.Code=="reference_not_in_results"||ex.Path.EndsWith("Id",StringComparison.OrdinalIgnoreCase)?"；前项引用使用 {\"$ref\":\"步骤名.字段\"}":""),ex.Actual,ex.Code,new{stepKey=key,tool,details=ex.Context},ex.Errors.Select(e=>e with{Path=AtStepPath(e.Path)}).ToArray(),ex.ErrorsTruncated);
    JsonNode? arguments;
    try{arguments=ResolveOperationReferences(JsonNode.Parse(item.GetProperty("arguments").GetRawText()),results,used,$"$.steps[{stepIndex}].arguments");}
    catch(ToolArgumentsException ex){throw AtStep(ex);}
    var resolved=WithoutProposalControls(JsonSerializer.SerializeToElement(arguments),$"$.steps[{stepIndex}].arguments",true);
    await db.ClearAgentPreviewProposalAsync(requester,running.Id);
    try{
    try{await ExecuteToolWithin(db,requester,conversation.Id,running.Id,new(Guid.NewGuid().ToString(),tool,resolved.GetRawText()),resolved,localReferences,token);}
    catch(ToolArgumentsException ex){throw AtStep(ex);}
    catch(MissingInputException ex){throw new MissingInputException(ex.Fields.Select(f=>new MissingField($"$.steps[{stepIndex}].arguments"+f.Path[1..],f.Label)).ToArray());}
    catch(Exception ex)when(ex is JsonException or InvalidOperationException or FormatException or KeyNotFoundException){
     var argumentPath=ex is JsonException jsonError?jsonError.Path??"$":"$";
     var value=OperationArgumentAt(arguments,argumentPath);
     throw new ToolArgumentsException(path+".arguments"+argumentPath[1..],expected:"符合该工具字段类型的值；前项引用必须用对象 {\"$ref\":\"步骤名.字段\"}，不能用普通字符串",actual:value,context:new{stepKey=key,tool});
    }
    var p=(await db.AgentProposalsAsync(requester,conversation.Id)).Single(p=>p.TurnId==running.Id&&p.State=="pending");var result=await SaveProposalWithin(db,executor,p,false);
    if(result==Guid.Empty)throw new RuleViolation("操作内容在预览期间已变化，请重新准备。","operation_conflict");
    var output=await ObserveStep(key,p,result);
    list.Add(new(key,tool,used.ToArray(),p,result,output.Version));
    }catch(RuleViolation ex){
     var context=JsonSerializer.SerializeToNode(ex.Data["businessContext"],ContextJson) as JsonObject??new JsonObject();
     if(context["target"] is JsonObject target&&target["path"] is JsonValue field&&field.TryGetValue<string>(out var fieldPath))target["path"]=AtStepPath(fieldPath);
     context["stepKey"]=key;context["tool"]=tool;context["path"]=path+".arguments";
     context["unvalidatedSteps"]=JsonSerializer.SerializeToNode(input.EnumerateArray().Skip(stepIndex+1).Select(s=>s.GetProperty("key").GetString()).ToArray());
     ex.Data["businessContext"]=context;throw;
    }
    catch(System.Data.Common.DbException ex){ex.Data["businessContext"]=new{stepKey=key,tool,path=path+".arguments",unvalidatedSteps=input.EnumerateArray().Skip(stepIndex+1).Select(s=>s.GetProperty("key").GetString()).ToArray()};throw;}
    stepIndex++;
   }
   return list;
  });
  var plan=new AgentOperationsPlan(steps);var payload=JsonSerializer.Serialize(plan);if(payload.Length>AgentOperationLimits.MaximumPayloadCharacters)throw new ToolArgumentsException("$.steps",expected:$"组合提案序列化后最多 {AgentOperationLimits.MaximumPayloadCharacters} 个字符；请减少本组步骤或精简内容，大段合同正文可改用 prepare_contract / prepare_contract_update 单独准备，不重复提交相同组合",actual:payload.Length.ToString(System.Globalization.CultureInfo.InvariantCulture),context:new{maximum=AgentOperationLimits.MaximumPayloadCharacters,actualLength=payload.Length,measurement="serialized_proposal_characters"});
  await db.AddAgentProposalAsync(requester,new(){Id=Guid.NewGuid(),ConversationId=conversation.Id,TurnId=running.Id,RequestedBy=requester.Id,ExecutorUserId=executor.Id,ContextRevision=running.ContextRevision,AudienceStamp=running.AudienceStamp,Kind="operations",Operation="batch",PayloadJson=payload,PreviewJson=payload,Hash=Hash(new{Kind="operations",Operation="batch",Payload=payload,Preview=payload})});
  return("组合操作已准备，业务尚未保存。",true);
 }
 static JsonNode? ResolveOperationReferences(JsonNode? node,IReadOnlyDictionary<string,JsonNode> results,HashSet<string> used,string argumentPath="$")
 {
  if(node is JsonObject obj&&obj.ContainsKey("$ref")){
   if(obj.Count!=1||obj["$ref"] is not JsonValue value||!value.TryGetValue<string>(out var reference))throw new ToolArgumentsException(argumentPath,expected:"仅含字符串 $ref 的对象，例如 {\"$ref\":\"步骤名.id\"}",actual:node.ToJsonString());
   var path=reference.Split('.');if(path.Length<2||!results.TryGetValue(path[0],out var current))throw new ToolArgumentsException(argumentPath,expected:"已声明前项的结果字段",actual:reference);used.Add(path[0]);
   foreach(var part in path.Skip(1)){current=current is JsonObject o?o[part]:current is JsonArray a&&int.TryParse(part,out var index)&&index>=0&&index<a.Count?a[index]:null;if(current is null)throw new ToolArgumentsException(argumentPath,expected:"存在的前项结果字段",actual:reference);}
   return current.DeepClone();
  }
  if(node is JsonObject fields){var copy=new JsonObject();foreach(var f in fields)copy[f.Key]=ResolveOperationReferences(f.Value,results,used,argumentPath+"."+f.Key);return copy;}
  if(node is JsonArray array)return new JsonArray(array.Select((n,i)=>ResolveOperationReferences(n,results,used,$"{argumentPath}[{i}]")).ToArray());
  return node?.DeepClone();
 }
 static string OperationArgumentAt(JsonNode? arguments,string path)
 {
  var current=arguments;
  foreach(Match part in Regex.Matches(path,@"\.([^\.\[\]]+)|\[(\d+)\]")){
   current=part.Groups[1].Success?current is JsonObject obj?obj[part.Groups[1].Value]:null:current is JsonArray array&&int.TryParse(part.Groups[2].Value,out var i)&&i<array.Count?array[i]:null;
  }
  var text=current?.ToJsonString()??"null";return text.Length>120?text[..120]+"…":text;
 }
 sealed record OperationResult(Guid Id,long Version,string Number,IReadOnlyList<object> Lines,string? Code=null,IReadOnlyList<object>? Specifications=null)
 {
  public OperationTarget? Target { get; init; }
  public object? BusinessState { get; init; }
  [System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<OperationTarget>? RelatedTargets{get;init;}
 }
 sealed record OperationTarget(string Kind,Guid Id,long Version);
 static async Task<OperationResult> ObserveOperationResult(IWorkspace db,Actor requester,Actor executor,Guid conversation,AgentProposal p,Guid result,AgentTurnReferences? references=null,IReadOnlyList<Actor>? audience=null)
 {
  var c=(await db.AgentConversationAsync(requester,conversation))!;var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;var target=p.Operation=="attachment"?JsonSerializer.Deserialize<AgentFileAttachmentInput>(p.PayloadJson)!.Id:result;long version;string number;string? code=null;IReadOnlyList<object> lines=[];IReadOnlyList<object>? specifications=null;
  BusinessDocumentResult? document=null;
  var resultKind=p.Operation=="convert"?"order":p.Kind;var relatedTargets=new List<OperationTarget>();
  if(p.Operation is "attachment_replace" or "attachment_cleanup")
  {
   var input=JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!;
   var preview=JsonSerializer.Deserialize<AgentMaintenancePreview>(p.PreviewJson)!;
   var subject=await DocumentSubject(db,executor,p.Kind,preview.Id);
   if(p.Kind=="shipment")guard.ShipmentEdits[preview.Id]=subject.Version;
   else guard.ContractEdits[preview.Id]=subject.Version;
   if(p.Operation=="attachment_replace"){guard.Attachments[input.AttachmentId]=subject.Version;guard.Attachments[input.FileId]=subject.Version;}
   else guard.Attachments.Remove(input.AttachmentId);
   await db.UpdateAgentGuardAsync(requester,conversation,guard);
   return new(result,subject.Version,subject.Number,[]){Target=new(p.Kind,preview.Id,subject.Version)};
  }
  if(resultKind=="customer_activity"){var activity=await db.CustomerActivityAsync(executor.CompanyId,result)??throw new RuleViolation("沟通记录不存在。");guard.Customers.Add(activity.CustomerId);guard.MasterEdits["customer_activity/"+result]=activity.Version;await db.UpdateAgentGuardAsync(requester,conversation,guard);return new(result,activity.Version,activity.Title,[]);}
  if(resultKind=="file"){var d=JsonSerializer.Deserialize<FileRenameDraft>(p.PayloadJson)!;return new(result,d.Version+1,d.Name,[]);}
  if(resultKind=="automation"){var task=await db.ScheduledTaskAsync(executor,result);return new(result,task?.Version??0,task?.Name??"自动化任务",[]);}
  if(p.Operation=="comment"){
   var input=JsonSerializer.Deserialize<AgentCommentInput>(p.PayloadJson)!;
   var comment=(await db.DocumentCommentsAsync(executor.CompanyId,new(input.Kind,input.Id))).Single(c=>c.Id==result);
   var (_,documentNumber,documentVersion,_)=await DocumentRef(db,executor,input.Kind,input.Id);
   guard.Comments[result]=comment.Version;await db.UpdateAgentGuardAsync(requester,conversation,guard);
   return new(result,comment.Version,documentNumber,[]){Target=new(input.Kind,input.Id,documentVersion)};
  }
  // Collaboration, comment and receipt steps do not create a document another step can reference; the
  // result id is still exposed so a later step may point at it.
  if(p.Operation is "share" or "attachment_remove" or "attachment_replace" or "attachment_cleanup" or "attachment_receipt"||resultKind is "workitem" or "delivery" or "deletion" or "parameter"){
   await db.UpdateAgentGuardAsync(requester,conversation,guard);
   return new(result,0,p.Operation=="share"?"协作变更":p.Operation=="attachment_remove"?"附件移除":p.Operation=="attachment_receipt"?"签收凭证":resultKind=="workitem"?"商务待办":resultKind=="deletion"?"删除":resultKind=="parameter"?"参数定义":p.Operation=="image"?"产品图片":"交付待办",[]);
  }
  if(resultKind=="template"){var t=await db.TemplateAsync(executor.CompanyId,target)??throw new RuleViolation("模板不存在。");version=t.Version;number=t.Name;guard.Templates[target]=version;
  }else if(resultKind=="product_alias"){var input=JsonSerializer.Deserialize<ProductAliasInput>(p.PayloadJson)!;if(p.Operation=="disable"){var d=await db.ProductAsync(executor.CompanyId,target,false)??throw new RuleViolation("型号不存在。");version=d.Version;RememberSpecifications(guard,target,version,[]);}else{var d=await db.AliasSubmissionAsync(executor.CompanyId,target)??throw new RuleViolation("叫法提交不存在。");version=d.Version;guard.MasterEdits["product_alias/"+target]=version;}number=input.Term;if(input.ProductId is Guid productId){var product=await db.ProductAsync(executor.CompanyId,productId,false)??throw new RuleViolation("型号不存在。");RememberSpecifications(guard,productId,product.Version,[]);if(references is not null)ObserveProductReference(references,productId,product.Code,product.Version);}
  }else if(resultKind=="signing_party"){var d=await db.SigningPartyAsync(executor.CompanyId,target)??throw new RuleViolation("签约主体不存在。");version=d.Version;number=d.Label;guard.MasterEdits["signing_party/"+target]=version;
  }else if(resultKind=="product_brand"){var b=(await db.ProductBrandsAsync(executor.CompanyId)).Single(x=>x.Id==target);version=b.Version;number=b.Name;guard.MasterEdits["product_brand/"+target]=version;
  }else if(resultKind=="category"){
   var d=(await db.CategoriesAsync(executor.CompanyId)).Single(c=>c.Id==target);version=d.Version;number=d.Name;references?.Categories.Add(target);
  }else if(resultKind=="knowledge"){if(p.Operation=="remove")await HistoryKnowledgeDocument(db,executor,target);var d=p.Operation=="remove"?(await db.KnowledgeAsync(executor.CompanyId,target))!:await KnowledgeService.Readable(db,executor,target);version=d.Version;number=d.Title;guard.KnowledgeDocuments.Add(target);guard.MasterEdits["knowledge/"+target]=version;}else if(p.Kind=="customer"){
   var d=await db.CustomerAsync(executor.CompanyId,target)??throw new RuleViolation("客户已不存在。");version=d.Version;number=code=d.Code;guard.Customers.Add(target);guard.MasterEdits["customer/"+target]=version;if(references is not null)references.Customers[d.Code]=target;
  }else if(p.Kind=="product"){
   var observedSpecifications=await db.ProductSpecificationsAsync(executor.CompanyId,target,false);var d=await db.ProductAsync(executor.CompanyId,target,false)??throw new RuleViolation("产品已不存在。");version=d.Version;number=code=d.Code;RememberSpecifications(guard,target,version,observedSpecifications);specifications=observedSpecifications.OrderByDescending(s=>s.IsDefault).ThenBy(s=>s.Code).Select(s=>(object)new{id=s.Id,code=s.Code,version=s.Version,isDefault=s.IsDefault,active=s.Active}).ToArray();if(references is not null){ObserveProductReference(references,target,d.Code,version);foreach(var s in observedSpecifications.Where(s=>s.Active))references.Skus[s.Code]=(target,s.Id,s.Version);}
   }else if(resultKind is "quotation" or "order" or "contract" or "shipment"){
   document=await BusinessDocumentResult.ReadAsync(db,executor,resultKind,target,audience);
   version=document.Version;number=document.Number;lines=document.Lines;
   Remember(guard,resultKind,target,number,resultKind!="shipment");
   if(resultKind=="contract")guard.ContractEdits[target]=version;
   else if(resultKind=="shipment")guard.ShipmentEdits[target]=version;
   else guard.CommercialEdits[resultKind+"/"+target]=version;
   if(resultKind=="order"){guard.ContractSources.Add(target);guard.ShipmentSources.Add(target);}
  }
  else if(p.Kind=="loan"){var d=await db.LoanAsync(executor.CompanyId,target)??throw new RuleViolation("租借记录不存在。");version=d.Version;number=d.Number;guard.LoanEdits[target]=version;lines=d.Lines.OrderBy(l=>l.Position).Select(l=>(object)new{id=l.Id,productId=l.ProductId,quantity=l.Quantity,returned=l.Returned,outstanding=l.Outstanding}).ToArray();}
  else throw new RuleViolation("组合操作结果类型无效。");
  if(resultKind=="order"&&p.Operation=="update"&&!IsDocumentCorrection(p))foreach(var changed in JsonSerializer.Deserialize<CommercialUpdatePreview>(p.PreviewJson)!.RelatedShipments??[])
  {
   var shipment=await ShipmentService.Load(db,executor,changed.Id);Remember(guard,"shipment",shipment.Id,shipment.Number,false);guard.ShipmentEdits[shipment.Id]=shipment.Version;RememberCorrectionVersion(guard,"shipment",shipment.Id,shipment.Version);relatedTargets.Add(new("shipment",shipment.Id,shipment.Version));
  }
  if(IsDocumentCorrection(p))foreach(var changed in JsonSerializer.Deserialize<DocumentCorrectionPreview>(p.PreviewJson)!.Documents.Where(d=>d.Id!=target||d.Kind!=resultKind))
  {
   var doc=await DocumentCorrectionService.LoadAsync(db,executor,changed.Kind,changed.Id,false);
   if(doc.Kind=="order")guard.CommercialEdits["order/"+doc.Id]=doc.Version;else if(doc.Kind=="contract")guard.ContractEdits[doc.Id]=doc.Version;else if(doc.Kind=="shipment")guard.ShipmentEdits[doc.Id]=doc.Version;else guard.LoanEdits[doc.Id]=doc.Version;
   RememberCorrectionVersion(guard,doc.Kind,doc.Id,doc.Version);
   relatedTargets.Add(new(doc.Kind,doc.Id,doc.Version));
  }
  if(resultKind is "order" or "contract" or "shipment" or "loan")RememberCorrectionVersion(guard,resultKind,target,version);
  if(references is not null&&resultKind is "customer" or "product")references.Versions[resultKind+"/"+target]=version;
  // 组合内附件步骤先保存，后续步骤可引用它登记回单或签署；单独提案在确认前仍不是单据附件。
  if(p.Operation=="attachment")guard.Attachments[result]=version;
  await db.UpdateAgentGuardAsync(requester,conversation,guard);
  // 附件的 id 是附件记录；target 才是所属单据和单据版本。
  return new(result,p.Operation=="attachment"?0:version,number,lines,code,specifications){Target=new(resultKind,target,version),BusinessState=document?.BusinessState,RelatedTargets=relatedTargets.Count>0?relatedTargets:null};
 }
 static Task<object> CurrentOperationPreview(IWorkspace db,Actor a,AgentProposal p)=>Handler(p).Preview(db,a,p);
 // New numbers and revision UUIDs are allocated at save time. Documents created or changed by this
 // plan may advance their versions during the same replay; external sources still compare exactly.
 static JsonNode OperationPreviewNormalized(string json,IReadOnlySet<Guid> inPlan)
 {
  var node=JsonNode.Parse(json)!;
  void Visit(JsonNode? n){if(n is JsonObject obj){foreach(var key in obj.Select(p=>p.Key).ToArray()){var value=obj[key];if(key is ("Number" or "OrderNumber" or "VersionId")&&value is JsonValue text&&text.TryGetValue<string>(out _)){obj[key]="allocated-at-save";continue;}if(key=="ContractNumber"&&obj["ContractId"] is JsonValue contractId&&Guid.TryParse(contractId.ToString(),out var id)&&inPlan.Contains(id)){obj[key]="allocated-at-save";continue;}if(IsVersionField(key)&&value is JsonValue number&&number.GetValueKind()==JsonValueKind.Number&&VersionSourceInPlan(obj,key,inPlan)){obj[key]="in-plan";continue;}Visit(value);}}else if(n is JsonArray array)foreach(var item in array)Visit(item);}
  Visit(node);return node;
 }
 internal static string OperationPreviewFingerprint(string json,IReadOnlySet<Guid> inPlan)=>Hash(OperationPreviewNormalized(json,inPlan));
 static bool IsVersionField(string key)=>key=="Version"||key.EndsWith("Version",StringComparison.Ordinal);
 static bool VersionSourceInPlan(JsonObject obj,string key,IReadOnlySet<Guid> inPlan)
 {
  var idKey=key switch{"OrderVersion"=>"OrderId","CustomerVersion"=>"CustomerId","LoanVersion"=>"LoanId","SpecificationVersion"=>"SpecificationId","ProductVersion"=>"ProductId","ShipmentVersion"=>"ShipmentId","ContractVersion"=>"ContractId",_=>"Id"};
  return obj[idKey] is JsonValue value&&Guid.TryParse(value.ToString(),out var id)&&inPlan.Contains(id);
 }
 internal static IReadOnlyList<string> PreviewDifferences(string expected,string actual,IReadOnlySet<Guid> inPlan,int maximum=6)
 {
  var left=OperationPreviewNormalized(expected,inPlan);var right=OperationPreviewNormalized(actual,inPlan);var list=new List<string>();
  void Walk(JsonNode? a,JsonNode? b,string path){
   if(list.Count>=maximum)return;
   if(a is JsonObject ao&&b is JsonObject bo){
    foreach(var key in ao.Select(p=>p.Key).Union(bo.Select(p=>p.Key)).Order(StringComparer.Ordinal)){Walk(ao[key],bo[key],path+"."+key);if(list.Count>=maximum)return;}
   }else if(a is JsonArray aa&&b is JsonArray ba){for(var i=0;i<Math.Max(aa.Count,ba.Count);i++){Walk(i<aa.Count?aa[i]:null,i<ba.Count?ba[i]:null,path+"["+i+"]");if(list.Count>=maximum)return;}}
   else if(!JsonNode.DeepEquals(a,b)){var before=a?.ToJsonString()??"null";var after=b?.ToJsonString()??"null";list.Add(path+": "+(before.Length>80?before[..80]+"…":before)+" -> "+(after.Length>80?after[..80]+"…":after));}
  }
  Walk(left,right,"$");return list;
 }
 static void RememberInPlan(HashSet<Guid> inPlan,OperationResult output)
 {
  if(output.Id!=Guid.Empty)inPlan.Add(output.Id);
  if(output.Target is { } target)inPlan.Add(target.Id);
  foreach(var related in output.RelatedTargets??[])inPlan.Add(related.Id);
 }
 static T WithStepContext<T>(T ex,AgentOperationStep step,int index,IReadOnlyList<string> unvalidated,string? path=null,IReadOnlyList<string>? differences=null) where T:Exception
 {
  var context=JsonSerializer.SerializeToNode(ex.Data["businessContext"],ContextJson) as JsonObject??new JsonObject();
  context["stepKey"]=step.Key;context["tool"]=step.Tool;context["path"]=path??("$.steps["+index+"].arguments");
  context["unvalidatedSteps"]=JsonSerializer.SerializeToNode(unvalidated);
  if(differences is {Count:>0})context["previewDifferences"]=JsonSerializer.SerializeToNode(differences);
  ex.Data["businessContext"]=context;return ex;
 }
 static async Task<Guid> ConfirmOperations(IWorkspace db,Actor a,AgentProposal parent)=> (await RunOperations(db,a,parent,commit:true)).ResultId;
 sealed record OperationsRun(Guid ResultId,IReadOnlyList<AgentOperationsPrecheckStep> Statuses);
 static async Task<OperationsRun> RunOperations(IWorkspace db,Actor a,AgentProposal parent,bool commit,CancellationToken token=default)
 {
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(parent.PayloadJson)!;var results=new List<AgentOperationStep>();var statuses=new List<AgentOperationsPrecheckStep>();var inPlan=new HashSet<Guid>();
  for(var index=0;index<plan.Steps.Count;index++){
   token.ThrowIfCancellationRequested();var step=plan.Steps[index];var p=step.Proposal;var unvalidated=plan.Steps.Skip(index+1).Select(s=>s.Key).ToArray();BindProposalExecutor(p,a);
   try{
   object preview;
   try{preview=await CurrentOperationPreview(db,a,p);}
   catch(MasterDataConflictException){throw WithStepContext(new RuleViolation("已出现匹配的客户或产品，整组未保存，请重新查询并准备。","operation_conflict"),step,index,unvalidated);}
   catch(RuleViolation ex){throw WithStepContext(ex,step,index,unvalidated);}
   var json=JsonSerializer.Serialize(preview,preview.GetType());
   if(OperationPreviewFingerprint(json,inPlan)!=OperationPreviewFingerprint(p.PreviewJson,inPlan))throw WithStepContext(new RuleViolation("组合操作的来源、版本或明细已变化，整组未保存，请重新准备。","operation_conflict"),step,index,unvalidated,differences:PreviewDifferences(p.PreviewJson,json,inPlan));
   p.PreviewJson=json;p.Hash=p.Operation=="create"?Hash(new{p.Kind,Payload=p.PayloadJson,Preview=json}):Hash(new{p.Kind,p.Operation,Payload=p.PayloadJson,Preview=json});
   Guid id;
   try{id=await SaveProposalWithin(db,a,p,false);}
   catch(ToolArgumentsException ex){throw WithStepContext(new RuleViolation(ex.Message,"invalid_tool_arguments"),step,index,unvalidated);}
   catch(MasterDataConflictException){throw WithStepContext(new RuleViolation("已出现匹配的客户或产品，整组未保存，请重新查询并准备。","operation_conflict"),step,index,unvalidated);}
   catch(RuleViolation ex){throw WithStepContext(ex,step,index,unvalidated);}
   if(id==Guid.Empty)throw WithStepContext(new RuleViolation("组合操作校验失败，整组未保存。","operation_conflict"),step,index,unvalidated);
   if(commit){p.State="confirmed";p.ResultId=id;}
   OperationResult result;
   try{result=await ObserveOperationResult(db,a,a,parent.ConversationId,p,id);}
   catch(RuleViolation ex){throw WithStepContext(ex,step,index,unvalidated);}
   p.ResultNumber=result.Number;results.Add(step with{Proposal=p,ResultVersion=result.Version,OutputJson=JsonSerializer.Serialize(result,ContextJson)});RememberInPlan(inPlan,result);statuses.Add(new(step.Key,step.Tool,"ready"));
   }catch(System.Data.Common.DbException ex){throw WithStepContext(ex,step,index,unvalidated);}
  }
  if(!commit)return new(Guid.Empty,statuses);
  parent.PreviewJson=JsonSerializer.Serialize(new AgentOperationsPlan(results));
  await db.SaveAgentOperationsResultAsync(a,parent.Id,parent.PreviewJson);
  await db.ChangeAgentProposalAsync(a,parent.Id,"confirmed",results[0].ResultId,"已执行 "+results.Count+" 项操作");return new(results[0].ResultId,statuses);
 }
 public async Task<AgentOperationsPrecheck> PrecheckOperationsAsync(Guid conversation,Guid proposalId,string expectedHash,CancellationToken token=default)
 {
  return await run.Write(async(db,a)=>{
   var c=await Access(db,a,conversation);RequireOpen(c);
   var p=(await db.AgentProposalsAsync(a,conversation)).SingleOrDefault(x=>x.Id==proposalId)??throw new RuleViolation("提案不存在。");
   await ValidateProposalAudience(db,a,c,p);
   if(p.Kind!="operations"||p.State!="pending"||p.Hash!=expectedHash||p.ExpiresAt<=DateTime.UtcNow)return new AgentOperationsPrecheck(false,"proposal_conflict","提案已变化或失效，请重新核对。",[]);
   var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!;var copy=JsonSerializer.Deserialize<AgentProposal>(JsonSerializer.Serialize(p))!;
   try{
    var run=await db.PreviewAgentOperationsAsync(a,Guid.Empty,async()=>await RunOperations(db,a,copy,commit:false,token));
    return new AgentOperationsPrecheck(true,null,null,run.Statuses);
   }catch(RuleViolation ex){
    var context=JsonSerializer.SerializeToNode(ex.Data["businessContext"],ContextJson) as JsonObject;
    var key=context?["stepKey"]?.GetValue<string>()??"";var tool=context?["tool"]?.GetValue<string>()??"";
    var differences=context?["previewDifferences"] is JsonArray array?array.Select(n=>n?.GetValue<string>()??"").ToArray():[];
    var failedIndex=Array.FindIndex(plan.Steps.ToArray(),s=>s.Key==key);
    var steps=new List<AgentOperationsPrecheckStep>();
    for(var i=0;i<plan.Steps.Count;i++){
     var s=plan.Steps[i];
     steps.Add(i<failedIndex?new(s.Key,s.Tool,"ready"):i==failedIndex?new(s.Key,s.Tool,"conflict",ex.Code,ex.Message,differences):new(s.Key,s.Tool,"not_checked"));
    }
    return new AgentOperationsPrecheck(false,ex.Code,ex.Message,steps);
   }
  });
 }
 static async Task CheckOperationsProposal(IWorkspace db,Actor viewer,AgentProposal parent,AgentGuard? historyGuard=null,HashSet<string>? unavailable=null)
 {
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(parent.State=="confirmed"?parent.PreviewJson:parent.PayloadJson)!;
  var created=plan.Steps.Where(s=>s.Proposal.Operation is "create" or "convert" or "archive_import").ToDictionary(s=>(s.Proposal.Operation=="convert"?"order":s.Proposal.Kind,s.ResultId),s=>s.Proposal);
  var stagedAttachments=new Dictionary<Guid,AgentProposal>();
  bool Virtual(string kind,Guid id)=>parent.State!="confirmed"&&created.ContainsKey((kind,id));
  async Task<ResourceAccess> VirtualAccess(string kind,Guid id)
  {
   var p=created[(kind,id)];
   Guid? owner;
   if(p.Operation=="convert"){
    var source=JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!.Id;
    owner=created.TryGetValue(("quotation",source),out var quote)?CommercialCreationOwner(quote):(await SalesService.Load(db,viewer,source,false,includeAmounts:false)).OwnerId;
   }else if(p.Operation=="archive_import")owner=JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!.Contract.OwnerId;
   else if(kind=="contract")owner=JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!.OwnerId;
   else if(kind is "quotation" or "order")owner=CommercialCreationOwner(p);
   else owner=null;
   return new(viewer.CompanyId,owner??parent.ExecutorUserId!.Value);
  }
  AgentProposal? currentStep=null;
  async Task Read(string kind,Guid id,bool price=true)
  {
   if(Virtual(kind,id)){
    if(kind is "customer" or "product")MasterDataRead(viewer,kind,parent.ExecutorUserId!.Value,kind=="product"&&price);
    else{
     var access=await VirtualAccess(kind,id);
     viewer.Require(kind+".view",access);
     if(kind is not ("shipment" or "loan")&&price)viewer.Require(kind+".amount.read",access);
    }
    return;
   }
   if(historyGuard is not null&&parent.State=="confirmed"&&kind is "quotation" or "order" or "contract" or "shipment"){
    if(!await HistoryDocument(db,viewer,new(kind,id,"",kind!="shipment"&&price))){unavailable!.Add(kind+"/"+id);if(currentStep?.ResultId==id)currentStep.ResultUnavailable=true;}return;
   }
   if(kind=="customer"){var customer=await db.CustomerAsync(viewer.CompanyId,id)??throw new RuleViolation("客户来源已不存在。");ResourceAuthorization.For("customer",customer.Access).Require(viewer,"customer.view");}
   else if(kind=="product"){viewer.Require("product.view");if(price)viewer.Require("product.price.read");if(await db.ProductAsync(viewer.CompanyId,id,false) is null)throw new RuleViolation("产品来源已不存在。");}
   else if(kind=="contract"){var contract=await ContractService.Load(db,viewer,id,includeAmounts:false);if(price)ResourceAuthorization.For("contract",contract.Access).Require(viewer,"contract.amount.read");}
   else if(kind=="shipment")await ShipmentService.Load(db,viewer,id);
   else if(kind=="loan")await LoanService.Load(db,viewer,id);
   else if(kind is "quotation" or "order"){var d=await SalesService.Load(db,viewer,id,kind=="order",includeAmounts:false);if(price)viewer.Require(kind+".amount.read",d.Access);}
   else throw new RuleViolation("组合操作类型无效。");
  }
  foreach(var step in plan.Steps){var p=step.Proposal;currentStep=p;
   if(p.Kind is "customer" or "product"){if(p.Operation!="create"){var i=JsonSerializer.Deserialize<AgentMaintenanceInput>(p.PayloadJson)!;if(Virtual(p.Kind,i.Id)){await Read(p.Kind,i.Id,p.Operation is "prices" or "specifications");continue;}}await CheckProposalRead(db,viewer,p);continue;}
   if(p.Kind=="customer_activity"){var activity=JsonSerializer.Deserialize<CustomerActivityDraft>(p.PayloadJson)!;if(!Virtual("customer",activity.CustomerId))await ReadCustomerActivityProposal(db,viewer,p);else{CustomerActivityService.RequireInternal(viewer);await Read("customer",activity.CustomerId,false);}continue;}
   if(p.Kind is "file" or "knowledge" or "deletion"&&historyGuard is not null){await CheckHistoricalProposalRead(db,viewer,p,historyGuard,unavailable!);continue;}
   if(p.Kind is "file" or "knowledge" or "category" or "product_brand" or "signing_party" or "product_alias" or "automation"){await CheckProposalRead(db,viewer,p);continue;}
   if(p.Kind is "deletion" or "parameter"||p.Operation=="image"){await CheckProposalRead(db,viewer,p);continue;}
   if(p.Kind=="order"&&p.Operation is "receipt" or "invoice"){
    await CheckProposalRead(db,viewer,p);
    continue;
   }
   if(p.Kind=="contract"&&p.Operation is "receipt" or "invoice"){
    Guid contractId;Guid? attachmentId;
    if(p.Operation=="invoice"){
     var invoice=InvoiceInput(p);contractId=invoice.ContractId;attachmentId=invoice.AttachmentId;
    }else{
     var receipt=ReceiptInput(p);contractId=receipt.ContractId;attachmentId=receipt.AttachmentId;
    }
    if(Virtual("contract",contractId)){
     await Read("contract",contractId);
     if(attachmentId.HasValue)viewer.Require("contract.attachment.read",await VirtualAccess("contract",contractId));
    }else await CheckProposalRead(db,viewer,p);
    continue;
   }
   if(p.Kind=="template"||p.Operation is "service_complete" or "service_reverse"){await CheckProposalRead(db,viewer,p);continue;}
   if(IsDocumentCorrection(p)){
    foreach(var doc in JsonSerializer.Deserialize<DocumentCorrectionPreview>(p.PreviewJson)!.Documents){
     if(Virtual(doc.Kind,doc.Id))await Read(doc.Kind,doc.Id,DocumentCorrectionService.PreviewIncludesAmounts(doc));
     else await DocumentCorrectionService.ReadDocumentPreviewAsync(db,viewer,doc);
    }
    continue;
   }
   if(p.Kind=="loan"){
    if(p.Operation=="create"){var draft=JsonSerializer.Deserialize<LoanDraft>(p.PayloadJson)!;viewer.Require("loan.view");await Read("customer",draft.CustomerId,false);if(draft.ContractId is Guid contractId)await Read("contract",contractId,false);if(p.ResultId is Guid result)await Read("loan",result,false);continue;}
    await CheckProposalRead(db,viewer,p);continue;
   }
   if(parent.State!="confirmed"&&p.Operation=="attachment_replace"){
    var input=JsonSerializer.Deserialize<AgentAttachmentInput>(p.PayloadJson)!;
    // 前项新附件尚未落库，按该项已核验的来源读取；不能把预演回滚当作权限丢失。
    if(stagedAttachments.TryGetValue(input.FileId,out var upload)){
     await AttachmentService.HistoryAvailableWithinAsync(db,viewer,input.AttachmentId);
     await CheckFileAttachmentProposal(db,viewer,upload);continue;
    }
   }
   if(p.Kind is "workitem" or "delivery"||p.Operation is "share" or "comment" or "copy" or "attachment_remove" or "attachment_replace" or "attachment_cleanup" or "attachment_receipt"){await CheckProposalRead(db,viewer,p);continue;}
   if(p.Operation=="archive_import"){
    var input=JsonSerializer.Deserialize<AgentContractArchiveInput>(p.PayloadJson)!;
    await Read("contract",step.ResultId);await Read("customer",input.Contract.CustomerId,false);
    if(parent.State!="confirmed"){viewer.Require("contract.attachment.read",await VirtualAccess("contract",step.ResultId));await ConversationDocumentAccess.ReadAsync(db,viewer,parent.ConversationId,input.FileId,[],data:false);}
    else await CheckProposalRead(db,viewer,p);continue;
   }
   if(p.Operation=="convert"){var i=JsonSerializer.Deserialize<AgentQuoteConversion>(p.PayloadJson)!;await Read("quotation",i.Id);await Read("order",step.ResultId);continue;}
   if(p.Operation=="attachment"){
    var i=JsonSerializer.Deserialize<AgentFileAttachmentInput>(p.PayloadJson)!;
    await Read(i.Kind,i.Id,i.Kind!="shipment"||i.ContainsPrices);
    if(Virtual(i.Kind,i.Id)){
     await AttachmentService.ReadAgentSource(db,viewer,parent.ConversationId,i);
     viewer.Require(i.Kind+".attachment.read",await VirtualAccess(i.Kind,i.Id));
    }else await CheckFileAttachmentProposal(db,viewer,p);
    stagedAttachments[i.AttachmentId]=p;continue;
   }
   if(p.Operation=="action"){var i=JsonSerializer.Deserialize<AgentBusinessAction>(p.PayloadJson)!;await Read(i.Kind,i.Id);continue;}
   if(p.Operation=="update"){
    var target=p.Kind=="contract"?JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!.Id:p.Kind=="shipment"?JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!.Id:JsonSerializer.Deserialize<OrderDraft>(p.PayloadJson)!.Id;
    if(Virtual(p.Kind,target)){await Read(p.Kind,target,p.Kind!="shipment");continue;}
    if(p.Kind is "quotation" or "order")await CheckCommercialUpdateProposal(db,viewer,p);else if(p.Kind=="contract")await CheckContractProposal(db,viewer,p);else if(p.Kind=="shipment")await CheckShipmentProposal(db,viewer,p);else throw new RuleViolation("组合修改类型无效。");continue;
   }
   // 交付资料可引用同批尚未落库的订单，复用组合内对象的权限读取规则。
   if(p.Kind=="order"&&p.Operation=="delivery"){await Read("order",JsonSerializer.Deserialize<AgentOrderDeliveryInput>(p.PayloadJson)!.OrderId);continue;}
   // 其他非新建操作复用各自的读取契约，不能按建单草稿解析。
   if(p.Operation!="create"){await CheckProposalRead(db,viewer,p);continue;}
   await Read(p.Kind,step.ResultId,p.Kind!="shipment");
   if(p.Kind is "quotation" or "order"){
    var d=JsonSerializer.Deserialize<OrderDraft>(p.PayloadJson)!;await Read("customer",d.CustomerId,false);foreach(var line in d.Lines)await Read("product",line.ProductId);
   }else if(p.Kind=="contract"){var d=JsonSerializer.Deserialize<ContractDraft>(p.PayloadJson)!;if(d.IndependentRental){await Read("customer",d.CustomerId,false);foreach(var line in d.Lines??[])await Read("product",line.ProductId,false);}else await Read("order",d.OrderId);}
   else if(p.Kind=="shipment"){var d=JsonSerializer.Deserialize<ShipmentDraft>(p.PayloadJson)!;if(d.OrderId is Guid oid)await Read("order",oid,false);else if(d.LoanId is Guid lid)await Read("loan",lid,false);else{await Read("customer",d.CustomerId,false);foreach(var l in d.Lines)await Read("product",l.ProductId,false);}}
  }
  if(historyGuard is not null&&parent.State=="confirmed")parent.PreviewJson=JsonSerializer.Serialize(plan);
 }
}
