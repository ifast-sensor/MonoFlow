namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static readonly AgentTool PresentationTool=new("set_conversation_presentation","可选：设置简短会话标题；兼容附带一条后续请求建议。建议优先随最终答复的 next-request 元数据返回，不为建议单独调用本工具。不结束答复，不改变业务状态。",System.Text.Json.JsonSerializer.SerializeToElement(new{type="object",additionalProperties=false,properties=new{title=new{type="string",maxLength=80},suggestions=new{type="array",maxItems=1,items=new{type="string",maxLength=100}}},required=Array.Empty<string>()}));
 sealed record ConversationPresentation(string Title,IReadOnlyList<string> Suggestions);
 static ConversationPresentation ReadPresentation(AgentCall call)
 {
  using var json=System.Text.Json.JsonDocument.Parse(call.Arguments);var args=json.RootElement;CheckOptional(args,[],"title","suggestions");
  var title=args.TryGetProperty("title",out var text)?ReadText(text,"$.title").Trim():"";if(title.Length>80||title.Any(char.IsControl))throw new ToolArgumentsException("$.title");
  return new(title,args.TryGetProperty("suggestions",out var suggestions)?ConversationSuggestions.Parse(suggestions.GetRawText()):[]);
 }
 // 观察记录只写小易自己的表：不占用公司销售锁，业务写入不会被模型回包拖住。
 Task<bool> RecordResponseObservation(Guid conversation,Guid turn,int round,Guid version,ModelObservation observation,string tool)=>run.AgentWrite(async(db,a)=>{await Running(db,a,conversation,turn);await db.RecordModelObservationAsync(a,turn,round,version,observation,tool);return true;});
 Task<bool> RecordInterruptedResponse(Guid conversation,Guid turn,int round,Guid version,ModelObservation observation,string status)
  =>run.AgentWrite(async(db,a)=>{await Access(db,a,conversation);await db.RecordModelObservationAsync(a,turn,round,version,observation with{Status=status},observation.ToolError?.Tool??"");return true;});
 // Cancellation may have passed the turn deadline; metadata still belongs to the
 // authorized conversation and must not be discarded merely because work stopped.
 Task<bool> RecordAuxiliaryObservation(Guid conversation,Guid turn,int round,Guid version,ModelObservation observation)=>run.AgentWrite(async(db,a)=>{await Access(db,a,conversation);await db.RecordModelObservationAsync(a,turn,round,version,observation,"");return true;});
}
