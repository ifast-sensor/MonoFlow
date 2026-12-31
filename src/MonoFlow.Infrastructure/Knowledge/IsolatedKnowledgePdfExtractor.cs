using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
namespace MonoFlow.Infrastructure;
// Process isolation bounds parser faults and time. It is not a filesystem security sandbox.
public sealed partial class IsolatedKnowledgePdfExtractor(string executable,string? assembly=null,int timeoutSeconds=90,string? modelDirectory=null,KnowledgePageImageCache? pageCache=null,DocumentResourceRuntime? resources=null):IKnowledgePdfExtractor,IKnowledgeSlicedExtractor,IDocumentPageRenderer,IDocumentPageVisionRenderer,IPdfEditor
{
 readonly DocumentResourceRuntime resourceLimits=resources??new();
 readonly string? resolvedModelDirectory=KnowledgeModelPaths.Resolve(modelDirectory);
 public KnowledgeExtraction Extract(byte[] bytes)=>ExtractFile("source.pdf",bytes);
 public KnowledgeExtraction ExtractFile(string name,byte[] bytes,Action<KnowledgeExtractionProgress>? progress=null)=>RunAsync(name,bytes,progress,null,null,default).GetAwaiter().GetResult().Extraction!;
 public string PageProfile=>KnowledgeVisualExtractor.PageProfile;
 public bool CanSlice(string name)=>Path.GetExtension(name).ToLowerInvariant() is ".pdf" or ".png" or ".jpg" or ".jpeg";
 public async Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>(await RunAsync(name,bytes,null,startPage,page,token)).Slice!;
 public async Task<KnowledgeSliceResult> ExtractSliceAsync(KnowledgeJob job,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>(await RunAsync(job.Name,job.Data,null,startPage,page,token,job)).Slice!;
 public async Task<KnowledgeSliceResult> ExtractConversationSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>(await RunAsync(name,bytes,null,startPage,page,token,conversation:true)).Slice!;
 public async Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token)=>(await RunAsync(name,data,null,page,null,token,conversation:true,render:true)).Image!;
 public async Task<DocumentPageImage> RenderForVisionAsync(string name,byte[] data,int page,CancellationToken token)=>(await RunAsync(name,data,null,page,null,token,conversation:true,vision:true)).Image!;
 async Task<PdfWorkerResult> RunAsync(string name,byte[] bytes,Action<KnowledgeExtractionProgress>? progress,int? startPage,Action<KnowledgePageResult>? page,CancellationToken token,KnowledgeJob? job=null,bool conversation=false,bool render=false,bool vision=false)
 {
  KnowledgeService.Validate(name,bytes);using var slot=await resourceLimits.EnterPdfAsync(token);token.ThrowIfCancellationRequested();var root=Path.Combine(Path.GetTempPath(),"monoflow-pdf-"+Guid.NewGuid().ToString("N"));
  try{
   Directory.CreateDirectory(root);if(!OperatingSystem.IsWindows())File.SetUnixFileMode(root,UnixFileMode.UserRead|UnixFileMode.UserWrite|UnixFileMode.UserExecute);
   var source=Path.Combine(root,"input"+Path.GetExtension(name).ToLowerInvariant());await File.WriteAllBytesAsync(source,bytes);
   var useCache=job is not null&&pageCache?.Enabled==true&&startPage.HasValue&&Path.GetExtension(name).Equals(".pdf",StringComparison.OrdinalIgnoreCase);
   if(useCache){for(var n=startPage!.Value;n<=Math.Min(startPage.Value+1,100);n++){token.ThrowIfCancellationRequested();var cached=await pageCache!.ReadAsync(job!,n);if(cached is not null)await File.WriteAllBytesAsync(RasterPath(root,n),cached,token);}}
   var start=new ProcessStartInfo(executable){WorkingDirectory=root};
   var env=new[]{"DOTNET_ROOT","DOTNET_ROOT_ARM64","DOTNET_ROOT_X64"}.ToDictionary(k=>k,k=>Environment.GetEnvironmentVariable(k));start.Environment.Clear();foreach(var pair in env)if(pair.Value is not null)start.Environment[pair.Key]=pair.Value;
   start.Environment["DOTNET_GCHeapHardLimit"]="20000000";start.Environment["DOTNET_EnableDiagnostics"]="0";start.Environment["TMPDIR"]=root;start.Environment["TMP"]=root;start.Environment["TEMP"]=root;
   if(resolvedModelDirectory is not null)start.Environment["MONOFLOW_OCR_MODEL_DIR"]=resolvedModelDirectory;
   start.Environment["MONOFLOW_OCR_THREADS"]=resourceLimits.Effective.OcrThreads.ToString(System.Globalization.CultureInfo.InvariantCulture);
   if(useCache)start.Environment["MONOFLOW_PAGE_CACHE"]="1";
   if(conversation)start.Environment["MONOFLOW_CONVERSATION_PDF"]="1";
   if(assembly is not null)start.ArgumentList.Add(assembly);start.ArgumentList.Add(vision?"--render-vision-page":render?"--render-conversation-page":startPage.HasValue?"--extract-knowledge-slice":"--extract-knowledge-pdf");start.ArgumentList.Add(source);if(startPage.HasValue)start.ArgumentList.Add(startPage.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
   await using var process=RedirectedProcess.Start(start)??throw new RuleViolation("pdf_worker_unavailable");var output=ReadBounded(process.StandardOutput,progress,page,useCache?n=>{
    token.ThrowIfCancellationRequested();if(n<startPage||n>Math.Min(startPage!.Value+1,100))throw new RuleViolation("pdf_invalid");
    var path=RasterPath(root,n);if(new FileInfo(path).Length<=33554432)pageCache!.StoreAsync(job!,n,File.ReadAllBytes(path)).GetAwaiter().GetResult();
   }:null);var stderr=Drain(process.StandardError);using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds,1,90)));var json=await output.WaitAsync(timeout.Token);await process.WaitForExitAsync(timeout.Token);await stderr.WaitAsync(timeout.Token);
   if(process.ExitCode!=0)throw new RuleViolation("pdf_invalid");var result=JsonSerializer.Deserialize<PdfWorkerResult>(json)??throw new RuleViolation("pdf_invalid");
   if(result.Error.Length>0){if(!Errors.Contains(result.Error))throw new RuleViolation("pdf_invalid");throw new RuleViolation(result.Error);}
   if(vision){var image=result.Image;if(image is null||image.MediaType!="image/jpeg"||image.Page!=startPage||image.TotalPages is <1 or >100||image.Page>image.TotalPages||image.Width is <1 or >6000||image.Height is <1 or >6000||(long)image.Width*image.Height>12000000||image.Data.Length is <1 or >5000000)throw new RuleViolation("image_invalid");return result;}
   if(render){var image=result.Image;if(image is null||image.Page!=startPage||image.TotalPages is <1 or >100||image.Page>image.TotalPages||image.Width is <1 or >ImageContent.MaximumEdge||image.Height is <1 or >ImageContent.MaximumEdge||(long)image.Width*image.Height>ImageContent.MaximumPixels||image.Data.Length is <1 or >FileUploadLimits.MaximumBytes)throw new RuleViolation("image_invalid");return result;}
   if(startPage.HasValue){ValidateSlice(result.Slice,startPage.Value,conversation);return result;}
   var extraction=result.Extraction;if(extraction is null||extraction.Sections.Count is <1 or >100||extraction.Sections.Sum(s=>s.Text.Length)>200000||extraction.Extractor is not("pdfpig-0.1.14-text-v1" or KnowledgeVisualExtractor.Rule))throw new RuleViolation("pdf_invalid");return result;
  }catch(OperationCanceledException)when(token.IsCancellationRequested){throw;}
  catch(OperationCanceledException){throw new RuleViolation("pdf_timeout");}
  catch(RuleViolation){throw;}
  catch(Exception){throw new RuleViolation("pdf_worker_unavailable");}
  finally{try{Directory.Delete(root,true);}catch(IOException){}catch(UnauthorizedAccessException){}}
 }
 static async Task<string> ReadBounded(StreamReader reader,Action<KnowledgeExtractionProgress>? progress,Action<KnowledgePageResult>? page,Action<int>? raster)
 {
  var text=new StringBuilder();var buffer=new char[4096];int read;var received=0;var count=0;
  while((read=await reader.ReadAsync(buffer))>0){received+=read;if(received>8000000)throw new RuleViolation("extraction_limit");var offset=0;
   for(var i=0;i<read;i++){if(buffer[i]!='\n')continue;text.Append(buffer,offset,i-offset);offset=i+1;if(++count>101)throw new RuleViolation("extraction_limit");var line=text.ToString();text.Clear();
    using var message=JsonDocument.Parse(line);if(message.RootElement.TryGetProperty("RasterPage",out var rasterPage)){if(raster is null)throw new RuleViolation("pdf_invalid");raster(rasterPage.GetInt32());continue;}
    if(page is not null){var p=JsonSerializer.Deserialize<KnowledgePageResult>(line)??throw new RuleViolation("pdf_invalid");page(p);}
    else{var p=JsonSerializer.Deserialize<KnowledgeExtractionProgress>(line)??throw new RuleViolation("pdf_invalid");if(p.Page<0||p.Total<1||p.Total>100||p.Page>p.Total)throw new RuleViolation("pdf_invalid");progress?.Invoke(p);}
   }text.Append(buffer,offset,read-offset);
  }return text.ToString();
 }
 static async Task Drain(StreamReader reader){var buffer=new char[4096];while(await reader.ReadAsync(buffer)>0){}}
 internal static void ValidateSlice(KnowledgeSliceResult? slice,int startPage,bool conversation)
 {
  if(slice is null||slice.Total is <1 or >100||slice.LastPage<startPage||slice.LastPage>Math.Min(slice.Total,startPage+(conversation?DocumentReadLimits.ConversationSlicePages-1:1)))throw new RuleViolation("pdf_invalid");
 }
 static readonly string[] Errors=["pdf_requires_ocr","pdf_visual_review","pdf_encrypted","pdf_invalid","pdf_text_encoding","extraction_limit","empty_text","ocr_unavailable","ocr_failed","ocr_review","image_invalid","image_too_large","image_bytes_limit","invalid_structure","unsupported_structure","office_no_images","office_image_out_of_range","office_image_format_unsupported","visual_format_unsupported"];
 public static int RenderWorker(string path,int page)
 {
  PdfWorkerResult result;
  try{if(new FileInfo(path).Length>KnowledgeService.MaximumBytes)throw new RuleViolation("extraction_limit");result=new(null,"",Image:DocumentPageRenderer.Render(Path.GetFileName(path),File.ReadAllBytes(path),page));}
  catch(RuleViolation ex){result=new(null,Errors.Contains(ex.Message)?ex.Message:"pdf_invalid");}
  catch(Exception){result=new(null,"pdf_invalid");}
  Console.Write(JsonSerializer.Serialize(result));return 0;
 }
 public static int RenderVisionWorker(string path,int page)
 {
  PdfWorkerResult result;
  try{if(new FileInfo(path).Length>KnowledgeService.MaximumBytes)throw new RuleViolation("extraction_limit");result=new(null,"",Image:DocumentPageRenderer.RenderVision(Path.GetFileName(path),File.ReadAllBytes(path),page));}
  catch(RuleViolation ex){result=new(null,Errors.Contains(ex.Message)?ex.Message:"pdf_invalid");}
  catch(Exception){result=new(null,"pdf_invalid");}
  Console.Write(JsonSerializer.Serialize(result));return 0;
 }
 public static int Worker(string path,int? startPage=null)
 {
  PdfWorkerResult result;
  try{if(new FileInfo(path).Length>KnowledgeService.MaximumBytes)throw new RuleViolation("extraction_limit");using var ocr=new PpOcrV5OnnxPageOcrService(Environment.GetEnvironmentVariable("MONOFLOW_OCR_MODEL_DIR")??"",int.TryParse(Environment.GetEnvironmentVariable("MONOFLOW_OCR_THREADS"),out var threads)?threads:1);var folder=Path.GetDirectoryName(Path.GetFullPath(path))!;var caching=Environment.GetEnvironmentVariable("MONOFLOW_PAGE_CACHE")=="1";
   var extractor=new KnowledgeVisualExtractor(ocr,caching?n=>{var file=RasterPath(folder,n);return File.Exists(file)?File.ReadAllBytes(file):null;}:null,caching?(n,bytes)=>{if(bytes.Length>33554432)return;File.WriteAllBytes(RasterPath(folder,n),bytes);Console.WriteLine(JsonSerializer.Serialize(new{RasterPage=n}));Console.Out.Flush();}:null,conversation:Environment.GetEnvironmentVariable("MONOFLOW_CONVERSATION_PDF")=="1");var bytes=File.ReadAllBytes(path);if(startPage.HasValue)result=new(null,"",extractor.ExtractSlice(Path.GetFileName(path),bytes,startPage.Value,p=>{Console.WriteLine(JsonSerializer.Serialize(p));Console.Out.Flush();}));else result=new(extractor.Extract(Path.GetFileName(path),bytes,p=>{Console.WriteLine(JsonSerializer.Serialize(p));Console.Out.Flush();}),"");}
  catch(RuleViolation ex){result=new(null,Errors.Contains(ex.Message)?ex.Message:"pdf_invalid");}
  catch(Exception){result=new(null,"pdf_invalid");}
  Console.Write(JsonSerializer.Serialize(result));return 0;
 }
 static string RasterPath(string root,int page)=>Path.Combine(root,$"page-{page:D3}.png");
 sealed record PdfWorkerResult(KnowledgeExtraction? Extraction,string Error,KnowledgeSliceResult? Slice=null,DocumentPageImage? Image=null);
}
