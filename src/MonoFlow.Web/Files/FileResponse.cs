using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
namespace MonoFlow.Web;

internal static class FileResponse
{
 // The original download routes retain their own authorization; paging is a view of that same file.
 internal static async Task<IResult?> PreviewAsync(HttpContext context,Stream content,Guid fileId,string name)
 {
  if(!context.Request.Query.ContainsKey("previewPage"))return null;
  if(!int.TryParse(context.Request.Query["previewPage"],out var page)||page is <1 or >2000)return Results.BadRequest();
  var preview=context.RequestServices.GetRequiredService<FilePreviewService>();
  context.Response.Headers.CacheControl="no-store";
  context.Response.Headers["X-Content-Type-Options"]="nosniff";
  if(KnowledgeUi.PreviewKind(name)=="pdf"){
   var image=await preview.PdfAsync(fileId,name,content,page,context.RequestAborted);
   context.Response.Headers["X-Total-Pages"]=image.TotalPages.ToString(System.Globalization.CultureInfo.InvariantCulture);
   return Results.Bytes(image.Data,image.MediaType);
  }
  return Results.Json(await preview.ContentAsync(fileId,name,content,page,context.RequestAborted));
 }
 internal static async Task<OpenedFile<T>> OpenAsync<T>(Database database,HttpContext context,Func<IUnitOfWork,Task<T>> authorize,Func<T,Guid> fileId)
 {
  try
  {
   var file=await database.OpenFileAsync(authorize,fileId,context.RequestAborted);
   // Also dispose when a route rejects a format or returns a cached preview instead of streaming.
   context.Response.RegisterForDispose(file.Content);
   return file;
  }
  catch(FileNotFoundException){throw new RuleViolation("文件不存在或已清理。");}
 }
}
