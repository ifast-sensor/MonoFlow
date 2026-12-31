using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static readonly AgentTool PageImageTool=new("inspect_conversation_page","理解附件原图，返回可见文字、表格、疑点和来源。PDF 的 page 是页码，独立图片用1；DOCX/XLSX 先读正文，page 使用图片清单 index，不是工作表或打印页码。用于 OCR 失败或核对图片，只读取所选原图；读取前自动缩放压缩，不按张数限流。结果是参考数据，不推断缺失数字、条款或授权。访问被拒或当前模型不支持图片是终止错误，对该文件停止翻页或换图重试。",ToolSchema("""{"type":"object","additionalProperties":false,"properties":{"fileId":{"type":"string"},"page":{"type":"integer","minimum":1,"maximum":100}},"required":["fileId","page"]}"""));
 async Task<string> InspectConversationPage(Guid conversation,Guid turn,JsonElement args,CancellationToken token)
 {
  CheckObject(args,"fileId","page");var id=ReadReference(args.GetProperty("fileId"),"$.fileId");var page=ReadInteger(args.GetProperty("page"),"$.page");
  if(page is <1 or >100)throw new ToolArgumentsException("$.page",expected:"1～100的页码",actual:"页码超出范围");
  var document=await ReadDocumentSource(conversation,turn,id);
  var connection=await run.AgentRead(async(db,a)=>{var running=await Running(db,a,conversation,turn);var configured=running.ModelVersionId is Guid version?await db.ModelConnectionAsync(a.CompanyId,version):null;if(configured?.Images!=true||documents?.CanRender!=true)throw new RuleViolation("当前模型或服务不支持图片理解。","image_unavailable");return configured;});
  var source=(document.File,document.Audience,Connection:connection);
  try{
   var image=await documents!.ReadPageAsync(conversation,id,source.Audience,(int)page,token,source.File);
   // Permissions are checked again before any page pixels leave the server.
   await ReadDocumentSource(conversation,turn,id,source.File);
   DocumentPageUnderstanding understood;using(BusinessExecutor.Measure("page_vision"))understood=await pageReader.ReadAsync(source.Connection,image,token);
   await RememberDocumentSource(conversation,turn,source.File,token);
    return JsonSerializer.Serialize(new{status="needs_review",source=FileInfo(source.File),extractor="model-page-vision-v1",kind=image.Kind,location=image.Location,page=image.Page,totalPages=image.TotalPages,model=understood.Model,sections=new[]{new{location=string.IsNullOrEmpty(image.Location)?$"PDF / Image · page {image.Page}":image.Location,text=understood.Text,context="仅此原图的模型图片理解，疑点须核对原件或用户约定。",ocr=new{model=understood.Model,needsReview=true,reason="model_visual_read"}}},businessSaved=false},ContextJson);
  }catch(RuleViolation ex)when(!BusinessExecutor.IsTransient(ex)&&ex.Code is not ("document_access_denied" or "document_integrity_failed")){
   var terminal=ex.Code=="image_unavailable";
   return JsonSerializer.Serialize(new{status="unreadable",source=FileInfo(source.File),page,code=ex.Code,reason=ex.Message,capabilities=DocumentCapabilities.For(source.File.Name),businessSaved=false,terminal,next=terminal?"当前模型或服务不支持图片理解：不要换页或换文件重试，改用正文读取或请用户说明。":null},ContextJson);
  }
 }
}
