using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddOutputTools(Actor a,List<AgentTool> tools)
 {
  if(!a.Has("template.use")||!PrintTarget.SupportedKinds.Any(k=>a.Has(k+".view")&&a.Has(k+".print")))return;
  var target="""{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":SUPPORTED_KINDS},"id":{"type":"string","format":"uuid","description":"与 kind 一致的单据详情 id，不是模板或输出文件 id。"},"revision":{"type":["integer","null"],"minimum":1,"description":"版本号；省略或 null 表示当前版本"}},"required":["kind","id"]}""".Replace("SUPPORTED_KINDS",JsonSerializer.Serialize(PrintTarget.SupportedKinds));
  tools.Add(new("get_document_output_options","读取已查询报价、合同或发货单的打印工作区，返回当前版本、可用发布模板、默认模板及历史输出。历史输出按页返回，需要更早记录时用 nextOutputPage 继续查询。支持已有打印服务的报价、合同和发货单；没有模板时说明缺少模板，不编造输出。",JsonDocument.Parse("{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"target\":"+target+",\"language\":{\"type\":\"string\",\"enum\":[\"zh-CN\",\"en-US\"]},\"outputPage\":{\"type\":\"integer\",\"minimum\":1}},\"required\":[\"target\",\"language\"]}").RootElement.Clone()));
  tools.Add(new("generate_document_output","按用户输出要求生成已有报价、合同或发货单的 Word 或 Excel 文件。本工具只按发布模板出正式单据件；pdf 为 true 时在同一份数据上额外产出一份内置版式的不可变 PDF 载体（约 9 MB，版式与客户上传的 Word 模板不同），只在用户明确要不可改动的文件时置 true，否则 false。例外：合同正文要用于批准，或已批准合同标题更正后重新选用正文时，必须置 true——批准会把 PDF 钉为本版本不可变正文，缺 PDF 的已选正文会被拒绝批准。先 get_document_output_options，使用返回的 target、publicationId；按用户指定、明确默认项或本次明确用途与格式选择模板；仍无法确定时再询问。生成期间推送进度，返回真实状态和文件入口；ready 才能称已生成。文件生成不放入 prepare_operations，须业务保存后再调用。待发货单可生成随货文件，生成或打印不等于确认实际发货。产出卡统一提供“预览并打印”入口，直接近似展示生成的 Word/Excel 模板文件，不需要为了预览重复生成或指定 pdf=true；字体与分页以 Office 为准。下载入口由系统产出卡展示；正文简洁说明生成结果，不重复内部状态枚举或下载路径。",JsonDocument.Parse("{\"type\":\"object\",\"additionalProperties\":false,\"properties\":{\"target\":"+target+",\"publicationId\":{\"type\":\"string\",\"format\":\"uuid\",\"description\":\"get_document_output_options 返回的 templates[].id 或 defaultPublicationId；属于已发布模板，不是模板草稿 id。\"},\"pdf\":{\"type\":\"boolean\"}},\"required\":[\"target\",\"publicationId\",\"pdf\"]}").RootElement.Clone()));
 }
 static string PrintKey(PrintTarget t)=>t.Kind+"/"+t.Id+"/"+(t.Revision??0);
 async Task<(string Text,bool Prepared)> ExecuteOutputTool(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(printing is null)throw new RuleViolation("当前环境尚未配置文件生成服务。");
  var generate=call.Name=="generate_document_output";if(generate)CheckObject(args,"target","publicationId","pdf");else CheckOptional(args,["target","language"],"outputPage");
  var targetNode=args.GetProperty("target");CheckFields(targetNode,"$.target",["kind","id"],["revision"]);
  int? revision=null;
  // An omitted or null revision keeps its existing meaning of "current version"; only a submitted number binds.
  if(targetNode.TryGetProperty("revision",out var revisionNode)&&revisionNode.ValueKind!=JsonValueKind.Null){var requestedRevision=ReadInteger(revisionNode,"$.target.revision");if(requestedRevision is <1 or >int.MaxValue)throw new ToolArgumentsException("$.target.revision",expected:"1～2147483647 的整数版本号；未指定或 JSON null 表示当前版本");revision=(int)requestedRevision;}
  var target=new PrintTarget(ReadText(targetNode.GetProperty("kind"),"$.target.kind"),ReadReference(targetNode.GetProperty("id"),"$.target.id"),revision);target.Validate();
  var version=await run.Read(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;if(!guard.Documents.Any(d=>d.Kind==target.Kind&&d.Id==target.Id))throw new RuleViolation("请先查询并读取输出来源单据。");foreach(var viewer in audience)await DocumentPrintService.Source(db,viewer,target);if(generate){if(!guard.OutputSelections.TryGetValue(PrintKey(target),out var selection)||!selection.Publications.Contains(ReadReference(args.GetProperty("publicationId"),"$.publicationId")))throw new RuleViolation("请先读取当前输出选项，选择可用模板。");return selection.Version;}return 0L;});
  if(!generate){
   var page=args.TryGetProperty("outputPage",out var node)?ReadInteger(node,"$.outputPage"):1;
   if(page is <1 or >int.MaxValue)throw new ToolArgumentsException("$.outputPage",expected:"正整数页码");
   var workspace=await printing.GetAsync(target,ReadText(args.GetProperty("language"),"$.language"),(int)page);
   await run.Write(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);foreach(var viewer in await Audience(db,a,c))await DocumentPrintService.Source(db,viewer,target);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;guard.OutputSelections[PrintKey(target)]=new(workspace.Version,workspace.Templates.Select(t=>t.Id).ToArray());guard.Outputs.UnionWith(workspace.Outputs.Where(o=>o.State=="ready").Select(o=>o.Id));await db.UpdateAgentGuardAsync(a,conversation,guard);return true;});
   return(JsonSerializer.Serialize(DocumentPrintService.AgentOptions(target,workspace),ContextJson),false);
  }
  // The carrier choice joins the key: asking for the same template with and without a PDF is a different file.
  var publication=ReadReference(args.GetProperty("publicationId"),"$.publicationId");var carrier=ReadBoolean(args.GetProperty("pdf"),"$.pdf");
  var key=new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(turn+"/"+PrintKey(target)+"/"+version+"/"+publication+"/"+carrier)).AsSpan(0,16));
  // GenerateAsync opens short transactions before and after rendering; no outer transaction.
  var id=await printing.GenerateAsync(new(target,version,publication,key){Pdf=carrier},token);
  return await run.Write(async(db,a)=>{await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var audience=await Audience(db,a,c);foreach(var viewer in audience)await DocumentPrintService.ReadOutputWithinAsync(db,viewer,id);var output=await DocumentPrintService.ReadOutputWithinAsync(db,a,id);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;guard.Outputs.Add(id);await db.UpdateAgentGuardAsync(a,conversation,guard);return(Text:JsonSerializer.Serialize(new{output=new{output.Id,output.Number,output.State,output.Format,output.Error,output.SourceVersion,canPreview=output.HasOffice,availableFormats=output.State=="ready"?(output.HasPdf?new[]{output.Format,"pdf"}:new[]{output.Format}):Array.Empty<string>()},businessStateChanged=false},ContextJson),Prepared:false);});
 }
}
