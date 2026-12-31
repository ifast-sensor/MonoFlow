using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using MonoFlow.Web;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 static async Task<WeixinBinding> PairWeixin(Fixture f,WeixinClient client,params object[] input){
  await f.Agent.ConnectWeixinAsync(null,"peer","bot",client.Seal("token"),WeixinClient.DefaultEndpoint,"https://example.test/",client.Seal("123456"));
  var b=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("first",[WxInput(1,"123456"),..input]));
  return (await f.Agent.MyWeixinAsync())!;
 }

 [PostgreSqlFact]public Task Weixin_receive_rolls_back_whole_batch_and_preserves_cursor_while_owner_or_chat_unavailable()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client);var valid=WxBatch("second",WxInput(2,"查询"));
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@UserId",b);
  await WeixinWorker.ReceiveAsync(f.Db,client,b,valid);
  await f.Sql.ExecuteAsync("UPDATE users SET active=true WHERE id=@UserId",b);
  await f.Agent.ArchiveAsync(b.ConversationId);
  await WeixinWorker.ReceiveAsync(f.Db,client,b,valid);await f.Agent.RestoreAsync(b.ConversationId);
  await Assert.ThrowsAsync<InvalidDataException>(()=>WeixinWorker.ReceiveAsync(f.Db,client,b,JsonSerializer.SerializeToElement(new{get_updates_buf="second",msgs="invalid"})));
  await Assert.ThrowsAsync<InvalidDataException>(()=>WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("second",WxInput(2,"查询"),new{message_type=1,from_user_id=b.Peer})));
  Assert.Equal("first",(await f.Agent.MyWeixinAsync())!.Cursor);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id='in/2'"));
  await WeixinWorker.ReceiveAsync(f.Db,client,b,valid);
  Assert.Equal("second",(await f.Agent.MyWeixinAsync())!.Cursor);
  Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.Phase=="input");
 });

 [PostgreSqlFact]public Task Weixin_maintenance_keeps_input_for_retry_and_delayed_answer_orders_later_messages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var failFirst=true;var sent=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   if(failFirst){failFirst=false;throw new HttpRequestException();}sent++;return Task.FromResult(WeixinResponse(new{ret=0}));
  }));var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"第一条"),WxInput(3,"第二条"));
  var brain=new BackgroundBrain();brain.Release.SetResult();
  async Task Deliver(ServiceProvider provider){
   await using var scope=provider.CreateAsyncScope();var sp=scope.ServiceProvider;var user=sp.GetRequiredService<AgentRunUser>();
   var delivery=new WeixinDelivery(f.Db,client,user,sp.GetRequiredService<AgentService>(),sp.GetRequiredService<AgentRunService>(),new WordArtifactRenderer(),new OfficeTemplateRenderer(),sp.GetRequiredService<WeixinCardSummary>());
   await delivery.ProcessAsync(b,(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id))).Where(m=>m.Phase!="welcome").ToArray(),default);
  }
  await using var closed=BackgroundProvider(f,brain,new(f.User));await closed.GetRequiredService<AgentRunService>().QuiesceAsync(default);
  await Deliver(closed);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id='in/2' AND phase='input' AND retry_after>now()"));Assert.True(failFirst);
  Assert.DoesNotContain(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.Phase=="input");
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE external_id='in/2'");
  await using var active=BackgroundProvider(f,brain,new(f.User));
  await Deliver(active);await WaitRun(active.GetRequiredService<AgentRunService>(),b.ConversationId);await Deliver(active);
  Assert.False(failFirst);Assert.Equal(0,sent);
  Assert.DoesNotContain(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.Phase is "input" or "answer");
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE external_id='in/2'");await Deliver(active);
  Assert.Equal(1,sent);Assert.Contains(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),m=>m.ExternalId=="in/3");
 });

 [PostgreSqlFact]public Task Weixin_pruning_keeps_replay_protection_until_unlink()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"已处理"),WxInput(3,"待处理"),WxInput(4,"失败"));
  Assert.Empty(await f.Sql.QueryAsync<string>("SELECT external_id FROM weixin_seen"));
  await f.Sql.ExecuteAsync("""
   UPDATE weixin_messages SET phase=CASE WHEN external_id='in/4' THEN 'failed' ELSE 'done' END,
    completed_at=now()-interval '8 days' WHERE external_id IN ('in/2','in/4') OR phase='welcome'
   """);
  // A receiver may be checking the queue while cleanup starts.
  await using(var tx=await f.Sql.BeginTransactionAsync()){
   await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM weixin_bindings WHERE id=@Id FOR UPDATE",b,tx);
   Assert.Equal(0,await f.Db.RunBusinessAsync(w=>w.PruneWeixinMessagesAsync()).WaitAsync(TimeSpan.FromSeconds(5)));
   await tx.CommitAsync();
  }
  Assert.Equal(3,await f.Db.RunBusinessAsync(w=>w.PruneWeixinMessagesAsync()));
  Assert.Equal(new[]{"in/2","in/4"},await f.Sql.QueryAsync<string>("SELECT external_id FROM weixin_seen ORDER BY external_id"));
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("replay",WxInput(2,"已处理"),WxInput(3,"待处理"),WxInput(4,"失败")));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id IN ('in/2','in/4')"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id='in/3' AND phase='input'"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id='in/1' AND completed_at IS NOT NULL"));
  await f.Agent.DisconnectWeixinAsync(b.Generation);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_seen WHERE binding_id=@Id",b));
 });

 [PostgreSqlFact]public Task Weixin_seen_upgrade_preserves_previously_pruned_inbound_keys()=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client,WxInput(2,"仍在队列"));
  await f.Sql.ExecuteAsync("""
   ALTER TABLE weixin_messages DROP CONSTRAINT weixin_messages_binding_id_external_id_key;
   DELETE FROM schemaversions WHERE scriptname LIKE '%.20261127_004_weixin_seen.sql';
   INSERT INTO weixin_seen SELECT binding_id,external_id FROM weixin_messages;
   INSERT INTO weixin_seen VALUES (@Id,'in/old'),(@Id,'receipt/old')
   """,b);
  await f.Db.MigrateAsync();
  Assert.Equal(new[]{"in/old"},await f.Sql.QueryAsync<string>("SELECT external_id FROM weixin_seen"));
  await f.Db.RunBusinessAsync(async w=>{
   Assert.False(await w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,"in/old","","input",null)));
   Assert.False(await w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,"in/2","","input",null)));
   var receipt=new WeixinMessage(Guid.NewGuid(),b.Id,"receipt/new","","receipt",null);
   Assert.True(await w.AddWeixinMessageAsync(receipt));
   Assert.False(await w.AddWeixinMessageAsync(receipt with {Id=Guid.NewGuid()}));return true;
  });
 });

 [PostgreSqlFact]public Task Weixin_unlink_cancels_only_the_matching_generation_and_waits_for_run_exit()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var b=await PairWeixin(f,client);var other=await f.Agent.CreateAsync();var brain=new BackgroundBrain();
  await using var provider=BackgroundProvider(f,brain,new(f.User));var runs=provider.GetRequiredService<AgentRunService>();
  try{
   await runs.SendAsync(new(b.UserId,0){SessionId=b.Generation,WeixinGeneration=b.Generation},b.ConversationId,new(Guid.NewGuid(),"微信",true,b.UserId,[]),false);
   await runs.SendAsync(new(b.UserId,f.SessionVersion){ExpiresAt=DateTimeOffset.UtcNow.AddHours(1)},other,new(Guid.NewGuid(),"网页",true,b.UserId,[]),false);
   await Assert.ThrowsAsync<RuleViolation>(()=>runs.DisconnectWeixinAsync(f.Agent,b with{Generation=Guid.NewGuid()}));
   Assert.True(runs.IsRunning(b.ConversationId));
   await runs.DisconnectWeixinAsync(f.Agent,b).WaitAsync(TimeSpan.FromSeconds(10));
   Assert.False(runs.IsRunning(b.ConversationId));Assert.True(runs.IsRunning(other));Assert.Null(await f.Agent.MyWeixinAsync());
  }finally{brain.Release.TrySetResult();await WaitRun(runs,other);}
 });

 sealed class StalledMediaStream:MemoryStream
 {
  public TaskCompletionSource Reading{get;}=new(TaskCreationOptions.RunContinuationsAsynchronously);
  public override bool CanSeek=>false;
  public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)=>ReadAsync(buffer.AsMemory(offset,count),token).AsTask();
  public override async ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default){
   Reading.TrySetResult();
   await Task.Delay(Timeout.Infinite,token);
   return 0;
  }
 }
 [Fact]public async Task Weixin_media_caller_cancellation_stops_body_read_with_http_timeout_disabled(){
  using var stalled=new StalledMediaStream();
  using var http=new HttpClient(new WeixinHttp((_,_)=>Task.FromResult(new HttpResponseMessage{Content=new StreamContent(stalled)}))){Timeout=Timeout.InfiniteTimeSpan};
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  using var stop=new CancellationTokenSource();
  var download=client.FilesAsync(JsonSerializer.SerializeToElement(WxFile(2,new byte[16])),Guid.NewGuid(),stop.Token);
  await stalled.Reading.Task.WaitAsync(TimeSpan.FromSeconds(5));
  stop.Cancel();
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>download.WaitAsync(TimeSpan.FromSeconds(5)));
  Assert.False(stalled.CanRead);
 }

 sealed class InterruptedRead(IOException failure):MemoryStream(new byte[64])
 {
  public override Task<int> ReadAsync(byte[] buffer,int offset,int count,CancellationToken token)
   =>ReadAsync(buffer.AsMemory(offset,count),token).AsTask();
  public override ValueTask<int> ReadAsync(Memory<byte> buffer,CancellationToken token=default)
   =>Position==Length?throw failure:ValueTask.FromResult(base.Read(buffer.Span));
 }
 [Fact]public async Task Weixin_media_read_error_is_translated_only_for_the_network_source(){
  var failure=new IOException("read interrupted");
  using var local=new InterruptedRead(failure);
  Assert.Same(failure,await Assert.ThrowsAsync<IOException>(()=>FileUploadStaging.StageBoundedAsync("local.txt",local.ReadAsync,128,default)));
  using var http=new HttpClient(new WeixinHttp((_,_)=>Task.FromResult(new HttpResponseMessage{Content=new StreamContent(new InterruptedRead(failure))})));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var message=JsonSerializer.SerializeToElement(WxFile(2,new byte[16]));
  var error=await Assert.ThrowsAsync<HttpRequestException>(()=>client.FilesAsync(message,Guid.NewGuid(),default));
  Assert.Same(failure,error.InnerException);
 }

 [PostgreSqlFact]public Task Weixin_media_stalled_after_headers_releases_stream_and_retries_same_message()
  =>VerifyMediaRetry(new StalledMediaStream(),"media/timeout");
 [PostgreSqlFact]public Task Weixin_media_truncated_body_releases_stream_and_retries_same_message()
  =>VerifyMediaRetry(new InterruptedRead(new HttpIOException(HttpRequestError.ResponseEnded,"truncated")),"media/network");

 static Task VerifyMediaRetry(Stream interrupted,string failure)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var aes=Aes.Create();aes.Key=RandomNumberGenerator.GetBytes(16);
  var attempts=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   HttpContent body=++attempts==1?new StreamContent(interrupted):new ByteArrayContent(aes.EncryptEcb(new byte[32],PaddingMode.PKCS7));
   return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=body});
  })){Timeout=TimeSpan.FromMilliseconds(300)};
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client,WxFile(2,aes.Key));
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  using var stop=new CancellationTokenSource(TimeSpan.FromSeconds(10));
  await DeliverWeixin(f,provider,client,binding,media:true,ct:stop.Token);
  Assert.False(interrupted.CanRead);
  Assert.Equal(failure,await f.Sql.ExecuteScalarAsync<string>("SELECT failure FROM weixin_messages WHERE external_id='in/2'"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE external_id='in/2' AND phase='media' AND failures=1 AND retry_after>now()"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_media_chunks"));
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE external_id='in/2'");
  await DeliverWeixin(f,provider,client,binding,media:true,ct:stop.Token);
  Assert.Equal(2,attempts);
  Assert.Equal("input",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/2'"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_media_chunks"));
 });

 [PostgreSqlFact]public Task Weixin_media_repeated_disconnects_notify_once_and_release_next_input()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var notices=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   if(req.Method==HttpMethod.Get)return Task.FromResult(new HttpResponseMessage{Content=new StreamContent(new InterruptedRead(new IOException("reset")))});
   notices++;
   return Task.FromResult(WeixinResponse(new{ret=0}));
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client,WxFile(2,new byte[16]),WxInput(3,"下一条"));
  await CloseWeixinWindow(f,2,seconds:20);await CloseWeixinWindow(f,3);
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));
  for(int attempt=1;attempt<=5;attempt++){
   await DeliverWeixin(f,provider,client,binding,media:true);
   Assert.DoesNotContain(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.ExternalId=="in/3");
   if(attempt==5)break;
   Assert.Equal(attempt,await f.Sql.ExecuteScalarAsync<int>("SELECT failures FROM weixin_messages WHERE external_id='in/2' AND phase='media' AND retry_after>now()"));
   await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE external_id='in/2'");
  }
  Assert.Equal("notice",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/2'"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_media_chunks"));
  await DeliverWeixin(f,provider,client,binding);
  Assert.Equal(1,notices);
  Assert.Equal("failed",await f.Sql.ExecuteScalarAsync<string>("SELECT phase FROM weixin_messages WHERE external_id='in/2'"));
  Assert.Contains(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.ExternalId=="in/3");
 });

 [Fact]public async Task Weixin_inbound_files_are_disk_backed_with_bounded_streaming_and_cleanup(){
  using var aes=Aes.Create();var key=RandomNumberGenerator.GetBytes(16);aes.Key=key;
  var encrypted=aes.EncryptEcb(new byte[32],PaddingMode.PKCS7);var calls=0;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   var content=new ByteArrayContent(encrypted);if(++calls==3)content.Headers.ContentLength=WeixinClient.MessageBytes;
   return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK){Content=content});
  }));var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var file=new{file_item=new{file_name="附件.txt",media=new{encrypt_query_param="media",aes_key=Convert.ToBase64String(key)}}};
  var turn=Guid.NewGuid();string path;
  using(var staged=await client.FilesAsync(JsonSerializer.SerializeToElement(new{item_list=new[]{file}}),turn,default)){
   using var stream=Assert.IsType<FileStream>(Assert.Single(staged.Uploads).OpenRead());path=stream.Name;Assert.Equal(32,stream.Length);Assert.True(File.Exists(path));
  }
  Assert.False(File.Exists(path));
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>client.FilesAsync(JsonSerializer.SerializeToElement(new{item_list=new[]{file,file}}),turn,default));
  Assert.Contains("合计",error.Message);
  using var oversized=new MemoryStream(new byte[33]);
  var size=await Assert.ThrowsAsync<RuleViolation>(()=>FileUploadStaging.StageBoundedAsync("附件.txt",oversized.ReadAsync,32,default));Assert.Equal("upload_size_limit",size.Code);
 }
}
