using System.Text.Json;
using System.Text.RegularExpressions;
using MonoFlow.Domain;
namespace MonoFlow.Application;

// Conversation review does not publish OCR results into the knowledge index.
public sealed class ConversationDocumentService(ICurrentUser current,IUnitOfWork database,IKnowledgeExtractor extractor,IDocumentPageRenderer? renderer=null)
{
 readonly BusinessExecutor run=new(current,database);
 internal const int AttachmentMaximumBytes=20*1024*1024;
 // The agent authorizes and binds the source before and after this CPU-only read. No conversation
 // upload, knowledge document or extraction row is created for an existing business attachment.
 internal async Task<ConversationExtraction> ReadAttachmentAsync(DocumentAttachment file,int page,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? progress=null)
 {
  var actor=await run.AgentRead((db,a)=>Task.FromResult(a));using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id,token);
  return await ExtractAttachmentAsync(extractor,file,page,token,progress);
 }
 internal static async Task<ConversationExtraction> ExtractAttachmentAsync(IKnowledgeExtractor reader,DocumentAttachment file,int page,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? progress=null)
 {
  if(file.Size is <=0 or >AttachmentMaximumBytes||file.Data.LongLength!=file.Size)throw new RuleViolation("单据附件正文读取只支持 20 MB 以内的非空原件。");
  if(page is <1 or >5)throw new RuleViolation("附件页批次须为 1～5。");
  token.ThrowIfCancellationRequested();
  {
   if(reader is IKnowledgeSlicedExtractor sliced&&sliced.CanSlice(file.Name))
   {
    var pages=new SortedDictionary<int,KnowledgePageResult>();var review=new HashSet<int>();var start=(page-1)*20+1;var end=start+19;var next=start;var total=0;
    do{
     token.ThrowIfCancellationRequested();var first=next;
     var slice=await sliced.ExtractConversationSliceAsync(file.Name,file.Data,first,p=>{
      token.ThrowIfCancellationRequested();if(p.Total is <1 or >100||p.Page<first||p.Page>first+DocumentReadLimits.ConversationSlicePages-1||p.Page>end||p.Page>p.Total||(total>0&&p.Total!=total)||p.Page!=first+pages.Keys.Count(n=>n>=first))throw new RuleViolation("invalid_page_progress");
      total=p.Total;pages.Add(p.Page,p);if(p.Sections.Any(s=>s.Ocr?.NeedsReview==true))review.Add(p.Page);
      if(pages.Values.Sum(p=>p.Sections.Count)>2000||pages.Values.Sum(p=>p.Sections.Sum(s=>s.Text.Length))>200000)throw new RuleViolation("extraction_limit");
     },token);
     if(slice.Total!=total||slice.LastPage<first||slice.LastPage>first+DocumentReadLimits.ConversationSlicePages-1||slice.LastPage!=pages.Keys.Last())throw new RuleViolation("invalid_page_progress");
     if(slice.NeedsReview)foreach(var n in pages.Keys.Where(n=>n>=first))review.Add(n);
     next=slice.LastPage+1;if(progress is not null)await progress(new(pages.Count,Math.Min(20,total-start+1)));
    }while(next<=Math.Min(end,total));
    return new("attachment-pages-v1/"+sliced.PageProfile,total,pages.Count,pages.Values.SelectMany(p=>p.Sections).ToArray(),review.Order().ToArray(),[]){ReadPageNumbers=pages.Keys.ToArray()};
   }
   if(Path.GetExtension(file.Name).ToLowerInvariant() is not(".docx" or ".xlsx"))throw new RuleViolation("PDF 和图片需要支持按页读取的解析器，当前服务不可用。");
   if(page!=1)throw new RuleViolation("Office 附件请保持 page=1，使用 nextOffset 续读片段。");
   var extracted=await Task.Run(()=>reader.Extract(file.Name,file.Data,p=>token.ThrowIfCancellationRequested()),token);token.ThrowIfCancellationRequested();
   return new("attachment-office-v1/"+extracted.Extractor,1,1,extracted.Sections,extracted.NeedsReview?[1]:[],[]){Office=extracted.Office??new([],[],[])};
  }
 }
 public bool CanRender=>renderer is not null;
 public async Task<DocumentPageImage> ReadPageAsync(Guid conversation,Guid fileId,IReadOnlyList<Guid> audience,int page,CancellationToken token,ConversationFile? expectedSource=null)
 {
  if(renderer is null)throw new RuleViolation("图片读取服务未配置。","image_unavailable");
  var (actor,file)=await run.AgentRead(async(db,a)=>(a,await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,audience,expected:expectedSource)));using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id,token);token.ThrowIfCancellationRequested();
  DocumentPageImage result;using(BusinessExecutor.Measure("page_render"))result=renderer is IDocumentPageVisionRenderer vision?await vision.RenderForVisionAsync(file.Name,file.Data,page,token):await renderer.RenderAsync(file.Name,file.Data,page,token);
  await run.AgentRead((db,a)=>ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,audience,expected:file));return result;
 }
 string Profile(string name)=>"conversation-pages-v2/"+(extractor is IKnowledgeSlicedExtractor sliced&&sliced.CanSlice(name)?sliced.PageProfile:Path.GetExtension(name).ToLowerInvariant() is ".xlsx" or ".docx"?OfficeReadInfo.ExtractionProfile:"structural-v2");
 static bool IsCurrentCache(ConversationExtraction? cached,string profile)=>cached is not null&&cached.Profile==profile&&cached.IsComplete;
 public async Task<ConversationExtraction> ReadAsync(Guid conversation,Guid fileId,IReadOnlyList<Guid> audience,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? progress=null,ConversationFile? expectedSource=null,int? startPage=null,int? endPage=null)
 {
  if(startPage.HasValue!=endPage.HasValue)throw new RuleViolation("startPage 和 endPage 必须同时提供。","invalid_page_range");
  if(startPage is <1 or >100||endPage is <1 or >100||startPage>endPage)throw new RuleViolation("页码须为 1～100，且起始页不大于结束页。","invalid_page_range");
  var (actor,file)=await run.AgentRead(async(db,a)=>(a,await ConversationDocumentAccess.ReadAsync(db,a,conversation,fileId,audience,expected:expectedSource)));using var user=DocumentWorkContext.Use(actor.CompanyId,actor.Id,token);token.ThrowIfCancellationRequested();
  var profile=Profile(file.Name);ConversationExtraction? cached=null;
  if(file.ExtractionJson is not null){try{cached=JsonSerializer.Deserialize<ConversationExtraction>(file.ExtractionJson);}catch(JsonException){}if(cached?.Profile!=profile)cached=null;else if(cached is not null)cached=cached with{ReadPageNumbers=KnownPages(cached).Order().ToArray()};}
  if(extractor is IKnowledgeSlicedExtractor sliced&&sliced.CanSlice(file.Name)){
   var known=KnownPages(cached);
   if(!startPage.HasValue&&IsCurrentCache(cached,profile))return cached!;
   var total=cached is {TotalPages:>0}?cached.TotalPages:0;var segments=new List<(int Start,int? End)>();
   if(startPage.HasValue){
    if(total>0&&startPage.Value>total)return cached??Build(profile,total,[],[],null);
    segments.AddRange(MissingSegments(startPage.Value,total>0?Math.Min(endPage!.Value,total):endPage,known));
   }else if(total==0)segments.Add((1,null));
   else segments.AddRange(MissingSegments(1,total,known));
   var current=cached;foreach(var (start,end) in segments)current=await ExtractSegmentAsync(conversation,file,sliced,audience,current,start,end,profile,token,progress);
   return current??Build(profile,total,[],[],null);
  }
  if(startPage.HasValue&&(startPage!=1||endPage!=1))throw new RuleViolation("Office 附件只支持 page=1。","invalid_page_range");
  if(IsCurrentCache(cached,profile))return cached!;
  KnowledgeExtraction extracted;using(BusinessExecutor.Measure("document_extract"))extracted=await Task.Run(()=>extractor.Extract(file.Name,file.Data,p=>token.ThrowIfCancellationRequested()),token);
  ConversationExtraction result=new(profile,1,1,extracted.Sections,extracted.NeedsReview?new[]{1}:Array.Empty<int>(),Array.Empty<ConversationPageFailure>()){Office=extracted.Office,ReadPageNumbers=[1]};
  await SaveCheckpoint(conversation,file,audience,result,token);return result;
 }
 static IEnumerable<(int Start,int? End)> MissingSegments(int start,int? end,HashSet<int> known)
 {
  if(end.HasValue){var page=start;while(page<=end.Value){if(known.Contains(page)){page++;continue;}var first=page;while(page<=end.Value&&!known.Contains(page))page++;yield return(first,page-1);}}
  else{var page=start;while(known.Contains(page))page++;yield return(page,null);}
 }
 static HashSet<int> KnownPages(ConversationExtraction? cached)
 {
  var pages=new HashSet<int>();if(cached is null)return pages;
  if(cached.ReadPageNumbers.Count>0)pages.UnionWith(cached.ReadPageNumbers);
  else foreach(var section in cached.Sections)if(SectionPage(section) is int page)pages.Add(page);
  if(pages.Count==0&&cached.IsComplete)for(var page=1;page<=cached.TotalPages;page++)pages.Add(page);
  return pages;
 }
 internal static int? SectionPage(KnowledgeSection section)
 {
  if(section.Page is int page)return page;
  var match=Regex.Match(section.Location,@"page\s+(\d+)",RegexOptions.IgnoreCase);
  return match.Success&&int.TryParse(match.Groups[1].Value,out var parsed)?parsed:null;
 }
 static ConversationExtraction Build(string profile,int total,SortedDictionary<int,KnowledgePageResult> pages,List<ConversationPageFailure> failed,OfficeReadInfo? office)
 {
  var sections=pages.Values.SelectMany(page=>page.Sections).ToArray();var numbers=pages.Keys.ToArray();
  var review=pages.Values.Where(page=>page.Sections.Any(s=>s.Ocr?.NeedsReview==true)).Select(page=>page.Page).Distinct().Order().ToArray();
  var failures=failed.GroupBy(f=>f.Page).Select(g=>g.Last()).OrderBy(f=>f.Page).ToArray();
  return new(profile,total,numbers.Length,sections,review,failures){ReadPageNumbers=numbers,Office=office};
 }
 async Task SaveCheckpoint(Guid conversation,ConversationFile file,IReadOnlyList<Guid> audience,ConversationExtraction extraction,CancellationToken token)
 {
  using var timing=BusinessExecutor.Measure("extraction_checkpoint");
  try{await run.AgentWrite(async(db,a)=>{
   var json=await db.LockConversationExtractionAsync(a,file.Id);
   await ConversationDocumentAccess.ReadAsync(db,a,conversation,file.Id,audience,data:false,expected:file);
   ConversationExtraction? prior=null;if(json is not null)try{prior=JsonSerializer.Deserialize<ConversationExtraction>(json);}catch(JsonException){}
   var merged=MergeCheckpoint(prior,extraction);
   await db.SaveConversationExtractionAsync(a,file.Id,JsonSerializer.Serialize(merged),"");return true;
  },token);}
  catch(RuleViolation ex)when(BusinessExecutor.IsTransient(ex)){
   // Cache persistence is optional. Never repeat extraction or turn a cache failure into
   // an unreadable document; current authorization and source identity remain mandatory.
   await run.AgentRead((db,a)=>ConversationDocumentAccess.ReadAsync(db,a,conversation,file.Id,audience,data:false,expected:file),token);
   Console.Error.WriteLine($"[document-cache] persistence_skipped code={ex.Code} trace={System.Diagnostics.Activity.Current?.Id}");
  }
 }
 internal static ConversationExtraction MergeCheckpoint(ConversationExtraction? prior,ConversationExtraction incoming)
 {
  if(prior is null||prior.Profile!=incoming.Profile||prior.TotalPages!=incoming.TotalPages||incoming.Office is not null||incoming.Sections.Any(s=>SectionPage(s) is null)||prior.Sections.Any(s=>SectionPage(s) is null))return incoming;
  var pages=new SortedDictionary<int,KnowledgePageResult>();
  foreach(var item in new[]{prior,incoming}){
   foreach(var page in KnownPages(item))pages[page]=new(page,item.TotalPages,[]);
   foreach(var group in item.Sections.GroupBy(SectionPage))if(group.Key is int page)pages[page]=new(page,item.TotalPages,group.ToArray());
  }
  var failed=prior.FailedPages.Concat(incoming.FailedPages).Where(f=>!pages.ContainsKey(f.Page)).ToList();
  return Build(incoming.Profile,incoming.TotalPages,pages,failed,incoming.Office) with{ReviewPages=prior.ReviewPages.Concat(incoming.ReviewPages).Distinct().Order().ToArray()};
 }
 async Task<ConversationExtraction> ExtractSegmentAsync(Guid conversation,ConversationFile file,IKnowledgeSlicedExtractor sliced,IReadOnlyList<Guid> audience,ConversationExtraction? cached,int start,int? end,string profile,CancellationToken token,Func<KnowledgeExtractionProgress,Task>? progress)
 {
  var pages=new SortedDictionary<int,KnowledgePageResult>();var failed=new List<ConversationPageFailure>();var total=cached?.TotalPages??0;
  if(cached is not null){
   foreach(var group in cached.Sections.GroupBy(SectionPage))if(group.Key is int page&&page>0)pages[page]=new(page,total,group.ToArray());
   foreach(var page in cached.ReadPageNumbers)if(!pages.ContainsKey(page))pages[page]=new(page,total,[]);
   failed.AddRange(cached.FailedPages);
  }
  var next=start;
  while(true){
   token.ThrowIfCancellationRequested();if(end.HasValue&&next>end.Value)break;if(total>0&&next>total)break;
   var read=new List<int>();
   try{
    using var timing=BusinessExecutor.Measure("ocr_slice");
    var slice=await sliced.ExtractConversationSliceAsync(file.Name,file.Data,next,p=>{
     token.ThrowIfCancellationRequested();if(end.HasValue&&p.Page>end.Value)return;
     if(p.Page<next||p.Page>next+DocumentReadLimits.ConversationSlicePages-1||p.Total<1||p.Total>100||p.Page>p.Total||(total>0&&p.Total!=total))throw new RuleViolation("invalid_page_progress");
     total=p.Total;pages[p.Page]=p;read.Add(p.Page);failed.RemoveAll(f=>f.Page==p.Page);
     if(pages.Values.Sum(page=>page.Sections.Count)>2000||pages.Values.Sum(page=>page.Sections.Sum(s=>s.Text.Length))>200000)throw new RuleViolation("extraction_limit");
    },token);
    if(slice.LastPage<next||slice.LastPage>slice.Total||slice.Total!=total||(end.HasValue&&slice.LastPage>end.Value?false:!pages.ContainsKey(slice.LastPage)))throw new RuleViolation("invalid_page_progress");next=end.HasValue&&slice.LastPage>end.Value?end.Value+1:slice.LastPage+1;
   }catch(RuleViolation ex)when(total>0&&ex.Message is "ocr_failed" or "ocr_unavailable" or "pdf_visual_review" or "pdf_timeout" or "image_invalid"){
    var bad=next;while(pages.ContainsKey(bad))bad++;if(bad>total)throw;if(end.HasValue&&bad>end.Value)next=end.Value+1;else{failed.Add(new(bad,ex.Message));next=bad+1;}
   }
   var merged=Build(profile,total,pages,failed,cached?.Office);if(pages.Count>0||failed.Count>0)await SaveCheckpoint(conversation,file,audience,merged,token);
   if(progress is not null)foreach(var page in read)await progress(new(page,total));
   if(total==0)break;
  }
  return Build(profile,total,pages,failed,cached?.Office);
 }
}
