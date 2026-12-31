using System.Text;
using Microsoft.Extensions.Caching.Memory;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
namespace MonoFlow.Web;

// Cache only immutable stored-file identities. Every HTTP request authorizes the source before calling here.
public sealed class FilePreviewService(IDocumentPageRenderer renderer):IDisposable
{
 readonly MemoryCache cache=new(new MemoryCacheOptions{SizeLimit=64*1024*1024});
 readonly object sync=new();
 readonly SemaphoreSlim contentWorkers=new(2,2);
 readonly Dictionary<(Guid File,string Format,int Page),Gate> gates=[];
 sealed class Gate{public readonly SemaphoreSlim Semaphore=new(1);public int Users;public object? Value;}
 sealed record Content(string[] Parts);
 public sealed record Part(int Page,int Total,string Kind,string Text,string? Html=null);

 public Task<DocumentPageImage> PdfAsync(Guid file,string name,Stream source,int page,CancellationToken token)=>Cached((file,"pdf",page),async()=>{
  if(page is <1 or >100)throw new RuleViolation("预览页码无效。");
  return await renderer.RenderAsync(name,await Bytes(source,token),page,token);
 },image=>image.Data.LongLength,token);

 public async Task<Part> ContentAsync(Guid file,string name,Stream source,int page,CancellationToken token)
 {
  var kind=KnowledgeUi.PreviewKind(name);
  if(kind is not("markdown" or "text" or "docx" or "xlsx"))throw new RuleViolation("文件格式不支持预览。");
  var content=await Cached((file,kind,0),async()=>{
   await contentWorkers.WaitAsync(token);
   try{
   if(kind is "markdown" or "text"&&source.CanSeek&&source.Length>800000)throw new RuleViolation("文本过长，请下载原件查看。");
   var bytes=await Bytes(source,token);token.ThrowIfCancellationRequested();
   if(kind is "docx" or "xlsx"){
    var extracted=await Task.Run(()=>OfficeDocumentReader.Read(name,bytes),token);token.ThrowIfCancellationRequested();
    // Content segments are not Office print pages; the existing layout renderer remains the print path.
    var sections=extracted.Sections.AsEnumerable();
    if(kind=="xlsx"&&extracted.Office is {} office){var visible=office.Sheets.Where(s=>!s.Hidden).Select(s=>s.Name+" · ").ToArray();sections=sections.Where(s=>visible.Any(prefix=>s.Location.StartsWith(prefix,StringComparison.Ordinal)));}
    return new Content(Split(string.Join("\n\n",sections.Select(s=>s.Location+"\n"+s.Text))));
   }
   if(bytes.Length>800000)throw new RuleViolation("文本过长，请下载原件查看。");
   string text;try{text=new UTF8Encoding(false,true).GetString(bytes).TrimStart('\uFEFF');}catch(DecoderFallbackException){throw new RuleViolation("预览失败，可重新加载或下载原文件查看。");}
   if(text.Length>200000)throw new RuleViolation("文本过长，请下载原件查看。");
   return new Content(Split(text));
   }finally{contentWorkers.Release();}
  },value=>value.Parts.Sum(s=>(long)s.Length*2)+128,token);
  if(page<1||page>content.Parts.Length)throw new RuleViolation("预览页码无效。");
  var part=content.Parts[page-1];
  return new(page,content.Parts.Length,kind,kind=="markdown"?"":part,kind=="markdown"?AgentAnswerMarkdown.Render(part):null);
 }

 // A cancelled viewer releases its work; waiting viewers can retry without inheriting its cancellation.
 async Task<T> Cached<T>((Guid File,string Format,int Page) key,Func<Task<T>> create,Func<T,long> size,CancellationToken token) where T:class
 {
  token.ThrowIfCancellationRequested();if(cache.TryGetValue<T>(key,out var hit))return hit!;
  Gate gate;lock(sync){if(!gates.TryGetValue(key,out gate!))gates[key]=gate=new();gate.Users++;}
  var entered=false;
  try{
   await gate.Semaphore.WaitAsync(token);entered=true;
   if(cache.TryGetValue<T>(key,out hit))return hit!;
   if(gate.Value is T shared)return shared; // Share oversized pages with current waiters without retaining them in the cache.
   var value=await create();token.ThrowIfCancellationRequested();var bytes=size(value);
   gate.Value=value;
   if(bytes<=8*1024*1024)cache.Set(key,value,new MemoryCacheEntryOptions{AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(5),Size=Math.Max(1,bytes)});
   return value;
  }finally{
   if(entered)gate.Semaphore.Release();
   lock(sync){if(--gate.Users==0){gates.Remove(key);gate.Semaphore.Dispose();}}
  }
 }
 static async Task<byte[]> Bytes(Stream source,CancellationToken token)
 {
  using var buffer=new MemoryStream();var block=new byte[81920];int count;
  while((count=await source.ReadAsync(block,token))>0){if(buffer.Length+count>FileUploadLimits.MaximumBytes)throw new RuleViolation("文件过大，请下载查看。");await buffer.WriteAsync(block.AsMemory(0,count),token);}
  return buffer.ToArray();
 }
 static string[] Split(string text)
 {
  var parts=new List<string>();
  for(var offset=0;offset<text.Length;){var length=Math.Min(6000,text.Length-offset);
   if(offset+length<text.Length){var line=text.LastIndexOf('\n',offset+length-1,length);if(line>=offset+3000)length=line-offset+1;if(char.IsHighSurrogate(text[offset+length-1]))length--;}
   parts.Add(text.Substring(offset,length));offset+=length;
  }
  return parts.Count==0?[""]:parts.ToArray();
 }
 public void Dispose()=>cache.Dispose();
}
