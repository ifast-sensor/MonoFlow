using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Components;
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
 sealed class WeixinHttp(Func<HttpRequestMessage,CancellationToken,Task<HttpResponseMessage>> handle):HttpMessageHandler{
  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)=>handle(request,ct);
 }
 static HttpResponseMessage WeixinResponse(object value)=>new(HttpStatusCode.OK){Content=JsonContent.Create(value)};
 static object WxInput(int id,string text,string sender="peer",string group="")=>new{message_id=id,message_type=1,from_user_id=sender,group_id=group,context_token="reply-context",item_list=new[]{new{type=1,text_item=new{text}}}};
 static JsonElement WxBatch(string cursor,params object[] messages)=>JsonSerializer.SerializeToElement(new{get_updates_buf=cursor,msgs=messages});
 [PostgreSqlFact]public Task Weixin_pairs_only_the_scanning_user_deduplicates_and_resumes_the_same_chat()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  async Task Bind(Guid? expected,string code)=>await f.Agent.ConnectWeixinAsync(expected,"peer","bot",client.Seal("credential"),WeixinClient.DefaultEndpoint,"https://example.test/",client.Seal(code));
  await Bind(null,"123456");var b=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("a",WxInput(1,"123456","stranger"),WxInput(2,"123456",group:"group"),WxInput(3,"incorrect"),WxInput(3,"incorrect")));
  var next=(await f.Agent.MyWeixinAsync())!;Assert.Equal(1,next.Attempts);Assert.Equal("pairing",next.State);
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("stale",WxInput(4,"123456")));Assert.Equal("a",(await f.Agent.MyWeixinAsync())!.Cursor);
  await WeixinWorker.ReceiveAsync(f.Db,client,next,WxBatch("b",WxInput(4,"123456"),WxInput(5,"查询订单"),WxInput(5,"查询订单")));
  b=(await f.Agent.MyWeixinAsync())!;Assert.Equal("active",b.State);Assert.Equal("",b.Challenge);
  Assert.Equal(new[]{"welcome","input"},(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id))).Select(m=>m.Phase));
  Assert.True(await f.Db.QueryAsync(w=>w.ActiveWeixinAsync(b.Generation,f.User)));
  await f.Db.RunBusinessAsync(async w=>{await w.PauseWeixinAsync(b.Generation);return true;});Assert.False(await f.Db.QueryAsync(w=>w.ActiveWeixinAsync(b.Generation,f.User)));
  await Bind(b.Generation,"000123");var reconnected=(await f.Agent.MyWeixinAsync())!;Assert.Equal(b.ConversationId,reconnected.ConversationId);Assert.NotEqual(b.Generation,reconnected.Generation);Assert.Equal("b",reconnected.Cursor);
  await WeixinWorker.ReceiveAsync(f.Db,client,reconnected,WxBatch("c",WxInput(6,"000123")));Assert.Equal("active",(await f.Agent.MyWeixinAsync())!.State);
  await Assert.ThrowsAsync<RuleViolation>(()=>f.Agent.DisconnectWeixinAsync(b.Generation));await f.Agent.DisconnectWeixinAsync(reconnected.Generation);Assert.Null(await f.Agent.MyWeixinAsync());Assert.Empty(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)));Assert.Equal(b.ConversationId,(await f.Agent.GetAsync(b.ConversationId)).Conversation.Id);
 });
 [PostgreSqlFact]
 public Task Weixin_conversation_keeps_its_name_after_first_message_and_preserves_custom_names_on_upgrade()=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var http=new HttpClient();
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  async Task<string> ListedTitle()=> (await f.Agent.ListAsync()).Single(c=>c.Id==binding.ConversationId).Title;
  Assert.Equal("微信-小易",await ListedTitle());
  f.Model.Mode="text";
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"核对发货清单");
  Assert.Equal("微信-小易",await ListedTitle());

  var colleague=await GroupUser(f,"weixin-title");
  var custom=await PairWeixinNotificationUser(f,client,colleague.Agent,"other-peer");
  await colleague.Agent.RenameAsync(custom.ConversationId,"我的发货助手");
  var ordinary=await f.Agent.CreateAsync();
  await f.Sql.ExecuteAsync("""
   UPDATE agent_conversations SET title='核对发货清单',title_source='generated' WHERE id=@ConversationId;
   DELETE FROM schemaversions WHERE scriptname LIKE '%.20261128_002_weixin_conversation_title.sql'
   """,binding);
  await f.Db.MigrateAsync();
  Assert.Equal("微信-小易",await ListedTitle());
  Assert.Equal("我的发货助手",(await colleague.Agent.GetAsync(custom.ConversationId)).Conversation.Title);
  Assert.Equal("独立对话",(await f.Agent.GetAsync(ordinary)).Conversation.Title);

  await f.Agent.RenameAsync(binding.ConversationId,"我的微信");
  await PauseNotificationBinding(f,binding);
  var reconnected=await ReconnectNotificationBinding(f,client,binding);
  Assert.Equal(binding.ConversationId,reconnected.ConversationId);
  Assert.Equal("我的微信",await ListedTitle());
 });

 [PostgreSqlFact]public Task Weixin_requires_page_confirmation_and_receipt_retry_never_repeats_the_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var sent=new List<(string Id,string Text)>();var failReceipt=true;
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   Assert.Equal("/ilink/bot/sendmessage",req.RequestUri!.AbsolutePath);Assert.Equal("test-token",req.Headers.Authorization!.Parameter);
   var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);var msg=body.GetProperty("msg");var text=msg.GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!;
   Assert.Equal("reply-context",msg.GetProperty("context_token").GetString());sent.Add((msg.GetProperty("client_id").GetString()!,text));
   if(failReceipt&&text.StartsWith("已确认并保存")){failReceipt=false;throw new HttpRequestException();}
   return WeixinResponse(new{ret=0});
  }));var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  await f.Agent.ConnectWeixinAsync(null,"peer","bot",client.Seal("test-token"),WeixinClient.DefaultEndpoint,"https://example.test/",client.Seal("123456"));
  var b=(await f.Agent.MyWeixinAsync())!;await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("a",WxInput(1,"123456"),WxInput(2,"准备报价")));b=(await f.Agent.MyWeixinAsync())!;
  await CloseWeixinWindow(f,2);
  await f.Agent.SetConfirmationModeAsync(b.ConversationId,"automatic");
  await using var provider=BackgroundProvider(f,new ProposalRequestModel(f.Model),new(f.User));var runs=provider.GetRequiredService<AgentRunService>();
  async Task Deliver(){
   await using var scope=provider.CreateAsyncScope();var sp=scope.ServiceProvider;var user=sp.GetRequiredService<AgentRunUser>();
   var delivery=new WeixinDelivery(f.Db,client,user,sp.GetRequiredService<AgentService>(),runs,new WordArtifactRenderer(),new OfficeTemplateRenderer(),sp.GetRequiredService<WeixinCardSummary>());
   await delivery.ProcessAsync(b,await f.Db.QueryAsync(w=>w.PendingWeixinAsync(b.Id)),default);
  }
  await Deliver();await WaitRun(runs,b.ConversationId);await Deliver();
  var view=await f.Agent.GetAsync(b.ConversationId);var p=Assert.Single(view.Proposals);Assert.Equal("pending",p.State);Assert.True(p.ApprovalReady);
  Assert.Contains(sent,r=>r.Text.StartsWith("待确认 · 1 张卡\n• 新增报价草稿")&&r.Text.Contains("在易单查看这次操作的明细")&&
   r.Text.Contains($"https://example.test/xiaoyi/{b.ConversationId}?message={p.TurnId}"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  await f.Agent.ConfirmAsync(b.ConversationId,p.Id,p.Hash);
  await Deliver();Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM weixin_messages WHERE phase='receipt' AND retry_after>now()"));
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET retry_after=now() WHERE phase='receipt'");await Deliver();await Deliver();
  var receipts=sent.Where(r=>r.Text.StartsWith("已确认并保存")).ToArray();Assert.Equal(2,receipts.Length);Assert.Equal(receipts[0],receipts[1]);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
 });
 [Fact]public async Task Weixin_files_roundtrip_encrypted_and_credentials_stay_off_the_CDN(){
  var data=Encoding.UTF8.GetBytes("附件内容");var key=RandomNumberGenerator.GetBytes(16);
  using var aes=Aes.Create();aes.Key=key;var encrypted=aes.EncryptEcb(data,PaddingMode.PKCS7);var seen=false;string uploadKey="";
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   var uri=req.RequestUri!;
   if(uri.IdnHost.EndsWith(".cdn.weixin.qq.com")){
    Assert.Null(req.Headers.Authorization);
    if(req.Method==HttpMethod.Get)return new(HttpStatusCode.OK){Content=new ByteArrayContent(encrypted)};
    Assert.IsType<StreamContent>(req.Content);Assert.Equal(encrypted.Length,req.Content!.Headers.ContentLength);
    var uploaded=await req.Content.ReadAsByteArrayAsync(ct);using var decoder=Aes.Create();decoder.Key=Convert.FromHexString(uploadKey);Assert.Equal(data,decoder.DecryptEcb(uploaded,PaddingMode.PKCS7));
    var response=new HttpResponseMessage(HttpStatusCode.OK);response.Headers.Add("x-encrypted-param","saved");return response;
   }
   var body=await req.Content!.ReadFromJsonAsync<JsonElement>(ct);
   if(uri.AbsolutePath.EndsWith("getuploadurl")){uploadKey=body.GetProperty("aeskey").GetString()!;return WeixinResponse(new{upload_param="upload"});}
   var file=body.GetProperty("msg").GetProperty("item_list")[0].GetProperty("file_item");Assert.Equal("note.txt",file.GetProperty("file_name").GetString());seen=true;return WeixinResponse(new{ret=0});
  }));var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var message=JsonSerializer.SerializeToElement(new{item_list=new[]{new{type=4,file_item=new{file_name="note.txt",media=new{encrypt_query_param="in",aes_key=Convert.ToBase64String(key)}}}}});
  var id=Guid.NewGuid();using var batch=await client.FilesAsync(message,id,default);using var retry=await client.FilesAsync(message,id,default);var f=Assert.Single(batch.Uploads);Assert.Equal(f.Id,Assert.Single(retry.Uploads).Id);
  using var stream=f.OpenRead();using var copy=new MemoryStream();await stream.CopyToAsync(copy);Assert.Equal(data,copy.ToArray());
  var b=new WeixinBinding(id,id,id,"peer","bot",id,client.Seal("token"),WeixinClient.DefaultEndpoint,"https://example.test","","active","",DateTime.UtcNow,0);
  await client.FileAsync(b,"ctx",id,f.Name,new MemoryStream(data),()=>Task.FromResult(id),default);Assert.True(seen);
  Assert.Throws<RuleViolation>(()=>WeixinClient.Trusted("https://evil.test/file",true));
 }
 [Fact]public async Task Weixin_expired_credential_is_distinct_from_a_transient_network_error(){
  using var http=new HttpClient(new WeixinHttp((r,t)=>Task.FromResult(WeixinResponse(new{ret=1,errcode=-14}))));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());var id=Guid.NewGuid();
  await Assert.ThrowsAsync<WeixinOfflineException>(()=>client.UpdatesAsync(new(id,id,id,"peer","bot",id,client.Seal("token"),WeixinClient.DefaultEndpoint,"","","active","",DateTime.UtcNow,0),default));
 }
 [PostgreSqlFact]public Task Weixin_expired_codes_cannot_activate_or_reassign_a_bound_account()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var other=await GroupUser(f,"other-weixin");
  Task Bind(AgentService agent,Guid? id)=>agent.ConnectWeixinAsync(id,"peer","bot",client.Seal("test"),WeixinClient.DefaultEndpoint,"https://example.test",client.Seal("123456"));
  await Bind(f.Agent,null);var b=(await f.Agent.MyWeixinAsync())!;
  await Assert.ThrowsAsync<RuleViolation>(()=>Bind(other.Agent,null));Assert.Empty(await other.Agent.ListAsync());
  await f.Sql.ExecuteAsync("UPDATE weixin_bindings SET deadline=now()-interval '1 second' WHERE id=@Id",b);
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("expired",WxInput(1,"123456")));Assert.False(await f.Db.QueryAsync(w=>w.ActiveWeixinAsync(b.Generation,f.User)));
  await Bind(f.Agent,b.Generation);b=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("locked",Enumerable.Range(0,5).Select(i=>WxInput(i+10,"bad")).Append(WxInput(17,"123456")).ToArray()));
  Assert.Equal("offline",(await f.Agent.MyWeixinAsync())!.State);Assert.Empty(await f.Db.QueryAsync(w=>w.WeixinConnectionsAsync()));
  await Bind(f.Agent,b.Generation);b=(await f.Agent.MyWeixinAsync())!;await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("ok",WxInput(22,"123456")));
  Assert.False(await f.Db.QueryAsync(w=>w.ActiveWeixinAsync(b.Generation,other.Id)));
  await f.Sql.ExecuteAsync("UPDATE users SET active=false WHERE id=@User",f);Assert.False(await f.Db.QueryAsync(w=>w.ActiveWeixinAsync(b.Generation,f.User)));Assert.Empty(await f.Db.QueryAsync(w=>w.WeixinConnectionsAsync()));
 });
 [Fact]public async Task Weixin_personal_QR_and_PIN_use_the_login_protocol_without_a_bot_token(){
  var step=0;
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   Assert.Null(req.Headers.Authorization);Assert.Equal("bot",req.Headers.GetValues("iLink-App-Id").Single());
   if(step++==0){
    Assert.Equal(HttpMethod.Post,req.Method);Assert.Equal("?bot_type=3",req.RequestUri!.Query);
    Assert.Equal("{\"local_token_list\":[]}"u8.Length,req.Content!.Headers.ContentLength);
    var json=await req.Content.ReadFromJsonAsync<JsonElement>(ct);Assert.Equal(0,json.GetProperty("local_token_list").GetArrayLength());
    return WeixinResponse(new{qrcode="opaque/+1",qrcode_img_content="https://example.test/scan/1"});
   }
   Assert.Equal(HttpMethod.Get,req.Method);Assert.Equal("?qrcode=opaque%2F%2B1&verify_code=0319",req.RequestUri!.Query);
   return WeixinResponse(new{status="confirmed",ilink_user_id="peer",ilink_bot_id="bot",bot_token="token"});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());var qr=await client.GetQrAsync(default);
  var result=await client.StatusAsync(WeixinClient.DefaultEndpoint,WeixinClient.Field(qr,"qrcode"),"0319",default);Assert.Equal("confirmed",WeixinClient.Field(result,"status"));
 }
 sealed class WeixinNavigation:Microsoft.AspNetCore.Components.NavigationManager{
  public WeixinNavigation()=>Initialize("https://example.test/","https://example.test/account/weixin");
 }
 [PostgreSqlFact]public Task Weixin_account_page_renders_connect_pairing_connected_and_reconnect_states()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var requests=0;var valid=true;
  using var http=new HttpClient(new WeixinHttp((req,ct)=>{
   requests++;
   return Task.FromResult(WeixinResponse(new{qrcode="scan-token",qrcode_img_content=valid?"https://example.test/scan":""}));
  }));var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  await using var runner=BackgroundProvider(f,f.Model,new(f.User));
  var text=new UiText(null!,null!,new LanguageNotifications(),null!,Microsoft.Extensions.Logging.Abstractions.NullLogger<UiText>.Instance);
  await using var services=new ServiceCollection().AddLogging().AddSingleton(text).AddSingleton(runner.GetRequiredService<AgentRunService>()).AddSingleton(f.Agent).AddSingleton(client)
   .AddSingleton<Microsoft.AspNetCore.Components.NavigationManager,WeixinNavigation>().BuildServiceProvider();
  async Task<string> Render(bool menu=false){
   await using var renderer=new Microsoft.AspNetCore.Components.Web.HtmlRenderer(services,Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance);
   return await renderer.Dispatcher.InvokeAsync(async()=>WebUtility.HtmlDecode(menu
    ? (await renderer.RenderComponentAsync<MonoFlow.Web.Components.Security.WeixinConnection>(ParameterView.FromDictionary(new Dictionary<string,object?> { ["StartOnOpen"]=true }))).ToHtmlString()
    : (await renderer.RenderComponentAsync<MonoFlow.Web.Components.Pages.Security.PersonalWeixin>()).ToHtmlString()));
  }
  Assert.Contains("连接个人微信",await Render());Assert.Equal(0,requests);
  Assert.Contains("data:image/png;base64,",await Render(menu:true));
  valid=false;var failed=await Render(menu:true);
  Assert.Contains("暂时无法获取微信二维码",failed);Assert.DoesNotContain("data:image",failed);Assert.Contains("连接个人微信",failed);
  valid=true;
  await f.Agent.ConnectWeixinAsync(null,"peer","bot",client.Seal("transport-secret"),WeixinClient.DefaultEndpoint,"https://example.test",client.Seal("123456"));
  Assert.Contains("123456",await Render());Assert.Contains("123456",await Render(menu:true));Assert.Equal(2,requests);var b=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,b,WxBatch("ok",WxInput(1,"123456")));
  var html=await Render();Assert.Contains("/xiaoyi/"+b.ConversationId,html);Assert.Contains("解除绑定",html);Assert.DoesNotContain("transport-secret",html);Assert.DoesNotContain("123456",html);
  Assert.Contains("接收微信通知",html);Assert.DoesNotContain("近七天有微信消息收发失败",html);Assert.Contains("已连接个人微信",await Render(menu:true));Assert.Equal(2,requests);
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET phase='failed',completed_at=now() WHERE phase='welcome'");
  Assert.Contains("近七天有微信消息收发失败",await Render());
  await f.Db.RunBusinessAsync(async w=>{await w.PauseWeixinAsync(b.Generation);return true;});Assert.Contains("重新扫码连接",await Render());
  Assert.Contains("data:image/png;base64,",await Render(menu:true));Assert.Equal(3,requests);
 });
}
