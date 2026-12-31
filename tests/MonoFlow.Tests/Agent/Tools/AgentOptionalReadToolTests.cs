using System.Reflection;
using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;
public sealed class AgentOptionalReadToolTests
{
 static Actor Actor(params string[] grants)=>new(Guid.NewGuid(),Guid.NewGuid(),"reader",true,grants.Select(g=>new Grant(g,DataScope.All)).ToArray());
 [Fact]public void Optional_reads_use_existing_attachment_grants_and_do_not_require_state_actions()
 {
  var reader=Actor("order.view","order.amount.read","order.attachment.read");var tools=AgentService.AvailableTools(reader);
  Assert.Equal(AgentToolEffect.Read,tools.Single(t=>t.Name=="list_inbox").Effect);Assert.True(tools.Single(t=>t.Name=="list_inbox").InternalAudience);
  Assert.Equal(AgentToolEffect.Read,tools.Single(t=>t.Name=="read_document_attachment").Effect);
  Assert.DoesNotContain(AgentService.AvailableTools(Actor("order.view","order.attachment.read")),t=>t.Name=="read_document_attachment");
  Assert.Contains(AgentService.AvailableTools(Actor("order.view","shipment.view","shipment.attachment.read")),t=>t.Name=="read_document_attachment");
  Assert.DoesNotContain(AgentService.AvailableTools(reader with{CustomerId=Guid.NewGuid()}),t=>t.Name=="list_inbox");
  var schema=tools.Single(t=>t.Name=="read_document_attachment").Schema;
  Assert.Equal(new[]{"attachmentId"},schema.GetProperty("required").EnumerateArray().Select(v=>v.GetString()));Assert.Equal(5,schema.GetProperty("properties").GetProperty("page").GetProperty("maximum").GetInt32());
  Assert.Equal(new[]{"content","file"},schema.GetProperty("properties").GetProperty("mode").GetProperty("enum").EnumerateArray().Select(v=>v.GetString()));
 }
 [Fact]public void File_processing_uses_one_source_contract_while_readers_remain_independent()
 {
  var tools=AgentService.AvailableTools(Actor("order.view","order.amount.read","order.attachment.read"),artifacts:true);
  var processing=new[]{"optimize_image","inspect_word","edit_word","inspect_excel","edit_excel","inspect_pdf","edit_pdf"};
  var sources=tools.Where(t=>processing.Contains(t.Name)).Select(t=>t.Schema.GetProperty("properties").GetProperty("source")).ToArray();
  Assert.Equal(processing.Length,sources.Length);
  foreach(var source in sources){Assert.Equal(sources[0].GetRawText(),source.GetRawText());Assert.Equal(new[]{"conversation","knowledge","attachment"},source.GetProperty("properties").GetProperty("kind").GetProperty("enum").EnumerateArray().Select(v=>v.GetString()));}
  foreach(var tool in new[]{"read_document_attachment","read_conversation_file"})Assert.Equal(AgentToolEffect.Read,tools.Single(t=>t.Name==tool).Effect);
 }
 [Fact]public void Group_catalog_excludes_personal_inbox_and_requires_attachment_reader_for_every_member()
 {
  var owner=Actor("order.view","order.amount.read","order.attachment.read");var member=Actor("order.view");
  var method=typeof(AgentService).GetMethod("GroupTools",BindingFlags.Static|BindingFlags.NonPublic)!;
  IReadOnlyList<AgentTool> Group(params Actor[] people)=>(IReadOnlyList<AgentTool>)method.Invoke(null,[owner,owner,people,false,false])!;
  Assert.DoesNotContain(Group(owner,owner),t=>t.Name=="list_inbox");Assert.DoesNotContain(Group(owner,member),t=>t.Name=="read_document_attachment");
 }
 static DocumentAttachment File(string name="source.pdf")=>new(){Name=name,Size=1,Data=[1]};
 [Fact]public async Task Inbox_queries_only_the_personal_read_path_and_never_marks_notifications()
 {
  var a=Actor();var db=DispatchProxy.Create<IWorkspace,ReadWorkspace>();var stub=(ReadWorkspace)db;
  stub.Read=(method,args)=>{
   Assert.Equal("InboxPageAsync",method);Assert.Same(a,args[0]);var q=Assert.IsType<ListQuery>(args[1]);Assert.Equal("notice",q.Search);Assert.Equal(2,q.Page);Assert.Equal(20,q.PageSize);Assert.Equal(false,args[2]);Assert.Equal(true,args[3]);
   return Task.FromResult(new PageResult<InboxEntry>([new(){Id=Guid.NewGuid(),Source="conversation",Title="notice"}],21,2,20));
  };
  var method=typeof(AgentService).GetMethod("QueryInbox",BindingFlags.NonPublic|BindingFlags.Static)!;
  Task<(string Text,bool Prepared)> Query(string kind,Actor actor)=>(Task<(string Text,bool Prepared)>)method.Invoke(null,[db,actor,new AgentConversation{Kind=kind},JsonSerializer.SerializeToElement(new{section="notifications",search=" notice ",page=2,history=true})])!;
  var reply=await Query("personal",a);Assert.False(reply.Prepared);using var json=JsonDocument.Parse(reply.Text);Assert.Equal(21,json.RootElement.GetProperty("total").GetInt64());Assert.False(json.RootElement.GetProperty("hasMore").GetBoolean());Assert.Equal(1,stub.Calls);
  await Assert.ThrowsAsync<RuleViolation>(()=>Query("group",a));await Assert.ThrowsAsync<RuleViolation>(()=>Query("personal",a with{CustomerId=Guid.NewGuid()}));Assert.Equal(1,stub.Calls);
 }
 [Fact]public async Task Attachment_read_reuses_download_checks_for_resource_scope_amounts_and_removed_files()
 {
  var a=Actor("order.view","order.amount.read","order.attachment.read");var doc=new SalesDocument{Id=Guid.NewGuid(),CompanyId=a.CompanyId,OwnerId=a.Id};var file=File();file.OrderId=doc.Id;
  var db=DispatchProxy.Create<IWorkspace,ReadWorkspace>();var stub=(ReadWorkspace)db;var dataReads=0;
  stub.Read=(method,args)=>method switch{
   "AttachmentAsync"=>Attachment(args),"OrderAsync"=>Task.FromResult<SalesDocument?>(doc),_=>throw new InvalidOperationException("Unexpected call "+method)
  };
  object Attachment(object?[] args){if((bool)args[2]!)dataReads++;return Task.FromResult<DocumentAttachment?>(file);}
  Assert.Same(file,await AttachmentService.DownloadWithinAsync(db,a,file.Id));Assert.Equal(0,dataReads);
  var noAmount=a with{Grants=a.Grants.Where(g=>g.Permission!="order.amount.read").ToArray()};await Assert.ThrowsAsync<RuleViolation>(()=>AttachmentService.DownloadWithinAsync(db,noAmount,file.Id,true));Assert.Equal(0,dataReads);
  var scoped=a with{Id=Guid.NewGuid(),Grants=a.Grants.Select(g=>g with{Scope=DataScope.Owner}).ToArray()};await Assert.ThrowsAsync<RuleViolation>(()=>AttachmentService.DownloadWithinAsync(db,scoped,file.Id,true));Assert.Equal(0,dataReads);
  file.RemovedAt=DateTime.UtcNow;await Assert.ThrowsAsync<RuleViolation>(()=>AttachmentService.DownloadWithinAsync(db,a,file.Id,true));Assert.Equal(0,dataReads);
  file.RemovedAt=null;var guard=new AgentGuard{AttachmentReads=[file.Id]};var check=typeof(AgentService).GetMethod("CheckGuard",BindingFlags.NonPublic|BindingFlags.Static)!;
  Task Check(Actor viewer)=>(Task)check.Invoke(null,[db,viewer,guard,null])!;
  await Check(a);await Assert.ThrowsAsync<RuleViolation>(()=>Check(noAmount));
  file.RemovedAt=DateTime.UtcNow;await Check(a);Assert.False(await AttachmentService.HistoryAvailableWithinAsync(db,a,file.Id));await Assert.ThrowsAsync<RuleViolation>(()=>Check(scoped));await Assert.ThrowsAsync<RuleViolation>(()=>Check(noAmount));Assert.Equal(0,dataReads);
  var merged=new AgentGuard();typeof(AgentService).GetMethod("MergeGuard",BindingFlags.NonPublic|BindingFlags.Static)!.Invoke(null,[merged,guard]);Assert.Contains(file.Id,merged.AttachmentReads);
 }
 [Theory][InlineData(1)][InlineData(2)][InlineData(4)]public async Task Pdf_reads_parse_only_twenty_selected_pages_and_never_fall_back_to_whole_document(int perSlice)
 {
  var reader=new Pages{PerSlice=perSlice};var first=await ConversationDocumentService.ExtractAttachmentAsync(reader,File(),1,default);Assert.Equal(Enumerable.Range(0,20/perSlice).Select(n=>n*perSlice+1),reader.Starts);Assert.Equal(20,first.ReadPages);Assert.False(first.IsComplete);Assert.Equal("P20",first.Sections.Last().Location);
  reader.Starts.Clear();var second=await ConversationDocumentService.ExtractAttachmentAsync(reader,File(),2,default);Assert.Equal(Enumerable.Range(0,20/perSlice).Select(n=>n*perSlice+21),reader.Starts);Assert.Equal("P21",second.Sections.First().Location);Assert.Equal("P40",second.Sections.Last().Location);
  reader.Starts.Clear();var last=await ConversationDocumentService.ExtractAttachmentAsync(reader,File(),3,default);Assert.Equal(Enumerable.Range(0,(5+perSlice-1)/perSlice).Select(n=>n*perSlice+41),reader.Starts);Assert.Equal(5,last.ReadPages);Assert.False(last.IsComplete);Assert.Equal(0,reader.FullReads);
 }
 [Fact]public async Task Size_cancellation_and_missing_sliced_reader_prevent_expensive_pdf_extraction()
 {
  var reader=new Pages();var file=File();file.Size=20*1024*1024+1;
  await Assert.ThrowsAsync<RuleViolation>(()=>ConversationDocumentService.ExtractAttachmentAsync(reader,file,1,default));Assert.Empty(reader.Starts);
  using var stop=new CancellationTokenSource();stop.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>ConversationDocumentService.ExtractAttachmentAsync(reader,File(),1,stop.Token));Assert.Empty(reader.Starts);
  reader.Enabled=false;await Assert.ThrowsAsync<RuleViolation>(()=>ConversationDocumentService.ExtractAttachmentAsync(reader,File(),1,default));Assert.Equal(0,reader.FullReads);
 }
 [Fact]public async Task Office_response_windows_retain_all_text_and_reject_physical_page_paging()
 {
  var reader=new Pages();var doc=await ConversationDocumentService.ExtractAttachmentAsync(reader,File("source.docx"),1,default);var offset=0;var text="";
  do{var window=AgentService.ReadDocumentWindow(doc,offset);Assert.True(window.Sections.Sum(s=>s.GetRawText().Length+1)+2<AgentToolResultProjection.DefaultMaximum);text+=string.Concat(window.Sections.Select(s=>s.GetProperty("text").GetString()));offset=window.NextOffset;if(!window.HasMoreSections)break;}while(true);
  Assert.Equal(new string('x',30000),text);await Assert.ThrowsAsync<RuleViolation>(()=>ConversationDocumentService.ExtractAttachmentAsync(reader,File("source.docx"),2,default));
 }
 sealed class Pages:IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {
  public List<int> Starts=[];public int FullReads;public int PerSlice=2;public bool Enabled=true;public string PageProfile=>"fixture";
  public bool CanSlice(string name)=>Enabled&&name.EndsWith(".pdf",StringComparison.Ordinal);
  public KnowledgeExtraction Extract(string name,byte[] bytes){FullReads++;return new("fixture",[new("office",new string('x',30000))]){Office=new([],[],[])};}
  public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int start,Action<KnowledgePageResult> page,CancellationToken token)
  {
   Starts.Add(start);var end=Math.Min(start+PerSlice-1,45);for(var n=start;n<=end;n++)page(new(n,45,[new("P"+n,"body"+n)]));return Task.FromResult(new KnowledgeSliceResult(45,end,false));
  }
 }
 public class ReadWorkspace:DispatchProxy
 {
  public int Calls;public Func<string,object?[],object?> Read=null!;
  protected override object? Invoke(MethodInfo? targetMethod,object?[]? args){Calls++;return Read(targetMethod!.Name,args!);}
 }
}
