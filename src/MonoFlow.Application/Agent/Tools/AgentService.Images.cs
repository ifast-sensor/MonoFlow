using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddImageTools(Actor actor,List<AgentTool> tools)
 {
  if(actor.IsCustomer)return;
  tools.Add(new("optimize_image","优化已有 JPEG/PNG 的体积和拍摄方向，保留文字可读性、比例与透明背景，不裁剪、不改内容、不放大。source 使用通用文件来源引用，可处理有权限的会话图片、资料原件和单据图片，无需重新上传或先做 OCR。读取和优化相互独立。usage 默认 document，用于合同、回单、截图等，长边上限3840；product 用于产品展示图，上限2560。新上传图片已自动优化，通常无需再调用；无须优化时返回 unchanged，不重复生成。处理结果直接保存为可下载的会话文件，resultId 可继续用于入库或关联单据，不需要确认，也不放入 prepare_operations。优化不替换或删除原件，关联附件或替换凭证请使用对应工具。",ToolSchema("""
  {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"usage":{"type":"string","enum":["document","product"],"description":"默认 document 保留文档小字；product 适用于普通产品展示照片。"},"name":{"type":"string","maxLength":180,"description":"可选结果文件名，保留来源的 .png/.jpg/.jpeg 扩展名；省略自动命名。"}},"required":["source"]}
  """.Replace("SOURCE",FileEditSourceSchema))));
 }
 async Task<(string Text,bool Prepared)> ExecuteImageTool(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(images is null)throw new RuleViolation("图片优化服务未配置。");
  CheckOptional(args,["source"],"usage","name");var source=args.GetProperty("source").Deserialize<FileEditSource>(Json)??throw new RuleViolation("图片来源无效。");
  var file=await ReadFileEditSourceAsync(conversation,turn,call.Name,source,"image");
  var usage=args.TryGetProperty("usage",out var u)?ReadText(u,"$.usage"):"document";
  if(usage is not("document" or "product"))throw new ToolArgumentsException("$.usage",expected:"document 或 product");
  var result=await images.OptimizeAsync(file.Data,usage=="product"?ImageUsage.Product:ImageUsage.Document,token);token.ThrowIfCancellationRequested();
  if(!result.Changed)return await run.Write(async(db,a)=>{
   var context=await FileEditContext(db,a,conversation,turn,call.Name);await RecheckFileEditSource(db,context.Audience,conversation,source,file,"image");await RememberFileEditSource(db,a,context.Conversation,source);token.ThrowIfCancellationRequested();
   return(JsonSerializer.Serialize(new{status="unchanged",source,result.Width,result.Height,size=file.Size,businessSaved=false,requiresUserConfirmation=false,guidance="当前图片已适合使用，无需为压缩重新上传或替换；可继续使用当前来源。"},ContextJson),false);
  });
  var extension=Path.GetExtension(file.Name);var stem=Path.GetFileNameWithoutExtension(file.Name);var name=FileEditName(args.TryGetProperty("name",out var n)?ReadText(n,"$.name"):stem[..Math.Min(150,stem.Length)]+"-优化"+extension,extension);
  KnowledgeService.Validate(name,result.Data);var saved=await SaveFileEditResultAsync(conversation,turn,call.Name,"image",source,file,Guid.NewGuid(),name,result.Data,Convert.ToHexString(SHA256.HashData(result.Data)),token);
  var receipt=JsonNode.Parse(saved.Text)!;receipt["optimization"]=JsonSerializer.SerializeToNode(new{beforeBytes=file.Size,afterBytes=result.Data.LongLength,result.Width,result.Height,usage},ContextJson);
  return(receipt.ToJsonString(),false);
 }
}
