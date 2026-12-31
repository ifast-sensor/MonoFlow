using System.Text;
using System.Text.Json;
namespace MonoFlow.Application;

// 仅在一次运行内比较工具原始回执，不保存正文，不根据模型思考或用户措辞判断进展。
internal sealed class AgentReadProgress
{
 internal const string Reminder="[查询进展] 连续两轮只读查询都返回了本次已见的结果。请依据现有证据推进或作答。若仍有关键歧义，直接询问缺失信息；如需核实新事实或权限、版本，仍可查询。不得据此推定授权或操作成功。";
 readonly HashSet<(string Tool,int Result)> seen=[];
 int repeats;
 bool read,advanced,reset;

 internal void Observe(AgentTool tool,string result)
 {
  if(tool.Effect!=AgentToolEffect.Read){Reset();return;}
  var fingerprint=Fingerprint(result);
  lock(seen){
   read=true;
   advanced|=seen.Add((tool.Name,fingerprint));
  }
 }

 internal void Reset(){lock(seen)reset=true;}

 // 一轮可以并行调用多个工具。任一结果有变化就算有进展，每段连续重复只提醒一次。
 internal bool EndRound()
 {
  lock(seen){
   if(reset)seen.Clear();
   repeats=read&&!advanced&&!reset?repeats+1:0;
   read=advanced=reset=false;
   return repeats==2;
  }
 }

 static int Fingerprint(string result)
 {
  if(!result.Contains("\"observedAt\"",StringComparison.Ordinal))return result.GetHashCode(StringComparison.Ordinal);
  // 只略过框架查询时间，保留页码、版本、业务日期及正文，含批量子结果。
  var bytes=Encoding.UTF8.GetBytes(result);
  var reader=new Utf8JsonReader(bytes);
  var hash=new HashCode();var start=0;
  while(reader.Read()){
   if(reader.TokenType!=JsonTokenType.PropertyName||!reader.ValueTextEquals("observedAt"u8))continue;
   if(!reader.Read()||reader.TokenType!=JsonTokenType.String||!reader.TryGetDateTime(out _))continue;
   hash.AddBytes(bytes.AsSpan(start,(int)reader.TokenStartIndex-start));
   start=(int)reader.BytesConsumed;
  }
  hash.AddBytes(bytes.AsSpan(start));
  return hash.ToHashCode();
 }
}
