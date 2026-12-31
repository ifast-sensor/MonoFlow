using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
internal sealed partial class Workspace
{
 readonly FileService fileService=new(connection,transaction,files);
 async Task<T?> ReadFile<T>(Task<T?> pending,bool contents=true) where T:class,IStoredFileContent
 {
  var row=await pending;if(row is not null&&contents){await using var stream=await files.OpenReadAsync(row.FileId);using var bytes=new MemoryStream();await stream.CopyToAsync(bytes);row.Data=bytes.ToArray();}return row;
 }
 static string OfficeContentType(string format)=>format=="pdf"?"application/pdf":format=="docx"?"application/vnd.openxmlformats-officedocument.wordprocessingml.document":"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
}
