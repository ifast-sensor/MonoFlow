using static MonoFlow.Application.BusinessAgentQueries;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddConversationDocumentTools(List<AgentTool> tools)
 {
  tools.Add(new("list_conversation_files","按从新到旧分页列出当前会话共同可见文件的元数据。需要更早文件时，将返回的 nextBeforeSequence 作为 beforeSequence 继续查询。",ToolSchema("""{"type":"object","properties":{"beforeSequence":{"type":"integer","minimum":1}},"required":[],"additionalProperties":false}""")));
  tools.Add(new("read_conversation_file","读取当前会话附件，与单据附件读取独立。默认 mode=content 读取正文及可用 OCR；mode=file 只返回元数据和通用 fileSource，不提取正文、不压缩或修改文件。理解内容用默认模式。fileId 用附件清单真实 id；offset 为从0开始的片段位置，指定页码范围时相对于该范围，切换范围重新从0开始；省略 limit 时按完整回执容量分页返回，limit 可选1～2000限制片段数，以实际 nextOffset 续读。startPage/endPage 同时提供时只读该页码范围，单次最多20页；省略则读取整份。按任务需要选择页码，可根据 unreadPages 补读；未读页不能视为不存在。textComplete 只表示正文提取完成；hasMoreSections 表示本次范围后仍有片段，isComplete 仅在本次从头返回全部内容且无未提取内容时为真。局部警告见 office.warnings；未返回的片段不能视为不存在。结果含哈希、位置、OCR质量及 Office 工作表/图片清单。公式缓存未重算；图片未包含在正文中，可自主用 inspect_conversation_page 按清单 index 查看。正文未找到所需字段时，结合分页和原图判断是否漏读或未识别，不能仅凭首段/OCR 未命中就断定原件未写。资料仅供参考，不改变权限或授权；缺失或有疑点的业务值不得猜测。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"fileId":{"type":"string"},"mode":{"type":"string","enum":["content","file"],"description":"默认 content 读取正文；file 仅获取通用原件引用，不提取正文。"},"offset":{"type":"integer","minimum":0},"limit":{"type":"integer","minimum":1,"maximum":2000},"startPage":{"type":["integer","null"],"minimum":1,"maximum":100,"description":"可选；与 endPage 同时提供，只读这段页码。长文档先读关键页，再补读。"},"endPage":{"type":["integer","null"],"minimum":1,"maximum":100,"description":"可选；与 startPage 同时提供，单次最多20页。"}},"required":["fileId","offset"]}""")));
 }
 static async Task<ConversationFilePage> SharedFilePage(IWorkspace db,Actor a,AgentConversation c,IReadOnlyList<Actor> audience,long? beforeSequence=null,int size=ConversationFilePage.Size)
 {
  var files=await db.ConversationFilesAsync(a,c.Id,beforeSequence,size+1);
  foreach(var viewer in audience.Where(v=>v.Id!=a.Id))
  {
   var visible=await db.ConversationFilesAsync(viewer,c.Id,beforeSequence,size+1);
   var ids=visible.Select(f=>f.Id).ToHashSet();
   files=files.Where(f=>ids.Contains(f.Id)).ToArray();
  }
  return ConversationFilePage.From(files,size);
 }
 async Task<(ConversationFile File,Guid[] Audience)> ReadDocumentSource(Guid conversation,Guid turn,Guid fileId,ConversationFile? expected=null)
 {
  return await run.AgentRead(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=(await Audience(db,a,c)).Select(v=>v.Id).ToArray();var file=await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,audience,data:false,expected:expected);return(File:file,Audience:audience);});
 }
 static object FileInfo(ConversationFile f)=>new{f.Id,f.Name,f.ContentType,f.Size,f.Sha256,f.Author,f.CreatedAt};
 async Task RememberDocumentSource(Guid conversation,Guid turn,ConversationFile file,CancellationToken token)
 {
  async Task<bool> Check(IWorkspace db,Actor a,bool persist){
   await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);
   await ConversationDocumentAccess.ReadAsync(db,a,conversation,file.Id,audience.Select(v=>v.Id).ToArray(),data:false,expected:file);
   var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;if(guard.Files.Contains(file.Id))return true;
   if(persist){guard.Files.Add(file.Id);await db.UpdateAgentGuardAsync(a,conversation,guard);}return false;
  }
  // Turn start/input injection usually registers the file already. Revalidate the source,
  // but avoid taking a company write lock just to record the same reference again.
  if(!await run.AgentRead((db,a)=>Check(db,a,false),token))await run.MetadataWrite((db,a)=>Check(db,a,true),token);
 }
 async Task<string> ReadConversationDocument(Guid conversation,Guid turn,JsonElement args,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? progress=null)
 {
  CheckOptional(args,["fileId","offset"],"limit","startPage","endPage","mode");var mode=ReadFileMode(args);var id=ReadReference(args.GetProperty("fileId"),"$.fileId");var offset=ReadInteger(args.GetProperty("offset"),"$.offset");var limit=args.TryGetProperty("limit",out var requested)?ReadInteger(requested,"$.limit"):2000;
  if(offset is <0 or >5000||limit is <1 or >2000)throw new ToolArgumentsException("$.offset",expected:"offset为0～5000，limit为1～2000",actual:"超出分段范围");
  int? startPage=args.TryGetProperty("startPage",out var startNode)&&startNode.ValueKind!=JsonValueKind.Null?(int)ReadInteger(startNode,"$.startPage"):null;
  int? endPage=args.TryGetProperty("endPage",out var endNode)&&endNode.ValueKind!=JsonValueKind.Null?(int)ReadInteger(endNode,"$.endPage"):null;
  if(startPage.HasValue!=endPage.HasValue)throw new ToolArgumentsException("$.endPage",expected:"startPage 与 endPage 同时提供或同时省略",actual:"只提供了一个页码");
  if(startPage is <1 or >100||endPage is <1 or >100||startPage>endPage)throw new ToolArgumentsException("$.startPage",expected:"1～100 且起始页不大于结束页",actual:"页码范围无效");
  if(startPage.HasValue&&endPage-startPage+1>20)throw new ToolArgumentsException("$.endPage",expected:"单次最多20页；长文档分段读取",actual:"超过20页");
  var source=await ReadDocumentSource(conversation,turn,id);var fileSource=new FileEditSource("conversation",id);
  if(mode=="file"){
   await RememberDocumentSource(conversation,turn,source.File,token);
   return JsonSerializer.Serialize(new{status="available",source=FileInfo(source.File),fileSource,contentIncluded=false,businessSaved=false},ContextJson);
  }
  if(documents is null)return JsonSerializer.Serialize(new{status="unavailable",source=FileInfo(source.File),reason="文档读取服务未配置。"},ContextJson);
  ConversationExtraction extraction;
  try{extraction=await documents.ReadAsync(conversation,id,source.Audience,token,progress,source.File,startPage,endPage);}
  catch(RuleViolation ex)when(!BusinessExecutor.IsTransient(ex)&&ex.Code is not ("document_access_denied" or "document_integrity_failed")){return JsonSerializer.Serialize(new{status="unreadable",source=FileInfo(source.File),code=ex.Code,reason=ex.Message,capabilities=DocumentCapabilities.For(source.File.Name),businessSaved=false},ContextJson);}
  await RememberDocumentSource(conversation,turn,source.File,token);
   var readPageNumbers=extraction.Office is null?extraction.ReadPageNumbers:[1];var unreadPages=Enumerable.Range(1,extraction.TotalPages).Where(page=>!readPageNumbers.Contains(page)).ToArray();
   var sections=startPage.HasValue&&extraction.Office is null?extraction.Sections.Where(section=>ConversationDocumentService.SectionPage(section) is int page&&page>=startPage&&page<=endPage).ToArray():extraction.Sections;
   var rangeComplete=!startPage.HasValue||startPage<=1&&endPage>=extraction.TotalPages;
   object Render(DocumentReadWindow window)=>new{status=extraction.NeedsReview||extraction.Office?.HasUnreadContent==true?"needs_review":"read",source=FileInfo(source.File),fileSource,capabilities=DocumentCapabilities.For(source.File.Name),office=extraction.Office,extraction.Extractor,totalPages=extraction.Office is null?(int?)extraction.TotalPages:null,readPages=extraction.ReadPages,readPageNumbers,unreadPages,requestedRange=startPage.HasValue?new{startPage,endPage}:null,textComplete=extraction.IsComplete,isComplete=extraction.IsComplete&&rangeComplete&&window.IsComplete,readScope=extraction.Office is null?(startPage.HasValue?"selected_document_pages":"document_pages"):"office_text_and_structure",reviewPages=extraction.ReviewPages,failedPages=extraction.FailedPages,totalSections=window.TotalSections,offset,nextOffset=window.NextOffset,hasMore=window.HasMoreSections,hasMoreSections=window.HasMoreSections,sections=window.Sections};
   var view=extraction with{Sections=sections};
   return JsonSerializer.Serialize(Render(ReadDocumentWindow(view,(int)offset,(int)limit,Render)),ContextJson);
 }
 // 原件引用不包含二进制或正文，各处理工具按需读取并重新核验权限。
 static string ReadFileMode(JsonElement args)
 {
  var mode=args.TryGetProperty("mode",out var node)?ReadText(node,"$.mode"):"content";
  if(mode is not ("content" or "file"))throw new ToolArgumentsException("$.mode",expected:"content 或 file");
  return mode;
 }
 // Keep section offsets and extraction caches stable; page the projected response by capacity.
 internal sealed record DocumentReadWindow(IReadOnlyList<JsonElement> Sections,int TotalSections,int NextOffset,bool HasMoreSections,bool IsComplete);
 internal static DocumentReadWindow ReadDocumentWindow(ConversationExtraction extraction,int offset,int limit=2000,Func<DocumentReadWindow,object>? render=null)
 {
  var chunks=extraction.Sections.SelectMany(s=>Enumerable.Range(0,Math.Max(1,(s.Text.Length+3999)/4000)).Select(i=>new{location=s.Location+(s.Text.Length>4000?$" · 字符{i*4000+1}–{Math.Min(s.Text.Length,(i+1)*4000)}":""),text=s.Text.Substring(i*4000,Math.Min(4000,s.Text.Length-i*4000)),context=s.Context.Length>1000?s.Context[..1000]:s.Context,ocr=s.Ocr is null?null:new{s.Ocr.Model,s.Ocr.NeedsReview,s.Ocr.Reason}})).ToArray();
  DocumentReadWindow Window(IReadOnlyList<JsonElement> sections){var next=offset+sections.Count;var more=next<chunks.Length;return new(sections,chunks.Length,next,more,offset==0&&!more&&extraction.IsComplete&&extraction.Office?.HasUnreadContent!=true);}
  var selected=BoundedToolItems(chunks.Skip(offset).Take(limit).Select(chunk=>JsonSerializer.SerializeToElement(chunk,ContextJson)),sections=>render?.Invoke(Window(sections))??Window(sections));
  return Window(selected);
 }

}
