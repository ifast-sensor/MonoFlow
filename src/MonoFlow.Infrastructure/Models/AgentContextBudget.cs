using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using MonoFlow.Application;
namespace MonoFlow.Infrastructure;
// 估算请求 Token，并按当前模型的实际用量校准；不把 JSON 转义长度当作窗口大小。
public sealed class AgentTokenCounter(ILogger<AgentTokenCounter>? logger=null):IAgentTokenCounter
{
 static readonly JsonSerializerOptions Json=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
 readonly ConcurrentDictionary<string,Samples> samples=new();
 readonly ConcurrentDictionary<string,int> parts=new();
 // 同一请求会被 Prepare、传输前检查和用量校准各算一次；按内容摘要复用 baseline，避免整包重复分词。
 readonly ConcurrentDictionary<string,(int Baseline,int Messages,int Tools)> baselines=new();
 sealed class Samples
 {
  readonly Queue<double> ratios=new();
  public bool Add(double ratio){lock(ratios){var spike=ratios.Count>=3&&ratio>ratios.OrderDescending().ElementAt(1)*1.5;ratios.Enqueue(ratio);while(ratios.Count>8)ratios.Dequeue();return spike;}}
  public double Factor(bool qwen){lock(ratios){
   // 最新高用量立即生效；后续继续提高估算须有两个样本支持，避免一次异常触发反复压缩。
   var high=ratios.Count==0?1:ratios.Count<3?ratios.Max():Math.Max(ratios.Last(),ratios.OrderDescending().ElementAt(1));
   return ratios.Count<3||qwen?Math.Max(1,high*1.2):Math.Max(.25,high*1.2);
  }}
 }
 static string Encode(IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)=>JsonSerializer.Serialize(new{messages,tools},Json);
 static string Key(ModelConnection c,string encoded,int tools)
 {
  // 隔离公司、模型修订、端点及请求形态，防止不同来源的统计互相影响。
  var cjk=encoded.Count(ch=>ch is >= '\u3400' and <= '\u9fff');var language=cjk*10>encoded.Length?"cjk":"other";
  return $"{c.CompanyId}/{c.VersionId}/{c.BaseUrl}/{c.Model}/{c.ApiFormat}/{(tools>0?"tools":"text")}/{language}";
 }
 (int Baseline,string SampleKey) Baseline(ModelConnection c,string encoded,int messages,int tools)
 {
  var digest=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(c.Model+"\n"+encoded)));var key=Key(c,encoded,tools);
  if(baselines.TryGetValue(digest,out var cached)&&cached.Messages==messages&&cached.Tools==tools)return(cached.Baseline,key);
  var baseline=AgentContextBudget.Estimate(c.Model,encoded,messages,tools);
  if(baselines.Count>=256)baselines.Clear();baselines.TryAdd(digest,(baseline,messages,tools));
  return(baseline,key);
 }
 // 基础估算加上用量校准和安全余量，供请求预检及压缩判断共用。
 public int Count(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)
 {
  var encoded=Encode(messages,tools);var (baseline,key)=Baseline(c,encoded,messages.Count,tools.Count);
  if(encoded.Contains("\"image_url\"",StringComparison.Ordinal))return baseline;
  var factor=samples.TryGetValue(key,out var sample)?sample.Factor(c.Model.StartsWith("qwen",StringComparison.OrdinalIgnoreCase)):1;
  return (int)Math.Min(int.MaxValue,Math.Ceiling(baseline*factor));
 }
 // 只缓存内容哈希和基础计数，不缓存正文；校准系数每次读取，避免旧用量掩盖容量变化。
 public int CountForCompaction(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools)
 {
  var qwen=c.Model.StartsWith("qwen",StringComparison.OrdinalIgnoreCase);long total=32;var length=0;var cjk=0;
  foreach(var item in messages.Concat<object>(tools)){
   var encoded=JsonSerializer.Serialize(item,Json);
   if(encoded.Contains("\"image_url\"",StringComparison.Ordinal))return Count(c,messages,tools);
   length+=encoded.Length;cjk+=encoded.Count(ch=>ch is >= '\u3400' and <= '\u9fff');
   var key=(qwen?"q/":"b/")+Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(encoded)));
   if(!parts.TryGetValue(key,out var count)){
    count=qwen?KnowledgeChunker.Count(encoded):Encoding.UTF8.GetByteCount(encoded);
    if(parts.Count>=8192)parts.Clear();parts.TryAdd(key,count);
   }
   total+=count+20; // 每段边界和协议开销略保守，完整请求仍在传输前校验。
  }
  var sampleKey=$"{c.CompanyId}/{c.VersionId}/{c.BaseUrl}/{c.Model}/{c.ApiFormat}/{(tools.Count>0?"tools":"text")}/{(cjk*10>length?"cjk":"other")}";
  var factor=samples.TryGetValue(sampleKey,out var sample)?sample.Factor(qwen):1;
  return (int)Math.Min(int.MaxValue,Math.Ceiling(total*factor));
 }
 // 记录供应商实际输入用量；无效统计和视觉请求不参与文字用量校准。
 public void Observe(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,long promptTokens)
 {
  if(promptTokens<=0||promptTokens>int.MaxValue)return;var encoded=Encode(messages,tools);
  if(encoded.Contains("\"image_url\"",StringComparison.Ordinal))return;
  var (baseline,key)=Baseline(c,encoded,messages.Count,tools.Count);if(baseline<=0)return;
  if(samples.Count>=512)samples.Clear();var sample=samples.GetOrAdd(key,_=>new());var ratio=(double)promptTokens/baseline;
  if(sample.Add(ratio))logger?.LogWarning("Agent token usage spike: model={Model}, baseline={Baseline}, measured={Measured}, ratio={Ratio:F2}, factor={Factor:F2}, messages={Messages}, tools={Tools}",c.Model,baseline,promptTokens,ratio,sample.Factor(c.Model.StartsWith("qwen",StringComparison.OrdinalIgnoreCase)),messages.Count,tools.Count);
 }
}
// Qwen 复用本地分词器，其他模型先作保守估算，再由实际用量校准。
public static class AgentContextBudget
{
 public static int Estimate(string model,string unicodeJson,int messages,int tools)
 {
  var imageBudget=0;
  if(unicodeJson.Contains("\"image_url\"",StringComparison.Ordinal)){
   var request=JsonNode.Parse(unicodeJson);void Images(JsonNode? node){
    if(node is JsonObject o){if(o["type"] is JsonValue value&&value.TryGetValue<string>(out var type)&&type=="image_url"&&o["image_url"] is JsonObject image){image["url"]="[page image]";imageBudget=checked(imageBudget+32768);return;}foreach(var pair in o)Images(pair.Value);}
    else if(node is JsonArray array)foreach(var child in array)Images(child);
   }
   // 图片 Base64 不按文字计数，每页另留视觉预算，实际消耗仍以供应商统计为准。
   Images(request);unicodeJson=request!.ToJsonString(new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping});
  }
  var content=model.StartsWith("qwen",StringComparison.OrdinalIgnoreCase)?KnowledgeChunker.Count(unicodeJson):Encoding.UTF8.GetByteCount(unicodeJson);
  return checked(content+messages*16+tools*16+imageBudget);
 }
}
