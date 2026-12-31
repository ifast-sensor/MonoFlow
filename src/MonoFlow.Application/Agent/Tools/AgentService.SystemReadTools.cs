using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static bool IsSystemReadTool(string name)=>name is "get_system_status" or "get_storage_usage" or "get_backup_status";
 static void AddSystemReadTools(Actor actor,List<AgentTool> tools)
 {
  if(actor.IsCustomer)return;
  var schema=ToolSchema("""{"type":"object","additionalProperties":false,"properties":{},"required":[]}""");
  if(actor.Has("system.info"))
  {
   tools.Add(new("get_system_status","只读查看整实例的系统任务统计及资源快照；仅内部个人会话。显示采样时间、排队/运行/失败、最早等待和资源槽位。排队不等于异常，首次 CPU 采样可能为空；短时资源队列不等于全部持久化作业。不会调用模型、重试或取消任务，不返回业务正文。",schema));
   tools.Add(new("get_storage_usage","只读查看整实例的登记文件、原件、附件、产物及页图占用；仅内部个人会话。包含实例数据库及目录统计，目录扫描最多每分钟更新且可能不完整。不同用途可引用同一文件，不要把用途分类直接相加；缓存已包含在数据库内。不清理、不返回路径。",schema));
  }
  if(actor.Has("system.backup"))tools.Add(new("get_backup_status","只读查看整实例最近成功备份、最近隔离恢复验证、最近备份耗时及 24 小时失败数；仅内部个人会话。备份成功不代表恢复通过，历史验证不代表最新备份通过。不会创建备份、下载、恢复或探测管理员连接。",schema));
 }
 async Task<(string Text,bool Prepared)> ExecuteSystemReadTool(Guid conversation,Guid turn,string name,JsonElement args,CancellationToken token)
 {
  CheckObject(args);
  async Task Check()=>await run.Read(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);if(c.Kind=="group"||a.IsCustomer||!Tools(a).Any(t=>t.Name==name))throw new RuleViolation("系统运维查询仅供有权限的内部账号在个人会话中使用。");return true;});
  await Check();if(operations is null)throw new RuleViolation("系统状态服务暂不可用。");
  object value=name switch
  {
   "get_system_status"=>await operations.OverviewAsync(),
   "get_storage_usage"=>await operations.StorageAsync(),
   "get_backup_status"=>await operations.BackupAsync(),
   _=>throw new RuleViolation("不支持的系统查询。")
  };
  token.ThrowIfCancellationRequested();await Check();return(JsonSerializer.Serialize(value,ContextJson),false);
 }
}
