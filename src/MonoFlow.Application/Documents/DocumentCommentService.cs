using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed class DocumentComment{public Guid Id{get;set;}public Guid AuthorId{get;set;}public string Author{get;set;}="";public string Body{get;set;}="";public long Version{get;set;}public DateTimeOffset CreatedAt{get;set;}public DateTimeOffset UpdatedAt{get;set;}}
public sealed record CommentInput(BusinessTarget Target,Guid Id,long Version,Guid Key,string Body);
public partial interface IWorkspace
{
 Task<IReadOnlyList<DocumentComment>> DocumentCommentsAsync(Guid company,BusinessTarget target);
 Task SaveDocumentCommentAsync(Actor actor,CommentInput input);
}
public sealed class DocumentCommentService(ICurrentUser current,IUnitOfWork database)
{
 readonly BusinessExecutor run=new(current,database);
 // 页面和小易使用相同权限；明确拦截项，不把普通记录误导成流程任务。
 internal static void RequireWrite(Actor actor,string kind,ResourceAccess access)
 {
  var auth=ResourceAuthorization.For(kind,access);auth.Require(actor,kind+".amount.read");
  var permission=auth.Check(actor,"document.comment");
  if(!permission.Allowed)throw new RuleViolation(permission.Code=="missing_permission"?"未授予编写评论权限，无法保存单据说明；请管理员核对授权。":"评论权限范围不包含此单据，请管理员核对数据范围。","access_denied");
 }
 public Task<IReadOnlyList<DocumentComment>> PageAsync(BusinessTarget target)=>run.Query((db,a)=>CommentsWithinAsync(db,a,[a],target));
 // Every group member must be able to read the document and its amounts before comments are shared.
 internal static async Task<IReadOnlyList<DocumentComment>> CommentsWithinAsync(IWorkspace db,Actor a,IReadOnlyList<Actor> audience,BusinessTarget target)
 {
  target.Validate();var d=await db.CollaborationDocumentAsync(a.CompanyId,target)??throw new RuleViolation("单据不存在或不可访问。");
  ResourceAuthorization.For(target.Kind,d.Access).RequireAll(audience,target.Kind+".amount.read");
  return await db.DocumentCommentsAsync(a.CompanyId,target);
 }
 public Task<Guid> SaveAsync(CommentInput input)=>run.Write((db,a)=>SaveWithinAsync(db,a,input));
 // Shared transaction boundary for the page and confirmed agent proposals.
 internal static async Task<Guid> SaveWithinAsync(IWorkspace db,Actor a,CommentInput input)
 {
  input.Target.Validate();var d=await db.CollaborationDocumentAsync(a.CompanyId,input.Target)??throw new RuleViolation("单据不存在或不可访问。");RequireWrite(a,input.Target.Kind,d.Access);
  return await BusinessExecutor.Once(db,a,"document.comment",input.Key,input,async()=>{if(input.Id==Guid.Empty)throw new RuleViolation("评论标识无效。");var body=Rules.Required(input.Body,"评论内容",2000);var old=(await db.DocumentCommentsAsync(a.CompanyId,input.Target)).SingleOrDefault(x=>x.Id==input.Id);BusinessExecutor.Version(old?.Version??0,input.Version);if(old is not null&&old.AuthorId!=a.Id)throw new RuleViolation("只能编辑本人评论。");await db.SaveDocumentCommentAsync(a,input with{Body=body});return input.Id;});
 }
}
