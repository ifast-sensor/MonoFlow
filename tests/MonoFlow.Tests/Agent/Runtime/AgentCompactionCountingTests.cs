using System.Diagnostics;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Infrastructure;
using Xunit;
using Xunit.Abstractions;
namespace MonoFlow.Tests;

public sealed class AgentCompactionCountingTests(ITestOutputHelper output)
{
 static ModelConnection Connection()=>new(){CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.invalid",Model="qwen3.8-flash",Ciphertext="unused",ContextWindow=400000};
 [Fact]public void Cached_counts_follow_changed_content_tools_and_usage_calibration()
 {
  var c=Connection();var counter=new AgentTokenCounter();object[] input=[new{role="user",content="核对现有型号的规格及交付数量。"}];
  var first=counter.CountForCompaction(c,input,[]);Assert.Equal(first,counter.CountForCompaction(c,input,[]));
  object[] changed=[new{role="user",content=string.Concat(Enumerable.Repeat("新增型号信息与数量，",100))}];
  Assert.True(counter.CountForCompaction(c,changed,[])>first);
  AgentTool[] tools=[new("read_products",new string('x',500),JsonSerializer.SerializeToElement(new{type="object"}))];
  Assert.True(counter.CountForCompaction(c,input,tools)>first);
  var exact=counter.Count(c,input,[]);counter.Observe(c,input,[],exact*2);Assert.True(counter.CountForCompaction(c,input,[])>=first*2);
  var fresh=Connection();Assert.Equal(first,counter.CountForCompaction(fresh,input,[]));
 }
 [Fact]public void Long_history_counting_reuses_unchanged_parts_during_truncation()
 {
  var c=Connection();var counter=new AgentTokenCounter();
  var repeats=Environment.GetEnvironmentVariable("MONOFLOW_CONTEXT_BENCHMARK")=="1"?320:12;
  object[] history=Enumerable.Range(0,repeats).Select(i=>(object)new{role=i%2==0?"user":"assistant",content=$"记录 {i}："+string.Concat(Enumerable.Repeat("客户产品订单合同价格与付款约定，来源为合同附件，需要确认后保存。",60))}).ToArray();
  // 两种路径使用同一批逐步裁剪的历史；计时只报告，不把机器速度写成正确性断言。
  var count=counter.Count(c,history,[]);var estimated=counter.CountForCompaction(c,history,[]);Assert.InRange(estimated,count,(int)(count*1.15)+64);
  var watch=Stopwatch.StartNew();for(var i=0;i<10;i++)counter.Count(c,history.Skip(i).ToArray(),[]);var full=watch.ElapsedMilliseconds;
  watch.Restart();for(var i=0;i<10;i++)counter.CountForCompaction(c,history.Skip(i).ToArray(),[]);var cached=watch.ElapsedMilliseconds;
  output.WriteLine(JsonSerializer.Serialize(new{inputTokens=count,messages=history.Length,checks=10,fullMs=full,cachedMs=cached}));
 }
}
