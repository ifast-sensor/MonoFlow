using System.Globalization;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public static class AgentProgressHeading
{
 // 新旧事件共用同一显示入口；业务值不参与翻译，也不当作 HTML 渲染。
 public static string ToolTitle(AgentProgressEvent item,Func<string,string> translate)
 {
  var label=item.Text is "查找业务单据" or "核对单据详情" or "准备并核对业务提案" or "处理当前操作"?AgentProgressTitles.Label(item.Tool):item.Text;
  return translate(label)+(item.TitleDetail is {} detail?" · "+string.Format(CultureInfo.InvariantCulture,translate(detail.Key),detail.Values.Cast<object>().ToArray()):"");
 }
 internal static AgentProgressEvent WithResult(AgentProgressEvent start,AgentProgressEvent? end)=>end?.TitleDetail is {} detail?start with{TitleDetail=detail}:start;
 // 阶段标题取已发生的主要动作，无须另调模型生成标题。
 public static string StageTitle(AgentTurn turn,int number,IReadOnlyList<AgentProgressEvent> events,Func<string,string> translate)
 {
  var calls=events.Where(e=>e.Kind=="tool_started").Select(start=>WithResult(start,events.LastOrDefault(end=>end.Kind=="tool_completed"&&end.TurnId==start.TurnId&&CallKey(end)==CallKey(start)&&end.Tool==start.Tool))).ToArray();
  var business=calls.Where(e=>!AgentToolCatalog.AlwaysAvailable(e.Tool)).ToArray();
  var primary=business.LastOrDefault(e=>e.Tool.StartsWith("prepare_",StringComparison.Ordinal)||e.Tool.StartsWith("edit_",StringComparison.Ordinal)||e.Tool is "generate_document_output" or "render_artifact")??business.FirstOrDefault()??calls.FirstOrDefault();
  var action=primary is not null?ToolTitle(primary,translate):translate(turn.ContinuationProposalId.HasValue?"接续处理":"处理当前请求");
  return string.Format(CultureInfo.InvariantCulture,translate("第 {0} 阶段 · {1}"),number,action);
 }
 public sealed record State(string Title,string Source,bool Processing=false,bool Thinking=false);
 public static string Text(IReadOnlyList<AgentProgressEvent> events,bool running,bool failed,bool streaming,Func<string,string> translate,bool pendingConfirmation=false,Guid? currentTurnId=null)
  =>Resolve(events,running,failed,streaming,translate,pendingConfirmation,currentTurnId).Title;
 // 群聊未表态前不展示推理正文；等待 provider 时保留“先看看要不要接话”，模型开始思考或整理上下文后显示真实阶段。
 public static string GroupAttention(IReadOnlyList<AgentProgressEvent> events,Func<string,string> translate,Guid currentTurnId)
  =>Resolve(events,true,false,false,translate,currentTurnId:currentTurnId,waitingTitle:"先看看要不要接话…").Title;
 public static State Resolve(IReadOnlyList<AgentProgressEvent> events,bool running,bool failed,bool streaming,Func<string,string> translate,bool pendingConfirmation=false,Guid? currentTurnId=null,string waitingTitle="正在看…")
 {
  if(currentTurnId.HasValue)events=events.Where(e=>e.TurnId==currentTurnId.Value).ToArray();
  State Stage(string title,string source="模型",bool thinking=false)=>new(translate(title),source,true,thinking);
  if(failed||events.Any(e=>e.Kind is "failed" or "budget"))return new(translate("这轮没完成"),"");
  if(pendingConfirmation)return new(translate("等待你确认"),"确认");
  if(!running||events.Any(e=>e.Kind=="completed"))return new(translate("已完成"),"");
  if(streaming)return Stage("正在写答复…");
  var lastModel=events.LastOrDefault(e=>e.Kind is "model" or "compacting");
  var lastCall=events.LastOrDefault(e=>e.Kind=="tool_started");
  // A buffered reasoning snapshot can arrive after business execution. It belongs to the
  // preceding model request and must not restart its thinking animation.
  var reasoningActive=lastCall is null||lastModel is not null&&lastModel.Sequence>lastCall.Sequence;
  var latest=events.LastOrDefault(e=>e.Kind is "started" or "model" or "compacting" or "tool_started" or "tool_completed" or "proposal" or "document_progress"||e.Kind=="reasoning"&&reasoningActive||e.Kind=="native_tool"&&e.Tool!="web_citation");
  if(latest is null)return Stage(waitingTitle);
  string EventText(AgentProgressEvent e)=>e.Kind is "tool_started" or "tool_completed"?ToolTitle(e,translate):e.Kind=="document_progress"?string.Format(CultureInfo.InvariantCulture,translate("读取附件：{0}/{1} 页"),e.Page,e.Total):translate(e.Kind=="native_tool"?e.Tool switch{"web_search"=>"正在搜索互联网","web_read"=>"读取公开网页",_=>e.Text}:e.Text);
  var open=OpenCalls(events);
  if(open.Length>0)
  {
   var label=EventText(latest.Kind=="document_progress"?latest:open[0]);
   return new(open.Length>1?string.Format(CultureInfo.InvariantCulture,translate("{0} 等 {1} 项进行中"),label,open.Length):label,"工具",true);
  }
  if(latest.Kind=="reasoning"||latest.Kind=="model"&&latest.Text=="模型正在思考")return Stage("正在思考…",thinking:true);
  if(latest.Kind=="started")return Stage("正在准备…","");
  if(latest.Kind=="compacting")return Stage("正在梳理前文…");
  if(latest.Kind=="model")return latest.Text switch{
   "等待模型响应"=>Stage(waitingTitle),
   "正在准备模型请求"=>Stage("正在整理当前情况…"),
   "正在读取会话上下文"=>Stage("正在查看已有记录…"),
   "正在组织回复或选择工具"=>events.LastOrDefault(e=>e.Kind=="tool_completed") is {TitleDetail:not null} result?new(string.Format(CultureInfo.InvariantCulture,translate("正在核对结果：{0}"),ToolTitle(result,translate)),"模型",true):Stage(events.Any(e=>e.Kind=="tool_completed")?"正在核对结果…":waitingTitle),
   "正在准备工具调用"=>Stage("正在准备下一步…"),
   "模型已响应"=>Stage("正在整理答复…"),
   _=>Stage(latest.Text)};
  return new(EventText(latest),"工具",true);
 }
 // Calls pair by their per-invocation index; rows written before that index existed fall back
 // to the round, which carried the same value for every tool event.
 internal static int? CallKey(AgentProgressEvent e)=>e.CallIndex??e.Round;
 static AgentProgressEvent[] OpenCalls(IReadOnlyList<AgentProgressEvent> events)
 {
  var finished=events.Where(e=>e.Kind=="tool_completed").Select(e=>(e.TurnId,Key:CallKey(e))).ToHashSet();
  var native=events.Where(e=>e.Kind=="native_tool"&&e.Tool!="web_citation").GroupBy(e=>(e.TurnId,e.Round,e.NativeId,e.Tool)).Select(g=>g.MaxBy(e=>e.Sequence)!).Where(e=>e.Status=="running");
  return events.Where(e=>e.Kind=="tool_started"&&!finished.Contains((e.TurnId,CallKey(e)))).Concat(native).OrderBy(e=>e.Sequence).ToArray();
 }
}
