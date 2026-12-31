using MonoFlow.Domain;
namespace MonoFlow.Application;
public class AuditQuery:ListQuery {public bool MaintenanceOnly{get;set;}}
public partial interface IWorkspace{Task<PageResult<AuditEntry>> AuditPageAsync(Actor a,ListQuery query,DateOnly? from,DateOnly? to);}
public sealed partial class WorkspaceService
{
 public Task<PageResult<AuditEntry>> AuditPageAsync(ListQuery query,DateOnly? from=null,DateOnly? to=null)=>Run((db,a)=>{a.Require("system.audit");query.Validate();if(from>to)throw new RuleViolation("开始日期不能晚于结束日期。");return db.AuditPageAsync(a,query,from,to);});
}
