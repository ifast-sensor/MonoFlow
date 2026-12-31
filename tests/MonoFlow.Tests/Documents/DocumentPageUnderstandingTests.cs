using System.Text.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using SkiaSharp;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentPageUnderstandingTests
{
 sealed class Reader:IAgentModel
 {
  public int Calls;public bool RequestTool;
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Calls++;Assert.Empty(tools);Assert.Contains("data:image/png;base64,",JsonSerializer.Serialize(messages));return Task.FromResult(new AgentModelReply("可见金额70000；税率不清楚。",RequestTool?new("bad","prepare_order","{}"):null){Observation=new(Guid.NewGuid(),"provider-vision-version","reply-id",100,10,20,10)});}
 }
 sealed class MediaReader:IAgentModel
 {
  public string Payload="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){Payload=JsonSerializer.Serialize(messages);return Task.FromResult(new AgentModelReply("已读取。"));}
 }
 static ModelConnection Connection(bool images=true)=>new(){CompanyId=Guid.NewGuid(),VersionId=Guid.NewGuid(),BaseUrl="https://model.example/v1",Model="selected-model",Ciphertext="test",Images=images};
 static DocumentPageImage Page=>new(1,2,100,100,[1,2,3]);
 static byte[] Photo()
 {
  using var bitmap=new SKBitmap(4032,3024);using(var canvas=new SKCanvas(bitmap))canvas.Clear(SKColors.White);
  using var data=bitmap.Encode(SKEncodedImageFormat.Jpeg,85);return data.ToArray();
 }
 static byte[] Pdf(string name)=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-"+name+".pdf"));
 [Fact]public async Task Understanding_service_returns_reference_text_and_provider_provenance_without_business_tools()
 {var model=new Reader();var read=await new DocumentPageUnderstandingService(model).ReadAsync(Connection(),Page,default);Assert.Contains("税率不清楚",read.Text);Assert.Equal("provider-vision-version",read.Model);Assert.Equal(20,read.Observation!.PromptTokens);Assert.Equal(1,model.Calls);}
 [Fact]public async Task Understanding_service_rejects_disabled_images_invalid_page_and_cancellation_before_model_request()
 {
  var model=new Reader();var service=new DocumentPageUnderstandingService(model);Assert.Equal("image_unavailable",(await Assert.ThrowsAsync<RuleViolation>(()=>service.ReadAsync(Connection(false),Page,default))).Code);Assert.Equal("image_invalid",(await Assert.ThrowsAsync<RuleViolation>(()=>service.ReadAsync(Connection(),Page with{Page=3},default))).Code);await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.ReadAsync(Connection(),Page,new CancellationToken(true)));Assert.Equal(0,model.Calls);
 }
 [Fact]public async Task Understanding_service_does_not_accept_a_business_tool_as_transcription()
 {var model=new Reader{RequestTool=true};Assert.Equal("image_invalid",(await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentPageUnderstandingService(model).ReadAsync(Connection(),Page,default))).Code);}
 [Fact]public async Task Understanding_service_uses_the_page_media_type()
 {var model=new MediaReader();await new DocumentPageUnderstandingService(model).ReadAsync(Connection(),Page with{MediaType="image/jpeg"},default);Assert.Contains("data:image/jpeg;base64,",model.Payload);}
 [Fact]public void Large_phone_photo_is_downscaled_for_ocr_and_vision_without_extraction_limit()
 {
  var photo=Photo();using var decoded=DocumentPageRenderer.DecodeImage(photo);Assert.True((long)decoded.Width*decoded.Height<=12_000_000);
  var raw=DocumentPageRenderer.Render("photo.jpg",photo,1);Assert.Equal("image/png",raw.MediaType);Assert.True((long)raw.Width*raw.Height<=12_000_000);
  var vision=DocumentPageRenderer.RenderVision("photo.jpg",photo,1);Assert.Equal("image/jpeg",vision.MediaType);Assert.True(vision.Data.Length<=5_000_000);Assert.True(vision.Width<=3072);Assert.Equal(1,vision.Page);
 }
 [Fact]public void Vision_render_also_normalizes_pdf_pages()
 {
  var vision=DocumentPageRenderer.RenderVision("scan.pdf",Pdf("scan"),1);Assert.Equal("image/jpeg",vision.MediaType);Assert.True(vision.Data.Length<=5_000_000);
 }
}
