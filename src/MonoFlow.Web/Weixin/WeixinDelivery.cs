using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
namespace MonoFlow.Web;

public sealed partial class WeixinDelivery(Database db,WeixinClient client,AgentRunUser user,AgentService agent,AgentRunService runs,IArtifactRenderer artifacts,IOfficeTemplateRenderer printing,WeixinCardSummary cards,WeixinTyping? typing=null)
{
 static readonly SemaphoreSlim fileSends=new(2);
 internal sealed record ReturnFile(Guid Id,string Kind,string Format);
 internal sealed record Envelope(string Context,Guid Turn,ReturnFile? File=null,bool HasFiles=false,WeixinConfirmation.Offer? Offer=null);
 internal async Task ProcessAsync(WeixinBinding b,IReadOnlyList<WeixinMessage> messages,CancellationToken ct){
  var identity=new AgentRunIdentity(b.UserId,0){SessionId=b.Generation,WeixinGeneration=b.Generation};user.Bind(identity);
  foreach(var m in messages){
   ct.ThrowIfCancellationRequested();await user.GetIdAsync();
   try{await ProcessMessage(b,identity,m,ct);}
   catch(RuleViolation ex)when(ex.Code is "maintenance_busy" or "data_conflict"){await Change(b,m,w=>w.DelayWeixinMessageAsync(m.Id,15));}
   catch(Exception ex)when(IsTransport(ex,ct)){await TransportFailure(b,m,ex);}
  }
 }
 async Task ProcessMessage(WeixinBinding b,AgentRunIdentity identity,WeixinMessage m,CancellationToken ct){
   if(m.Phase=="media"){await Capture(b,m,ct);return;}
   if(m.Phase=="notice"){
    var notice=JsonSerializer.Deserialize<MediaNotice>(client.Open(m.Payload))!;
    await Send(b,notice.Context,m.Id,notice.Text,ct);await Finish(b,m,"failed");return;
   }
   if(m.Phase=="input"){await SubmitInputAsync(b,identity,m,ct);return;}
   if(m.Phase=="welcome"){await DeliverWelcome(b,m,ct);return;}
   if(m.Phase=="notification"){await DeliverNotification(b,m,ct);return;}
   var e=JsonSerializer.Deserialize<Envelope>(client.Open(m.Payload))!;
   var view=await agent.GetAsync(b.ConversationId,new(Target:e.Turn),recoverExpired:!runs.IsRunning(b.ConversationId));
   var turn=view.Turns.SingleOrDefault(t=>t.Id==e.Turn);
   if(turn is null||turn.ContentRestricted){await Finish(b,m);return;}
   var link=TurnLink(b,e.Turn);
   if(m.Phase=="file"){
    if(e.File is {} f&&Files(view,turn).Contains(f)){
     try{
      await fileSends.WaitAsync(ct);
      try{
       var result=await OpenFile(b,f,ct);await using var stream=result.Content;
       await client.FileAsync(b,await ReplyContext(b,e.Context),m.Id,result.Metadata.Filename,stream,user.GetIdAsync,ct);
      }finally{fileSends.Release();}
     }catch(RuleViolation ex)when(ex.Code is not ("maintenance_busy" or "data_conflict")){await Send(b,e.Context,m.Id,"请在易单查看文件："+link,ct);}
    }
    await Finish(b,m);return;
   }
   if(m.Phase=="outputs"&&turn.State=="running")return;
   var proposals=view.Proposals.Where(p=>p.TurnId==e.Turn).ToArray();
   if(m.Phase=="receipt"){
    var p=view.Proposals.FirstOrDefault(p=>p.Id==m.ProposalId);
    if(p is null){await Finish(b,m);return;}
    if(p.State=="pending"&&p.ExpiresAt>DateTime.UtcNow)return;
    var status=p.State=="confirmed"?"已确认并保存"+(p.ResultUnavailable||p.ResultNumber.Length==0?"":" · "+p.ResultNumber):p.State=="pending"?"提案已过期":"提案已结束（未保存）";
    await SendWithResults(b,m,()=>Send(b,e.Context,m.Id,status+"\n"+link,ct),async (w,_)=>{
     foreach(var followup in view.Turns.Where(t=>t.ContinuationProposalId==p.Id&&!t.ContentRestricted))
      await w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,"outputs/"+followup.Id,Pack(e with{Turn=followup.Id}),"outputs",null));
    },ct);return;
   }
   if(turn.State=="running"){
    if(e.HasFiles)await AppendDescriptionAsync(b,identity,m,e,ct);
    return;
   }
   var watched=proposals.Where(p=>p.State=="confirmed"||p.HasConfirmationCard()).ToArray();
   if(m.Phase=="outputs"&&!watched.Any(p=>p.State=="pending")){await Complete(b,m,w=>QueueResults(w,b,e,view,turn,[]));return;}
   var reply=turn.Answer.Length==0?(turn.Error.Length>0?turn.Error:"请在易单查看本轮结果。"):turn.Answer;
   if(reply.Length>1800)reply=reply[..1800]+"…";
   var awaiting=watched.Where(p=>p.State=="pending").ToArray();
   var receipts=await db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(b.Id));
   if(m.Phase=="answer"&&turn.State=="ready"&&awaiting.Length==0)
    awaiting=await PendingNoticesForReply(b,turn,view,m,receipts);
   if(awaiting.Length==1)link=TurnLink(b,awaiting[0].TurnId);
   WeixinConfirmation.Offer? offer=null;
   var confirmed=AgentService.ConfirmedProposalByMessage(turn);
   async Task SendAnswer(){
    using var feedback=typing?.Begin(client,b,e.Context,ct);
    var notices=await DescribeAll(awaiting);
    var offerNotice=notices is [{CanConfirm:true} single]?single:null;
    var allowReply=offerNotice is not null&&!receipts.Any(row=>row.Phase=="receipt"&&row.ProposalId!=offerNotice.Target.ProposalId);
    if(confirmed.HasValue)reply="已确认并保存\n"+reply;
    if(awaiting.Any(p=>p.TurnId!=e.Turn)&&awaiting.Length>1)
     link=string.Join("\n",awaiting.Select(p=>TurnLink(b,p.TurnId)).Distinct());
    await Send(b,e.Context,m.Id,ReplyWithConfirmation(reply,link,awaiting,notices,allowReply),ct);
    if(allowReply)offer=offerNotice!.Delivered(b.Generation);
   }
   await SendWithResults(b,m,SendAnswer,async (w,sent)=>{
    await QueueResults(w,b,e,view,turn,watched.Concat(awaiting).DistinctBy(p=>p.Id),offer,sent);
    if(sent&&confirmed is Guid proposal)await w.CompleteWeixinReceiptAsync(b.Id,proposal);
   },ct);
 }
 async Task SendWithResults(WeixinBinding b,WeixinMessage m,Func<Task> send,Func<IWorkspace,bool,Task> results,CancellationToken ct)
 {
  try{await send();}
  catch(Exception ex)when(IsTransport(ex,ct)){await TransportFailure(b,m,ex,w=>results(w,false));return;}
  await Complete(b,m,w=>results(w,true));
 }
 Task Complete(WeixinBinding b,WeixinMessage m,Func<IWorkspace,Task> results)=>Change(b,m,async w=>{
  await results(w);
  await w.FinishWeixinMessageAsync(m.Id,"done","");
 });
 async Task QueueResults(IWorkspace w,WeixinBinding b,Envelope e,AgentConversationView view,AgentTurn turn,IEnumerable<AgentProposal> watched,WeixinConfirmation.Offer? offer=null,bool summarySent=false){
  foreach(var p in watched){
   var delivered=offer?.Target.ProposalId==p.Id?offer:null;
   var receipt=new WeixinMessage(Guid.NewGuid(),b.Id,"receipt/"+p.Id,Pack(e with{Turn=p.TurnId,Offer=delivered}),"receipt",p.Id);
   if(summarySent&&p.State=="pending")await w.UpsertWeixinReceiptAsync(receipt);
   else await w.AddWeixinMessageAsync(receipt);
  }
  foreach(var f in Files(view,turn))await w.AddWeixinMessageAsync(new(Guid.NewGuid(),b.Id,$"file/{e.Turn}/{f.Kind}/{f.Id}/{f.Format}",Pack(e with{File=f}),"file",null));
 }
 static IEnumerable<ReturnFile> Files(AgentConversationView view,AgentTurn t){
  var events=view.Events.Where(x=>x.TurnId==t.Id);
  return events.SelectMany(x=>x.GeneratedFiles.Select(f=>new ReturnFile(f.Id,"conversation",f.Format))
   .Concat(x.Artifacts.Where(f=>!t.UnavailableSources.Contains("artifact/"+f.Id)).Select(f=>new ReturnFile(f.Id,"artifact",f.Format)))
   .Concat(x.Outputs.Where(f=>f.State=="ready").Select(f=>new ReturnFile(f.Id,"output",f.Format)))).Distinct();
 }
 Task<OpenedFile<TemplateFile>> OpenFile(WeixinBinding b,ReturnFile f,CancellationToken ct)=>db.OpenFileAsync(async unit=>{
  await unit.QueryAsync(async w=>{await user.ValidateWithinAsync(w);return true;});
  var actor=new FixedUser(b.UserId);
  if(f.Kind=="output")return await new DocumentPrintService(actor,unit,printing).DownloadAsync(f.Id,false,contents:false);
  if(f.Kind=="artifact")return await new AgentArtifactService(actor,unit,artifacts).DownloadAsync(f.Id,f.Format,false);
  var file=await new ConversationAttachmentService(actor,unit).DownloadAsync(f.Id,false);
  return new TemplateFile(file.Name,file.ContentType,[],file.FileId);
 },f=>f.FileId,ct);
 sealed record MediaNotice(string Context,string Text);
 async Task Capture(WeixinBinding b,WeixinMessage m,CancellationToken ct){
  var raw=JsonSerializer.Deserialize<JsonElement>(client.Open(m.Payload));
  var context=WeixinClient.Field(raw,"context_token");
  if(await agent.MessageSavedAsync(b.ConversationId,m.Id)){
   await Finish(b,m,"answer",Pack(new(context,m.Id)));return;
  }
  WeixinClient.IncomingFiles files;
  try{files=await client.FilesAsync(raw,m.Id,ct);}
  catch(RuleViolation ex){await TransportFailure(b,m,true,"media_unavailable",ex.Message);return;}
  using(files)await Change(b,m,async w=>{
   var metadata=await client.StoreFilesAsync(w,m.Id,files.Uploads,ct);
   await w.FinishWeixinMessageAsync(m.Id,"input",client.PackInput(raw,metadata));
  });
 }
 static bool IsTransport(Exception ex,CancellationToken ct)=>ex is HttpRequestException||ex is OperationCanceledException&&!ct.IsCancellationRequested;
 Task TransportFailure(WeixinBinding b,WeixinMessage m,Exception ex,Func<IWorkspace,Task>? results=null){
  int? status=(int?)(ex as HttpRequestException)?.StatusCode;
  return TransportFailure(b,m,status is >=400 and <500 and not (408 or 425 or 429),
   status.HasValue?"http_"+status:ex is OperationCanceledException?"timeout":"network",results:results);
 }
 Task TransportFailure(WeixinBinding b,WeixinMessage m,bool permanent,string reason,string? message=null,Func<IWorkspace,Task>? results=null){
  const int maxAttempts=5;
  var attempts=m.Failures+1;
  var terminal=permanent||attempts>=maxAttempts;
  var retryPhase=m.Phase=="notification_sending"?"notification":m.Phase;
  var phase=terminal?"failed":retryPhase;
  var payload=terminal?"":m.Payload;
  var delay=terminal?0:15*(1<<(attempts-1));
  if(terminal&&m.Phase=="media"){
   var raw=JsonSerializer.Deserialize<JsonElement>(client.Open(m.Payload));
   phase="notice";attempts=0;
   payload=client.Seal(JsonSerializer.Serialize(new MediaNotice(WeixinClient.Field(raw,"context_token"),message??"微信文件暂时无法获取，请重新发送。")));
  }
  return Change(b,m,async w=>{
   if(terminal&&results is not null)await results(w);
   await w.RecordWeixinFailureAsync(m.Id,phase,retryPhase+"/"+reason,payload,attempts,delay);
  });
 }
 string Pack(Envelope value)=>client.Seal(JsonSerializer.Serialize(value));
 async Task Send(WeixinBinding b,string context,Guid id,string text,CancellationToken ct){await user.GetIdAsync();await client.TextAsync(b,await ReplyContext(b,context),id,text,ct);}
 async Task<string> ReplyContext(WeixinBinding b,string fallback){
  var latest=await db.QueryAsync(w=>w.WeixinContextAsync(b.Generation));
  if(latest is null)throw SessionErrors.Revoked();
  return latest.Length>0?client.Open(latest):fallback;
 }
 Task Finish(WeixinBinding b,WeixinMessage m,string phase="done",string payload="")=>Change(b,m,w=>w.FinishWeixinMessageAsync(m.Id,phase,payload));
 Task Change(WeixinBinding b,WeixinMessage m,Func<IWorkspace,Task> change)=>db.RunBusinessAsync(async w=>{
  if(!await w.LockWeixinMessageAsync(b.Generation,m.Id,m.Phase))return false;
  await change(w);return true;
 });
}
