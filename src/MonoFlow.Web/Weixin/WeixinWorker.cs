using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Web;

public sealed class WeixinWorker(IUnitOfWork db,IServiceScopeFactory scopes,ILogger<WeixinWorker> log,AgentRunService runs,WeixinTyping typing):BackgroundService
{
 enum Lane { Receive, Media, Delivery }
 protected override async Task ExecuteAsync(CancellationToken ct){
  var nextPrune=DateTime.UtcNow;
  var lanes=new Dictionary<(Guid Generation,Lane Lane),Task>();
  try{
   while(!ct.IsCancellationRequested){
    foreach(var key in lanes.Where(p=>p.Value.IsCompleted).Select(p=>p.Key).ToArray()){
     if(lanes[key].Exception is {} failure)log.LogWarning("微信连接稍后重试 {Type}",failure.GetBaseException().GetType().Name);
     lanes.Remove(key);
    }
    try{
     if(DateTime.UtcNow>=nextPrune){
      nextPrune=DateTime.UtcNow.AddHours(1);
      if(await db.RunBusinessAsync(w=>w.PruneWeixinMessagesAsync())>0)nextPrune=DateTime.UtcNow.AddMinutes(1);
     }
     foreach(var b in await db.QueryAsync(w=>w.WeixinConnectionsAsync())){
      Start(b,Lane.Receive);if(b.State=="active"){Start(b,Lane.Media);Start(b,Lane.Delivery);}
     }
    }catch(Exception e)when(!ct.IsCancellationRequested){log.LogWarning("微信连接列表暂不可用 {Type}",e.GetType().Name);}
    await Task.Delay(TimeSpan.FromSeconds(3),ct);
   }
  }catch(OperationCanceledException)when(ct.IsCancellationRequested){}
  finally{
   try{await Task.WhenAll(lanes.Values);}
   finally{await typing.DrainAsync();}
  }
  void Start(WeixinBinding b,Lane lane){var key=(b.Generation,lane);if(!lanes.ContainsKey(key))lanes[key]=Work(b,lane,ct);}
 }
 async Task Work(WeixinBinding b,Lane lane,CancellationToken ct){
  try{
   await using var scope=scopes.CreateAsyncScope();
   var client=scope.ServiceProvider.GetRequiredService<WeixinClient>();
   if(lane==Lane.Receive){var update=await client.UpdatesAsync(b,ct);await ReceiveAsync(db,client,b,update);return;}
   var pending=await db.QueryAsync(w=>w.PendingWeixinAsync(b.Id,lane==Lane.Media));
   if(pending.Count==0)return;
   var delivery=scope.ServiceProvider.GetRequiredService<WeixinDelivery>();
   await delivery.ProcessAsync(b,pending,ct);
  }catch(WeixinOfflineException){await db.RunBusinessAsync(async w=>{await w.PauseWeixinAsync(b.Generation);return true;});await runs.StopWeixinAsync(b);}
  catch(OperationCanceledException)when(ct.IsCancellationRequested){}
  catch(Exception e){log.LogWarning("微信{Operation}稍后重试 {Type}",lane,e.GetType().Name);await Task.Delay(TimeSpan.FromSeconds(10),ct).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);}
 }
 internal static Task ReceiveAsync(IUnitOfWork db,WeixinClient client,WeixinBinding b,JsonElement update)=>db.RunBusinessAsync(async w=>{
  if(update.ValueKind!=JsonValueKind.Object||!update.TryGetProperty("msgs",out var messages)||messages.ValueKind!=JsonValueKind.Array)
   throw new InvalidDataException("微信收件批次格式无效。");
  var cursor=WeixinClient.Field(update,"get_updates_buf");
  if(messages.GetArrayLength()==0&&(cursor.Length==0||cursor==b.Cursor))return true;
  var current=await w.LockWeixinForReceiveAsync(b);
  if(current is null)return false;
  IReadOnlyList<WeixinMessage>? notices=null;
  foreach(var msg in messages.EnumerateArray()){
   if(msg.ValueKind!=JsonValueKind.Object)throw new InvalidDataException("微信消息格式无效。");
   var type=WeixinClient.Field(msg,"message_type");
   if(type=="")throw new InvalidDataException("微信消息缺少类型。");
   if(type!="1"||WeixinClient.Field(msg,"group_id")!="")continue;
   var sender=WeixinClient.Field(msg,"from_user_id");
   if(sender=="")throw new InvalidDataException("微信私聊消息缺少发送人。");
   if(sender!=b.Peer)continue;
   if(!msg.TryGetProperty("item_list",out var items)||items.ValueKind!=JsonValueKind.Array)throw new InvalidDataException("微信消息内容格式无效。");
   var external=WeixinClient.Field(msg,"message_id");
   if(external is "" or "0")external=WeixinClient.Field(msg,"client_id");
   if(external.Length==0)throw new InvalidDataException("微信消息缺少标识。");
   var id=Guid.NewGuid();var pairing=current.State=="pairing";
   if(!pairing&&current.State!="active")break;
   var media=!pairing&&WeixinClient.HasFiles(msg);
   MessageConfirmationTarget? confirmation=null;
   if(!pairing&&!media&&!string.IsNullOrWhiteSpace(WeixinClient.MessageText(msg))){
    notices??=await w.WeixinPendingConfirmationNoticesAsync(b.Id,requireIdle:true);
    confirmation=WeixinConfirmation.Match(client,notices,msg,current.Generation,current.LastNotificationAt);
   }
   var payload=pairing?"":media?client.Seal(msg.GetRawText()):client.PackInput(msg,[],confirmation,current.Generation);
   if(!await w.AddWeixinMessageAsync(new(id,b.Id,"in/"+external,payload,pairing?"done":media?"media":"input",confirmation?.ProposalId)))continue;
   if(!pairing)notices=[];
   var context=WeixinClient.Field(msg,"context_token");
   if(pairing){
    var actual=WeixinClient.MessageText(msg).Trim();var matched=actual.Length==6&&CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(actual),Encoding.UTF8.GetBytes(client.Open(current.Challenge)));
    await w.SetWeixinPairingAsync(current.Generation,matched);current=(await w.WeixinForUserAsync(b.UserId))!;
    if(matched&&current.State=="active")await w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,"pair/"+current.Generation,client.Seal(WeixinClient.Field(msg,"context_token")),"welcome",null));
   }
   if(context.Length>0&&current.State=="active")await w.RememberWeixinContextAsync(b.Generation,client.Seal(context));
  }
  if(cursor.Length>0&&cursor!=b.Cursor)await w.AdvanceWeixinCursorAsync(b.Generation,cursor);
  return true;
 });
}
