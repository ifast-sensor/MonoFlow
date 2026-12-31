using System.Security.Cryptography;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;

public sealed partial class AgentService
{
 static void AddExcelTools(Actor actor,List<AgentTool> tools)
 {
  if(actor.IsCustomer)return;
  tools.Add(new("inspect_excel","检查 XLSX 的工作表、有效范围、末行、隐藏状态及编辑限制。指定 sheet 和 range（如 A1:D8）可读取普通值、数字格式、公式和缓存值，每次最多64格；省略 sheet 返回工作表概览，省略 range 默认 A1:H8。值过长会截断并标记 truncated；公式缓存可能过期，未重新计算。返回 source.sha256 用于修改校验。只读。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"sheet":{"type":"string","maxLength":31},"range":{"type":"string","maxLength":25}},"required":["source"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
  tools.Add(new("edit_excel","直接修改已有 XLSX 的局部内容，输出新文件。每项从 sheet 的 startCell 起写入 rows 二维矩形，各行列数须相同。set_values 接受文字、数字、布尔值或 null（清空），编号007及超过15位有效数字的编号须用字符串；以=开头的字符串仍是文字。set_formulas 接受公式字符串或 null，支持普通本地/跨表单元格引用、运算符和 inspection.supportedFunctions 中的函数，不支持外部引用、命名公式、数组或扩展函数。单次最多20个不重叠区域、总计200格，文件20MB以内。只修改检查结果允许的单元格；原有样式保留，新格使用默认样式。追加数据用有效范围末行后的空白区域，不插入整行，不自动扩展表格、筛选或打印区域。每次修改会清除工作簿公式缓存，Excel/WPS 打开后重算；不声称已核对计算结果。原件与业务数据不变；正式单据应通过业务数据和模板重新生成。直接生成新会话 fileId，可继续用于附件或资料版本，不需要确认。独立调用，不放入 prepare_operations。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"source":SOURCE,"sha256":{"type":"string","minLength":64,"maxLength":64,"description":"inspect_excel 返回的 source.sha256"},"name":{"type":"string","minLength":6,"maxLength":180,"description":"新文件名，以 .xlsx 结尾"},"edits":{"type":"array","minItems":1,"maxItems":20,"items":{"type":"object","additionalProperties":false,"properties":{"operation":{"type":"string","enum":["set_values","set_formulas"]},"sheet":{"type":"string","minLength":1,"maxLength":31,"description":"检查结果中的完整工作表名称"},"startCell":{"type":"string","pattern":"^[A-Z]{1,3}[1-9][0-9]{0,6}$","description":"矩形左上角，如 B3"},"rows":{"type":"array","minItems":1,"maxItems":200,"items":{"type":"array","minItems":1,"maxItems":200,"items":{"type":["string","number","boolean","null"]}},"description":"按行排列的值；null 清空，空字符串保留为空文字。各行列数相同"}},"required":["operation","sheet","startCell","rows"]}}},"required":["source","sha256","name","edits"]}
   """.Replace("SOURCE",FileEditSourceSchema))));
 }
 async Task<(string Text,bool Prepared)> ExecuteExcelTool(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(excelEditor is null)throw new RuleViolation("Excel 编辑服务未配置。","excel_unavailable");
  var editing=call.Name=="edit_excel";var input=args;
  if(editing)CheckOptional(input,["source","sha256","name","edits"]);else CheckOptional(input,["source"],"sheet","range");
  var source=input.GetProperty("source").Deserialize<FileEditSource>(Json)??throw new RuleViolation("Excel 来源无效。","excel_parameters");
  var file=await ReadFileEditSourceAsync(conversation,turn,call.Name,source,"excel");
  if(!editing){
   var sheet=input.TryGetProperty("sheet",out var s)?ReadText(s,"$.sheet"):"";var range=input.TryGetProperty("range",out var r)?ReadText(r,"$.range"):"";
   var inspection=await excelEditor.InspectAsync(file.Data,sheet,range,token);
   return await run.Write(async(db,a)=>{
    var context=await FileEditContext(db,a,conversation,turn,call.Name);await RecheckFileEditSource(db,context.Audience,conversation,source,file,"excel");
    await RememberFileEditSource(db,a,context.Conversation,source);token.ThrowIfCancellationRequested();
    return(JsonSerializer.Serialize(new{source=new{source.Kind,source.Id,file.Name,file.Sha256},inspection},ContextJson),false);
   });
  }
  if(ReadText(input.GetProperty("sha256"),"$.sha256")!=file.Sha256)throw new RuleViolation("原件哈希不匹配，请重新检查。","document_integrity_failed");
  var name=FileEditName(ReadText(input.GetProperty("name"),"$.name"),".xlsx");var edits=input.GetProperty("edits").Deserialize<ExcelEdit[]>(Json)??throw new RuleViolation("缺少 Excel 修改内容。","excel_parameters");
  var result=await excelEditor.EditAsync(file.Data,edits,token);token.ThrowIfCancellationRequested();KnowledgeService.Validate(name,result.Data);
  var hash=Convert.ToHexString(SHA256.HashData(result.Data));
  return await SaveFileEditResultAsync(conversation,turn,call.Name,"excel",source,file,Guid.NewGuid(),name,result.Data,hash,token);
 }
}
