using static MonoFlow.Application.BusinessAgentQueries;
using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static void AddPdfTools(Actor actor,List<AgentTool> tools)
 {
  if(actor.IsCustomer)return;

  tools.Add(new("inspect_pdf","检查 PDF 可编辑文字块与布局，供局部修改使用，不做 OCR。理解会话附件正文用 read_conversation_file，扫描页或原图核对用 inspect_conversation_page；单据附件正文用 read_document_attachment。返回 source.sha256、objectId、原文、字号和边界；文字块标识只对该哈希有效。page 从 1 开始，offset 从 0 开始，按回执容量返回最多 80 块，以实际 nextOffset 续读。坐标单位为点，原点在页面左下角；扫描页无可替换文字，空 blocks 不代表页面无内容。只读。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"page":{"type":"integer","minimum":1,"maximum":100},"offset":{"type":"integer","minimum":0,"maximum":20000}},"required":["source","page"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
  tools.Add(new("edit_pdf","直接对 PDF 做局部文字替换或选页重排，生成通过校验的新文件。edits 使用 inspect_pdf 返回的原始页码和 objectId；多个相邻块按连续 objectId 升序，其原文逐字拼接为 expectedText。仅支持同一行普通水平文字，不自动缩字或挤占相邻内容；修改处使用随包中文字体。pages 按输出顺序填写原始页码，可重复，省略保留全部页；例如 [3,1] 提取第3页和第1页。选页副本仅保留页面，不保留文档级书签和附件。最多修改30处；20MB/100页以内。暂不处理加密、数字签名、表单和除链接外的批注；目录/网址链接会随页面保留。原件与业务数据不变；正式单据应修改业务数据后重新生成。直接生成新会话 fileId，可供资料新版本、产品资料入库或附件关联工具继续使用，不需要确认。此工具独立调用，不放入 prepare_operations。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"sha256":{"type":"string","minLength":64,"maxLength":64,"description":"inspect_pdf 返回的 source.sha256"},"name":{"type":"string","minLength":5,"maxLength":180,"description":"修改结果文件名，以 .pdf 结尾"},"edits":{"type":"array","maxItems":30,"items":{"type":"object","additionalProperties":false,"properties":{"page":{"type":"integer","minimum":1,"maximum":100},"objectIds":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"integer","minimum":0}},"expectedText":{"type":"string","minLength":1,"maxLength":4000},"text":{"type":"string","minLength":1,"maxLength":1000,"description":"替换后的完整单行文字"}},"required":["page","objectIds","expectedText","text"]}},"pages":{"type":"array","minItems":1,"maxItems":100,"items":{"type":"integer","minimum":1,"maximum":100}}},"required":["source","sha256","name"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
 }
 async Task<(string Text,bool Prepared)> ExecutePdfTool(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(pdfEditor is null)throw new RuleViolation("PDF 处理服务未配置。","pdf_worker_unavailable");
  var editing=call.Name=="edit_pdf";var input=args;
  if(editing)CheckOptional(input,["source","sha256","name"],"edits","pages");else CheckOptional(input,["source","page"],"offset");
  var source=input.GetProperty("source").Deserialize<FileEditSource>(Json)??throw new RuleViolation("PDF 来源无效。","pdf_parameters");
  var file=await ReadFileEditSourceAsync(conversation,turn,call.Name,source,"pdf");
  var hash=editing?ReadText(input.GetProperty("sha256"),"$.sha256"):file.Sha256;
  if(hash!=file.Sha256)throw new RuleViolation("PDF 原件哈希不匹配，请重新检查。","document_integrity_failed");
  if(!editing){
   var page=checked((int)ReadInteger(input.GetProperty("page"),"$.page"));var offset=input.TryGetProperty("offset",out var offsetNode)?checked((int)ReadInteger(offsetNode,"$.offset")):0;
   var inspection=await pdfEditor.InspectAsync(file.Data,page,offset,token);
   return await run.Write(async(db,a)=>{
    var context=await FileEditContext(db,a,conversation,turn,call.Name);await RecheckFileEditSource(db,context.Audience,conversation,source,file,"pdf");
    await RememberFileEditSource(db,a,context.Conversation,source);token.ThrowIfCancellationRequested();
    return(JsonSerializer.Serialize(PdfInspectionResult(new{source.Kind,source.Id,file.Name,file.Sha256},inspection),ContextJson),false);
   });
  }
  var name=FileEditName(ReadText(input.GetProperty("name"),"$.name"),".pdf");
  var edits=input.TryGetProperty("edits",out var editNode)?editNode.Deserialize<PdfTextEdit[]>(Json)??[]:[];
  var pages=input.TryGetProperty("pages",out var pageNode)?pageNode.Deserialize<int[]>(Json):null;
  var plan=new PdfEditPlan(edits,pages);var result=await pdfEditor.EditAsync(file.Data,plan,token);token.ThrowIfCancellationRequested();
  KnowledgeService.Validate(name,result.Data);
  var resultHash=Convert.ToHexString(SHA256.HashData(result.Data));
  return await SaveFileEditResultAsync(conversation,turn,call.Name,"pdf",source,file,Guid.NewGuid(),name,result.Data,resultHash,token);
 }
 internal static object PdfInspectionResult(object source,PdfInspection inspection)
 {
  object Render(IReadOnlyList<PdfTextBlock> blocks)=>new{source,inspection=inspection with{Blocks=blocks},nextOffset=inspection.Offset+blocks.Count<inspection.TotalBlocks?(int?)(inspection.Offset+blocks.Count):null};
  return Render(BoundedToolItems(inspection.Blocks,Render));
 }
}
