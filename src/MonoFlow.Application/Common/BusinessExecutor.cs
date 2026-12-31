using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.CompilerServices;
using MonoFlow.Domain;
namespace MonoFlow.Application;
internal sealed class BusinessExecutor(ICurrentUser current,IUnitOfWork database)
{
 // Explicit database-only reads; legacy Read also serves file content and stays protected.
 public async Task<T> Query<T>(Func<IWorkspace,Actor,Task<T>> work){var id=await current.GetIdAsync();return await database.QueryAsync(async db=>{if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db);return await work(db,await db.ActorAsync(id));});}
 public async Task<T> Read<T>(Func<IWorkspace,Actor,Task<T>> work){var id=await current.GetIdAsync();return await database.RunAsync(async db=>{if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db);return await work(db,await db.ActorAsync(id));});}
 // 会话视图只改小易自己的表，不应和业务写入抢公司级销售锁；独立只读查询也不需要它。
 public async Task<T> AgentWrite<T>(Func<IWorkspace,Actor,Task<T>> work,CancellationToken token=default)
 {
  var id=await current.GetIdAsync();
  return await RetryConflict(()=>database.RunBusinessAsync(async db=>{token.ThrowIfCancellationRequested();var a=await db.ActorAsync(id);if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db);var value=await work(db,a);token.ThrowIfCancellationRequested();return value;}),"agent-write",token);
 }
 public Task<T> AgentQuery<T>(Func<IWorkspace,Actor,Task<T>> work,CancellationToken token=default)=>RetryConflict(()=>Query(work),"agent-query",token);
 // 小易自有元数据的读不需要 Serializable；重试重新开启事务并重新鉴权。
 public async Task<T> AgentRead<T>(Func<IWorkspace,Actor,Task<T>> work,CancellationToken token=default){var id=await current.GetIdAsync();return await RetryConflict(()=>database.RunBusinessAsync(async db=>{token.ThrowIfCancellationRequested();if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db);var value=await work(db,await db.ActorAsync(id));token.ThrowIfCancellationRequested();return value;}),"agent-read",token);}
 // 独立短请求与删除共用公司写锁登记，调用供应商期间不持有数据库连接。
 public async Task<T> WithModelLease<T>(ModelConnection connection,Func<Task<T>> request)
 {
  var lease=Guid.NewGuid();
  await Write(async(db,a)=>{
   if(a.CompanyId!=connection.CompanyId)throw new RuleViolation("端点不可访问。");
   await db.BeginModelCallAsync(a.CompanyId,connection.VersionId,lease);return true;
  });
  try{return await request();}
  finally{
   // 权限撤销或取消后也只释放本次调用。
   await database.RunBusinessAsync(async db=>{await db.EndModelCallAsync(connection.CompanyId,lease);return true;});
  }
 }
 // 仅用于可安全重放的完整数据库事务；不能包住模型、文件或外部请求。
 internal static async Task<T> RetryConflict<T>(Func<Task<T>> action,string operation,CancellationToken token=default,Func<bool>? canRetry=null)
 {
  for(var attempt=0;;attempt++)
  {
   token.ThrowIfCancellationRequested();
   try{return await action();}
   catch(RuleViolation ex)when(ex.Code=="data_conflict"&&(canRetry?.Invoke()??true))
   {
    ex.Data["attempts"]=attempt+1;if(attempt>=2)throw;
    Console.Error.WriteLine($"[{operation}] retry conflict attempt={attempt+1}");
    await Task.Delay(TimeSpan.FromMilliseconds(25*(attempt+1)),token);
   }
  }
 }
 internal static bool IsTransient(RuleViolation error)=>error.Code is "data_conflict" or "maintenance_busy";
 // Keep the existing company lock for read-modify-write guards; replay only the metadata callback.
 public Task<T> MetadataWrite<T>(Func<IWorkspace,Actor,Task<T>> work,CancellationToken token=default)
  =>RetryConflict(()=>Write(async(db,a)=>{token.ThrowIfCancellationRequested();var value=await work(db,a);token.ThrowIfCancellationRequested();return value;}),"agent-metadata",token);
 internal static IDisposable Measure(string phase)=>new PhaseTiming(phase);
 sealed class PhaseTiming(string phase):IDisposable
 {
  readonly System.Diagnostics.Stopwatch clock=System.Diagnostics.Stopwatch.StartNew();
  public void Dispose(){if(clock.ElapsedMilliseconds>=1000)Console.Error.WriteLine($"[agent-phase] phase={phase} elapsed_ms={clock.ElapsedMilliseconds} trace={System.Diagnostics.Activity.Current?.Id}");}
 }
 // 锁前只需要公司 id 决定锁键；权限在锁后装配一次 Actor，避免同一事务里重复组装。
 public async Task<T> Write<T>(Func<IWorkspace,Actor,Task<T>> work,[CallerMemberName]string action="business",bool protectGrants=false)
 {
  var id=await current.GetIdAsync();
  try{
   return await database.RunBusinessAsync(async db=>{
    var company=await db.UserCompanyAsync(id)??throw new RuleViolation("账号不存在或已停用。");
    if(protectGrants)await db.LockSecurityAsync(company,shared:true);
    using(Measure("sales_lock"))await db.LockSalesAsync(company);
    var actor=await db.ActorAsync(id);
    if(current is ITransactionalCurrentUser verified)await verified.ValidateWithinAsync(db);
    return await work(db,actor);
   });
  }catch(RuleViolation ex){
   try{await database.RunBusinessAsync(async db=>{await db.RecordBusinessRejectionAsync(id,action,ex.Code);return true;});}
   catch{ /* Database unavailability must not obscure the original rejection. */ }
   throw;
  }
 }
 public static async Task<Guid> Once(IWorkspace db,Actor a,string action,Guid key,object input,Func<Task<Guid>> work)
 {
  if(key==Guid.Empty)throw new RuleViolation("缺少提交标识，请刷新页面。");var hash=Fingerprint(input);var found=await db.SalesResultAsync(a.Id,action,key,hash);if(found.HasValue)return found.Value;var result=await work();await db.RecordSalesResultAsync(a.Id,action,key,hash,result);return result;
 }
 public static string Fingerprint(object value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))));
 public static void Version(long actual,long expected,object? target=null){if(actual!=expected){var error=new RuleViolation("资料版本已变化，请重新读取冲突对象后核对。","version_conflict");error.Data["businessContext"]=new{observedVersion=expected,currentVersion=actual,target};throw error;}}
 public static void State(string actual,params string[] allowed){if(!allowed.Contains(actual)){var error=new RuleViolation("当前状态不允许此操作。","state_conflict");error.Data["businessContext"]=new{businessStatus=actual,requiredStatuses=allowed};throw error;}}
 public static void DocumentDate(DateOnly date){if(date.Year<2000||date>BusinessDate.Today)throw new RuleViolation("单据日期须为 2000 年以后且不晚于今天。");}
 public static void NumberingDate(DateOnly date)=>DocumentDate(date);
}

public partial interface IWorkspace{Task RecordBusinessRejectionAsync(Guid user,string action,string code);}
