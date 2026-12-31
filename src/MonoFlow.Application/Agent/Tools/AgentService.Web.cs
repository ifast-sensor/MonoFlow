using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 async Task<(string Text,bool Prepared)> ReadWebPage(Guid conversation,Guid turn,int round,ModelConnection connection,AgentCall call,Func<AgentNativeEvent,Task> events,CancellationToken token,CancellationToken turnToken)
 {
  (string[] Urls,string Purpose) args;
  try{args=AgentWebTools.Arguments(call.Arguments);}catch(RuleViolation ex){throw new ToolArgumentsException("$",expected:ex.Message);}
  await run.Read(async(db,a)=>{await Running(db,a,conversation,turn);if(!AgentWebTools.Enabled(connection))throw new RuleViolation("网页读取未启用。","parameters");return true;});
  // Remote inference must never hold a business transaction or receive chat history.
  try
  {
   var reply=await model.ReadWebAsync(connection,args.Urls,args.Purpose,events,token);
   if(reply.Observation is {} observation)await RecordAuxiliaryObservation(conversation,turn,round,connection.VersionId,observation with{Phase="web_read"});
   if(reply.Content.Length>0&&reply.Pages.Any(p=>p.CallStatus=="completed"))await events(new("read-summary/"+round,"web_read","completed",[]){Text=reply.Content.Length>600?reply.Content[..600]+"…":reply.Content});
   var status=reply.Pages.Count>0&&reply.Pages.All(p=>p.CallStatus=="completed")?"returned":reply.Pages.Any(p=>p.CallStatus=="completed")?"partial":"unavailable";
   return(JsonSerializer.Serialize(new{status,content=reply.Content,pages=reply.Pages,extractions=reply.Extractions},ContextJson),false);
  }
  catch(Exception ex)when(ex is RuleViolation or OperationCanceledException)
  {
   if(ex.Data[nameof(ModelObservation)] is ModelObservation observation)await RecordAuxiliaryObservation(conversation,turn,round,connection.VersionId,observation with{Phase="web_read",Status=ex is OperationCanceledException?(turnToken.IsCancellationRequested?"cancelled":"timeout"):ex is RuleViolation {Code:"request_timeout"}?"timeout":"failed"});
   if(ex is OperationCanceledException||ex is RuleViolation {Code:"request_timeout"})throw;
   var error=(RuleViolation)ex;
   return(JsonSerializer.Serialize(new{status="blocked",code=error.Code,reason=error.Message},ContextJson),false);
  }
 }
}
