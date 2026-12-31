using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 sealed class UnavailableOcr:IKnowledgeExtractor{public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new RuleViolation("ocr_unavailable");}
 sealed class PageRenderer:IDocumentPageRenderer
 {
  public int Calls;public Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token){token.ThrowIfCancellationRequested();Calls++;return Task.FromResult(new DocumentPageImage(page,1,100,100,[1,2,3]));}
 }
 sealed class VisionPageRenderer:IDocumentPageRenderer,IDocumentPageVisionRenderer
 {
  public int Calls;public Task<DocumentPageImage> RenderAsync(string name,byte[] data,int page,CancellationToken token)=>Task.FromResult(new DocumentPageImage(page,1,100,100,[1,2,3]));
  public Task<DocumentPageImage> RenderForVisionAsync(string name,byte[] data,int page,CancellationToken token){Calls++;return Task.FromResult(new DocumentPageImage(page,1,100,100,[1,2,3]){MediaType="image/jpeg"});}
 }
 sealed class PageVisionBrain:IAgentModel
 {
  public Guid File;public string OcrResult="",VisionResult="";public int Step,ImageCalls;public bool HasImages;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(tools.Count==0){ImageCalls++;Assert.True(c.Images);Assert.Contains("data:image/png;base64,",JsonSerializer.Serialize(messages));return Task.FromResult(new AgentModelReply("型号 IF-Piezo-5MHz，数量4000，含税单价17.5，总额70000，款到发货。税率未见。"));}
   HasImages=c.Images;Step++;
   if(Step==1)return Task.FromResult(new AgentModelReply("",new("ocr","read_conversation_file",JsonSerializer.Serialize(new{fileId=File,offset=0,limit=10}))));
   if(Step==2){OcrResult=JsonSerializer.Serialize(messages.Last());if(HasImages)return Task.FromResult(new AgentModelReply("",new("vision","inspect_conversation_page",JsonSerializer.Serialize(new{fileId=File,page=1}))));}
   VisionResult=JsonSerializer.Serialize(messages.Last(m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool"));return Task.FromResult(new AgentModelReply("已从原图读到条款，请明确税率。"));
  }
 }
 [PostgreSqlFact]public Task Failed_ocr_can_be_followed_by_model_selected_page_vision_with_sources_and_no_business_writes()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET images=true");var renderer=new PageRenderer();var brain=new PageVisionBrain();var reader=new ConversationDocumentService(new FixedUser(f.User),f.Db,new UnavailableOcr(),renderer);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:reader);var chat=await agent.CreateAsync();brain.File=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"扫描合同.pdf",new MemoryStream(PdfFixture("scan")));
  await agent.SendAsync(chat,Guid.NewGuid(),"看看这份合同");var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.True(brain.HasImages);Assert.Contains("ocr_unavailable",brain.OcrResult);Assert.Equal(1,brain.ImageCalls);Assert.Equal(1,renderer.Calls);Assert.Contains("70000",brain.VisionResult);Assert.DoesNotContain("data:image",brain.VisionResult);Assert.Contains(view.Events,e=>e.Tool=="inspect_conversation_page"&&e.Kind=="tool_started");var source=Assert.Single(view.Events.SelectMany(e=>e.Files));Assert.Equal(brain.File,source.Id);Assert.Contains("page 1",Assert.Single(source.Locations));Assert.Empty(view.Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=brain.File}));
 });
 [PostgreSqlFact]public Task Text_only_model_is_not_offered_page_vision_even_when_rendering_is_available()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var renderer=new PageRenderer();var brain=new PageVisionBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:new(new FixedUser(f.User),f.Db,new UnavailableOcr(),renderer));var chat=await agent.CreateAsync();brain.File=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"扫描合同.pdf",new MemoryStream(PdfFixture("scan")));await agent.SendAsync(chat,Guid.NewGuid(),"读取");Assert.False(brain.HasImages);Assert.Equal(0,renderer.Calls);Assert.Equal(0,brain.ImageCalls);
 });
 [PostgreSqlFact]public Task Page_rendering_checks_conversation_and_hash_before_reading_pixels()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var renderer=new PageRenderer();var reader=new ConversationDocumentService(new FixedUser(f.User),f.Db,new UnavailableOcr(),renderer);
  Assert.Equal("document_access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>reader.ReadPageAsync(Guid.NewGuid(),s.File,[f.User],1,default))).Code);
  await StoredFileTest.Tamper(f.Db,f.Sql,s.File,new byte[]{1});Assert.Equal("document_integrity_failed",(await Assert.ThrowsAsync<RuleViolation>(()=>reader.ReadPageAsync(s.Chat,s.File,[f.User],1,default))).Code);Assert.Equal(0,renderer.Calls);
 });
 [PostgreSqlFact]public Task Conversation_page_uses_the_bounded_vision_renderer_when_available()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var renderer=new VisionPageRenderer();var reader=new ConversationDocumentService(new FixedUser(f.User),f.Db,new UnavailableOcr(),renderer);
  var page=await reader.ReadPageAsync(s.Chat,s.File,[f.User],1,default);Assert.Equal("image/jpeg",page.MediaType);Assert.Equal(1,renderer.Calls);
 });
 [Fact]public void Page_image_rendering_reads_scan_without_ocr_and_enforces_page_bounds()
 {
  var image=DocumentPageRenderer.Render("scan.pdf",PdfFixture("scan"),1);Assert.Equal(1,image.Page);Assert.True(image.Width>0&&image.Height>0);Assert.NotEmpty(image.Data);
  Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("scan.pdf",PdfFixture("scan"),0));Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("scan.pdf",PdfFixture("scan"),99));Assert.Throws<RuleViolation>(()=>DocumentPageRenderer.Render("encrypted.pdf",PdfFixture("encrypted"),1));
 }
}
