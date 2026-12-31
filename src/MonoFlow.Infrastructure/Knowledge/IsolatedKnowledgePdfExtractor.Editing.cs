using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;

public sealed partial class IsolatedKnowledgePdfExtractor
{
 public async Task<PdfInspection> InspectAsync(byte[] source,int page,int offset,CancellationToken token)=>(await ProcessEditAsync(source,new(page,offset,null),token)).Response.Inspection??throw new RuleViolation("PDF 检查结果无效。","pdf_invalid");
 public async Task<PdfEditResult> EditAsync(byte[] source,PdfEditPlan plan,CancellationToken token)
 {var result=await ProcessEditAsync(source,new(1,0,plan),token);return new(result.Data,result.Response.PageCount);}

 // 复用 PDF 资源配额和独立进程；原生库超时或崩溃不会拖住 Web 请求。
 async Task<(PdfWorkerResponse Response,byte[] Data)> ProcessEditAsync(byte[] bytes,PdfWorkerRequest request,CancellationToken token)
 {
  KnowledgeService.Validate("input.pdf",bytes);if(bytes.Length>20*1024*1024)throw new RuleViolation("PDF 处理暂支持 20 MB 以内的文件。","pdf_limit");
  using var slot=await resourceLimits.EnterPdfAsync(token);token.ThrowIfCancellationRequested();
  var root=Path.Combine(Path.GetTempPath(),"monoflow-pdf-edit-"+Guid.NewGuid().ToString("N"));
  try{
   Directory.CreateDirectory(root);if(!OperatingSystem.IsWindows())File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
   await File.WriteAllBytesAsync(Path.Combine(root,"input.pdf"),bytes,token);await File.WriteAllTextAsync(Path.Combine(root,"request.json"),JsonSerializer.Serialize(request),token);
   var start=new ProcessStartInfo(executable){WorkingDirectory=root};
   start.Environment.Clear();foreach(var key in new[]{"DOTNET_ROOT","DOTNET_ROOT_ARM64","DOTNET_ROOT_X64"})if(Environment.GetEnvironmentVariable(key) is string value)start.Environment[key]=value;
   start.Environment["DOTNET_GCHeapHardLimit"]="20000000";start.Environment["DOTNET_EnableDiagnostics"]="0";start.Environment["TMPDIR"]=root;start.Environment["TMP"]=root;start.Environment["TEMP"]=root;
   if(assembly is not null)start.ArgumentList.Add(assembly);start.ArgumentList.Add("--process-pdf");start.ArgumentList.Add(root);
   await using var process=RedirectedProcess.Start(start)??throw new RuleViolation("PDF 工作进程不可用。","pdf_worker_unavailable");
   using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds,1,90)));
   var output=ReadEditOutput(process.StandardOutput,timeout.Token);var stderr=Drain(process.StandardError);
   var json=await output;await process.WaitForExitAsync(timeout.Token);await stderr.WaitAsync(timeout.Token);
   if(process.ExitCode!=0)throw new RuleViolation("PDF 工作进程未完成，请缩小处理范围。","pdf_invalid");
   var response=JsonSerializer.Deserialize<PdfWorkerResponse>(json)??throw new RuleViolation("PDF 处理结果无效。","pdf_invalid");
   if(response.Error.Length>0)throw new RuleViolation(response.Message,response.Error);
   if(response.PageCount is <1 or >100)throw new RuleViolation("PDF 页数无效。","pdf_invalid");
   if(request.Plan is null)return(response,[]);
   var result=Path.Combine(root,"output.pdf");if(new FileInfo(result).Length is <1 or >FileUploadLimits.MaximumBytes)throw new RuleViolation("PDF 输出大小无效。","pdf_limit");
   return(response,await File.ReadAllBytesAsync(result,token));
  }catch(OperationCanceledException)when(!token.IsCancellationRequested){throw new RuleViolation("PDF 处理超时，请缩小处理范围。","pdf_timeout");}
  catch(Exception ex)when(ex is System.ComponentModel.Win32Exception or IOException or JsonException){throw new RuleViolation("PDF 工作进程不可用或结果无效。","pdf_worker_unavailable");}
  finally{
   try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}
  }
 }
 static async Task<string> ReadEditOutput(StreamReader reader,CancellationToken token)
 {
  var text=new StringBuilder();var buffer=new char[4096];int count;
  while((count=await reader.ReadAsync(buffer.AsMemory(),token))>0){if(text.Length+count>1000000)throw new RuleViolation("PDF 检查结果过大，请分段读取。","pdf_limit");text.Append(buffer,0,count);}
  return text.ToString();
 }
}
