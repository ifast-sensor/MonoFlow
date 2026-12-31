using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static void AddWordTools(Actor actor,List<AgentTool> tools)
 {
  if(actor.IsCustomer)return;
  tools.Add(new("inspect_word","检查 DOCX 正文、表格单元格、页眉页脚的文字和可用编辑操作。返回 source.sha256、blockId、原文、位置及限制。query 可按原文检索，offset 从0开始，每次最多40段，按 nextOffset 续读；blockId 只对该哈希有效，段落序号不是页码。只读。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"query":{"type":"string","maxLength":200},"offset":{"type":"integer","minimum":0,"maximum":20000}},"required":["source"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
  tools.Add(new("edit_word","直接编辑已有 DOCX 的局部内容，输出新文件。replace_text 用 blockId 与段内唯一的 expectedText 定位，text 为新文字（空串删除该段文字）；支持跨普通文字片段，新文字继承起点样式，其余样式保留。insert_before/insert_after 在普通正文段落前后插入，delete_paragraph 删除普通正文段落；这三项的 expectedText 须是锚点完整原文，删除时 text 省略或为空。每项 text 为一个段落、不含换行。整批基于同一原件定位，重叠操作拒绝；单次最多30项、原件和输出20MB以内。仅执行 inspect_word 返回的可用操作；不编辑域、修订、链接、图片、控件、签名或保护文档，不调整表格结构。修改可能改变分页，下载副本核对。原件与业务数据不变，正式单据应通过业务数据和模板重新生成。直接生成新会话 fileId，可继续存入资料库或关联业务附件，不需要确认。独立调用，不放入 prepare_operations。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"sha256":{"type":"string","minLength":64,"maxLength":64,"description":"inspect_word 返回的 source.sha256"},"name":{"type":"string","minLength":6,"maxLength":180,"description":"输出文件名，以 .docx 结尾"},"edits":{"type":"array","minItems":1,"maxItems":30,"items":{"type":"object","additionalProperties":false,"properties":{"operation":{"type":"string","enum":["replace_text","insert_before","insert_after","delete_paragraph"]},"blockId":{"type":"string","description":"inspect_word 返回的原件段落 blockId"},"expectedText":{"type":"string","maxLength":8000,"description":"替换时填该段唯一命中的原文；段落增删时填锚点完整原文"},"text":{"type":"string","maxLength":8000,"description":"新文字；删除段落时省略或为空"}},"required":["operation","blockId","expectedText"]}}},"required":["source","sha256","name","edits"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
 }
 async Task<(string Text,bool Prepared)> ExecuteWordTool(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(wordEditor is null)throw new RuleViolation("Word 编辑服务未配置。","word_unavailable");
  var editing=call.Name=="edit_word";var input=args;
  if(editing)CheckOptional(input,["source","sha256","name","edits"]);else CheckOptional(input,["source"],"query","offset");
  var source=input.GetProperty("source").Deserialize<FileEditSource>(Json)??throw new RuleViolation("Word 来源无效。","word_parameters");
  var file=await ReadFileEditSourceAsync(conversation,turn,call.Name,source,"word");
  if(!editing){
   var query=input.TryGetProperty("query",out var q)?ReadText(q,"$.query"):"";var offset=input.TryGetProperty("offset",out var o)?checked((int)ReadInteger(o,"$.offset")):0;
   var inspection=await wordEditor.InspectAsync(file.Data,query,offset,token);
   return await run.Write(async(db,a)=>{
    var context=await FileEditContext(db,a,conversation,turn,call.Name);await RecheckFileEditSource(db,context.Audience,conversation,source,file,"word");
    await RememberFileEditSource(db,a,context.Conversation,source);token.ThrowIfCancellationRequested();
    return(JsonSerializer.Serialize(new{source=new{source.Kind,source.Id,file.Name,file.Sha256},inspection,nextOffset=offset+inspection.Blocks.Count<inspection.TotalBlocks?(int?)(offset+inspection.Blocks.Count):null},ContextJson),false);
   });
  }
  if(ReadText(input.GetProperty("sha256"),"$.sha256")!=file.Sha256)throw new RuleViolation("原件哈希不匹配，请重新检查。","document_integrity_failed");
  var name=FileEditName(ReadText(input.GetProperty("name"),"$.name"),".docx");
  var edits=input.GetProperty("edits").Deserialize<WordEdit[]>(Json)??throw new RuleViolation("缺少 Word 修改内容。","word_parameters");
  var result=await wordEditor.EditAsync(file.Data,edits,token);token.ThrowIfCancellationRequested();KnowledgeService.Validate(name,result.Data);
  var hash=Convert.ToHexString(SHA256.HashData(result.Data));
  return await SaveFileEditResultAsync(conversation,turn,call.Name,"word",source,file,Guid.NewGuid(),name,result.Data,hash,token);
 }
}
