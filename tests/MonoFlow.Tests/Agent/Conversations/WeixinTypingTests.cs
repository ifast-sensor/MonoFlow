using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static readonly TimeSpan TypingTestTimeout=TimeSpan.FromSeconds(10);

 static WeixinBinding TypingBinding(WeixinClient client)
  =>new(Guid.NewGuid(),Guid.NewGuid(),Guid.NewGuid(),"peer","bot",Guid.NewGuid(),client.Seal("token"),
   WeixinClient.DefaultEndpoint,"https://example.test/","","active","",default,0);

 static async Task<JsonElement> TypingBody(HttpRequestMessage request,CancellationToken ct)
 {
  Assert.Equal(HttpMethod.Post,request.Method);
  Assert.Equal("token",request.Headers.Authorization!.Parameter);
  return JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
 }

 [Fact]
 public async Task Weixin_typing_renews_during_overlapping_replies_then_clears_once()
 {
  var statuses=Channel.CreateUnbounded<int>();
  var observed=new ConcurrentQueue<int>();int configs=0;
  using var http=new HttpClient(new WeixinHttp(async(request,ct)=>{
   var body=await TypingBody(request,ct);
   Assert.Equal("peer",body.GetProperty("ilink_user_id").GetString());
   Assert.Equal("MonoFlow/1",body.GetProperty("base_info").GetProperty("bot_agent").GetString());
   if(request.RequestUri!.AbsolutePath=="/ilink/bot/getconfig"){
    Interlocked.Increment(ref configs);
    Assert.Equal("context",body.GetProperty("context_token").GetString());
    return WeixinResponse(new{ret=0,typing_ticket="ticket"});
   }
   Assert.Equal("/ilink/bot/sendtyping",request.RequestUri.AbsolutePath);
   Assert.Equal("ticket",body.GetProperty("typing_ticket").GetString());
   var status=body.GetProperty("status").GetInt32();
   observed.Enqueue(status);statuses.Writer.TryWrite(status);
   return new(HttpStatusCode.OK);
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var typing=new WeixinTyping(TimeSpan.FromMilliseconds(30));
  var binding=TypingBinding(client);
  IDisposable? secondReply=null;
  using var firstReply=typing.Begin(client,binding,"context",default);
  try{
   Assert.Equal(1,await statuses.Reader.ReadAsync().AsTask().WaitAsync(TypingTestTimeout));
   secondReply=typing.Begin(client,binding,"context",default);
   firstReply!.Dispose();
   Assert.Equal(1,await statuses.Reader.ReadAsync().AsTask().WaitAsync(TypingTestTimeout));
   Assert.DoesNotContain(2,observed);
   secondReply!.Dispose();
   using var until=new CancellationTokenSource(TypingTestTimeout);
   while(await statuses.Reader.ReadAsync(until.Token)!=2){}
   Assert.Equal(1,configs);Assert.Single(observed,status=>status==2);Assert.Equal(2,observed.Last());
  }finally{secondReply?.Dispose();await typing.DrainAsync();}
 }

 [Fact]
 public async Task Weixin_typing_clears_with_a_fresh_deadline_after_cancelling_a_start_request()
 {
  var start=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var cleared=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  using var http=new HttpClient(new WeixinHttp(async(request,ct)=>{
   if(request.RequestUri!.AbsolutePath=="/ilink/bot/getconfig")return WeixinResponse(new{ret=0,typing_ticket="ticket"});
   var status=(await TypingBody(request,ct)).GetProperty("status").GetInt32();
   if(status==1){start.TrySetResult();await Task.Delay(Timeout.InfiniteTimeSpan,ct);}
   else if(status==2&&!ct.IsCancellationRequested)cleared.TrySetResult();
   return new(HttpStatusCode.OK);
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var typing=new WeixinTyping();
  using var stopping=new CancellationTokenSource();
  using var capture=typing.Begin(client,TypingBinding(client),"context",stopping.Token);
  try{
   await start.Task.WaitAsync(TypingTestTimeout);
   stopping.Cancel();
   await cleared.Task.WaitAsync(TypingTestTimeout);
  }finally{stopping.Cancel();await typing.DrainAsync();}
 }

 [PostgreSqlFact]
 public Task Weixin_typing_starts_only_for_the_reply_after_download_and_tool_work()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var aes=Aes.Create();aes.Key=RandomNumberGenerator.GetBytes(16);
  var encrypted=aes.EncryptEcb("sample contents"u8.ToArray(),PaddingMode.PKCS7);
  var downloading=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var releaseReply=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var download=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var statuses=Channel.CreateUnbounded<int>();
  var replies=0;
  using var http=new HttpClient(new WeixinHttp(async(request,ct)=>{
   if(request.Method==HttpMethod.Get){
    downloading.TrySetResult();
    await download.Task.WaitAsync(ct);
    return new(HttpStatusCode.OK){Content=new ByteArrayContent(encrypted)};
   }
   switch(request.RequestUri!.AbsolutePath){
    case "/ilink/bot/getconfig":return WeixinResponse(new{ret=0,typing_ticket="ticket"});
    case "/ilink/bot/sendtyping":
     var body=await TypingBody(request,ct);
     statuses.Writer.TryWrite(body.GetProperty("status").GetInt32());
     return new(HttpStatusCode.OK);
    default:
     Assert.Equal("/ilink/bot/sendmessage",request.RequestUri.AbsolutePath);
     Interlocked.Increment(ref replies);await releaseReply.Task.WaitAsync(ct);return WeixinResponse(new{ret=0});
   }
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client,WxFile(2,aes.Key));
  var brain=new LiveInputBrain{Tool=true};
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();
  var typing=new WeixinTyping(TimeSpan.FromMinutes(1));
  Task<int> Status()=>statuses.Reader.ReadAsync().AsTask().WaitAsync(TypingTestTimeout);
  var media=DeliverWeixin(f,provider,client,binding,media:true,typing:typing);
  try{
   await downloading.Task.WaitAsync(TypingTestTimeout);
   Assert.False(statuses.Reader.TryPeek(out _));
   download.TrySetResult();await media;
   await CloseWeixinWindow(f,2);
   await DeliverWeixin(f,provider,client,binding,typing:typing);
   await brain.Started.Task.WaitAsync(TypingTestTimeout);
   await DeliverWeixin(f,provider,client,binding,typing:typing);
   brain.Release.TrySetResult();await WaitRun(runs,binding.ConversationId);
   Assert.True(brain.Requests.Count>=2);
   Assert.False(statuses.Reader.TryPeek(out _));Assert.Equal(0,replies);
   var sending=DeliverWeixin(f,provider,client,binding,typing:typing);
   Assert.Equal(1,await Status());
   releaseReply.TrySetResult();await sending;
   Assert.Equal(2,await Status());Assert.Equal(1,replies);
   Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Turns);
  }finally{
   download.TrySetResult();brain.Release.TrySetResult();releaseReply.TrySetResult();
   await media;await WaitRun(runs,binding.ConversationId);await typing.DrainAsync();
  }
 });

 [PostgreSqlFact]
 public Task Weixin_typing_clears_after_cancelled_and_failed_card_sends()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var statuses=Channel.CreateUnbounded<int>();
  var attempts=Channel.CreateUnbounded<string>();
  var failSend=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  using var http=new HttpClient(new WeixinHttp(async(request,ct)=>{
   if(request.RequestUri!.AbsolutePath=="/ilink/bot/getconfig")return WeixinResponse(new{ret=0,typing_ticket="ticket"});
   var body=await TypingBody(request,ct);
   if(request.RequestUri.AbsolutePath=="/ilink/bot/sendtyping"){
    statuses.Writer.TryWrite(body.GetProperty("status").GetInt32());
    return new(HttpStatusCode.OK);
   }
   Assert.Equal("/ilink/bot/sendmessage",request.RequestUri.AbsolutePath);
   attempts.Writer.TryWrite(body.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!);
   await failSend.Task.WaitAsync(ct);
   return new(HttpStatusCode.ServiceUnavailable);
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client,WxInput(2,"准备报价"));
  await CloseWeixinWindow(f,2);
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  var typing=new WeixinTyping(TimeSpan.FromMinutes(1));
  try{
   await DeliverWeixin(f,provider,client,binding,typing:typing);
   await WaitRun(provider.GetRequiredService<AgentRunService>(),binding.ConversationId);
   Assert.False(statuses.Reader.TryPeek(out _));
   foreach(var cancel in new[]{true,false}){
    using var stop=new CancellationTokenSource(TypingTestTimeout);
    var sending=DeliverWeixin(f,provider,client,binding,typing:typing,ct:stop.Token);
    Assert.Contains("新增报价草稿",await attempts.Reader.ReadAsync(stop.Token));
    Assert.Equal(1,await statuses.Reader.ReadAsync(stop.Token));
    if(cancel){stop.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>sending);}
    else{failSend.TrySetResult();await sending;}
    Assert.Equal(2,await statuses.Reader.ReadAsync().AsTask().WaitAsync(TypingTestTimeout));
   }
  }finally{failSend.TrySetResult();await typing.DrainAsync();}
 });

 [PostgreSqlFact]
 public Task Weixin_typing_endpoint_failure_keeps_message_processing_and_reply_available()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var attempted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
  var replies=0;
  using var http=new HttpClient(new WeixinHttp(async(request,ct)=>{
   if(request.RequestUri!.AbsolutePath=="/ilink/bot/getconfig"){
    attempted.TrySetResult();
    return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
   }
   Assert.Equal("/ilink/bot/sendmessage",request.RequestUri.AbsolutePath);
   Interlocked.Increment(ref replies);
   await attempted.Task.WaitAsync(TypingTestTimeout,ct);return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client,WxInput(2,"核对资料"));
  await CloseWeixinWindow(f,2);
  var brain=new LiveInputBrain();
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  var runs=provider.GetRequiredService<AgentRunService>();
  var typing=new WeixinTyping();
  try{
   await DeliverWeixin(f,provider,client,binding,typing:typing);
   await brain.Started.Task.WaitAsync(TypingTestTimeout);
   Assert.False(attempted.Task.IsCompleted);
   brain.Release.TrySetResult();
   await WaitRun(runs,binding.ConversationId);
   await DeliverWeixin(f,provider,client,binding,typing:typing);
   Assert.Equal(1,replies);
   Assert.Equal("active",(await f.Agent.MyWeixinAsync())!.State);
  }finally{
   brain.Release.TrySetResult();await WaitRun(runs,binding.ConversationId);await typing.DrainAsync();
  }
 });

}
