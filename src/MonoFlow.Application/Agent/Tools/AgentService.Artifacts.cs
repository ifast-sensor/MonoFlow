using System.Text.Json;
using MonoFlow.Domain;
namespace MonoFlow.Application;
public sealed partial class AgentService
{
 static void AddArtifactTools(List<AgentTool> tools)
 {
  tools.Add(new("prepare_artifact","把小易整理的内容准备成产物文件的待确认草稿。内容与单据无关：不写入任何单据、不占用业务版本、不产生凭证效力，也不能替代打印模板出的正式单据；要做对外正式件用 generate_document_output。blocks 是标题、段落、表格、单据数据段落和图示的混合序列；单据的金额、数量、单价、单号等一律用 document 段落由系统按字段编码读取，不在段落文字里手抄数字。document.fields 使用打印字段字典的编码（如 document.number、customer.name、item.name、item.quantity、item.unit_price），填错会返回该单据类型的可用编码。需要图表或示意图时用 image 段落自己写 SVG：根元素 <svg> 带 viewBox，只用基本图形和文字，不能引用外部图片或脚本，系统会转成 PNG 嵌进四种格式。text/columns/rows 只写自己的说明与结论，可来自模型通用知识与本对话上下文；引用其他来路时在 sources 登记，会话原件填 file、知识检索片段填 chunk，没有就填 []，不虚构来源。确认卡展示完整正文与系统读到的数字，确认后才保存草稿。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{
    "title":{"type":"string","minLength":1,"maxLength":180},
    "layout":{"type":"string","enum":["report","checklist","summary"],"description":"report 报告：分节叙述；checklist 清单：逐条核对；summary 摘要：紧凑结论"},
    "blocks":{"type":"array","minItems":1,"maxItems":200,"items":{"type":"object","additionalProperties":false,"properties":{
      "kind":{"type":"string","enum":["heading","paragraph","table","document","image"],"description":"document 由系统读取单据字段填值，不要用它写自由文字；image 是自己画图表或示意结构"},
      "text":{"type":"string","maxLength":4000,"description":"标题或段落文字；表格与单据数据段落可填空字符串或一句说明；图示填图注或空字符串"},
      "columns":{"type":["array","null"],"maxItems":20,"items":{"type":"string"},"description":"表格表头，1–20 列；非表格填 null"},
      "rows":{"type":["array","null"],"maxItems":500,"items":{"type":"array","items":{"type":"string"}},"description":"表格数据行，每行单元格数须与列数一致；非表格填 null"},
      "target":{"type":["object","null"],"additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","contract","shipment"]},"id":{"type":"string","format":"uuid","description":"与 target.kind 一致的单据详情 id，不是模板或输出文件 id。"},"revision":{"type":["integer","null"],"minimum":1,"description":"版本号；省略或 null 表示当前版本"}},"required":["kind","id","revision"],"description":"单据数据段落的来源；非单据段落填 null"},
      "fields":{"type":["array","null"],"maxItems":40,"items":{"type":"string"},"description":"要读取的字段编码，逐字使用打印字段字典；非单据段落填 null"},
      "svg":{"type":["string","null"],"maxLength":60000,"description":"图示源码：根元素 <svg> 带 viewBox，用 rect/circle/line/path/text 等基本图形，文字即图内标注；非图示段落填 null"}},"required":["kind","text","columns","rows","target","fields","svg"]}},
    "sources":{"type":"array","maxItems":20,"items":{"type":"object","additionalProperties":false,"properties":{"kind":{"type":"string","enum":["quotation","order","contract","shipment","file","chunk"],"description":"来路类型：单据用 quotation/order/contract/shipment，会话原件用 file，知识检索片段用 chunk"},"id":{"type":"string","format":"uuid","description":"与 kind 对应的来源 id；file 使用会话文件 id，chunk 使用 search_knowledge 的 chunkId，其他类型使用单据 id。"}},"required":["kind","id"]}}},
    "required":["title","layout","blocks","sources"]}
   """)));
  tools.Add(new("render_artifact","按已确认的产物草稿 id 与目标格式生成文件，返回真实文件入口。格式按用途选：html 供查看与转发；docx 供用户继续编辑或走签；xlsx 供筛选、排序、求和的明细；pdf 版式固定不可改，但每份都嵌入整套字体、约 9 MB，只在用户明确要不可变文本时选。同一草稿可分别生成不同格式；生成读取已保存正文，不改写内容；要改正文须重新准备草稿。来源单据在生成期间变化会被拒绝而不是悄悄改数字。文件生成不放入 prepare_operations，须先确认草稿。",ToolSchema("""
   {"type":"object","additionalProperties":false,"properties":{"id":{"type":"string","format":"uuid","description":"prepare_artifact 保存后 commit_proposal 返回的 resultId；不是 proposalId 或来源文件 id。"},"format":{"type":"string","enum":ARTIFACT_FORMATS}},"required":["id","format"]}
   """.Replace("ARTIFACT_FORMATS",System.Text.Json.JsonSerializer.Serialize(ArtifactFormats.Declared)))));
 }
 static async Task<(string Text,bool Prepared)> PrepareArtifact(IWorkspace db,Actor requester,Actor executor,IReadOnlyList<Actor> audience,Guid conversation,AgentTurn running,JsonElement args,AgentGuard guard)
 {
  CheckObject(args,"title","layout","blocks","sources");
  var input=new AgentArtifactDraft(Guid.NewGuid(),conversation,running.Id,ReadText(args.GetProperty("layout"),"$.layout"),
   new ArtifactContent(ReadText(args.GetProperty("title"),"$.title"),ReadBlocks(args.GetProperty("blocks"))),ReadArtifactSources(args.GetProperty("sources"),guard,"$.sources"));
  // Authorize with every member's own grants before the preview is built; the confirming actor rechecks on commit.
  foreach(var viewer in audience)await AgentArtifactService.PreviewWithinAsync(db,viewer,input);
  var preview=await AgentArtifactService.PreviewWithinAsync(db,executor,input);
  await AddModuleProposal(db,requester,executor,conversation,running,"artifact","create",input,preview);
  return("产物草稿已准备，等待核对正文与来源；尚未生成文件。",true);
 }
 static IReadOnlyList<ArtifactBlock> ReadBlocks(JsonElement value)
 {
  if(value.ValueKind!=JsonValueKind.Array)throw ArgumentError("$.blocks","内容段落组成的 JSON 数组",value);
  var blocks=new List<ArtifactBlock>();var index=0;
  foreach(var item in value.EnumerateArray())
  {
   var path=$"$.blocks[{index++}]";CheckObjectAt(item,path,"kind","text","columns","rows","target","fields","svg");
   var kind=ReadText(item.GetProperty("kind"),path+".kind");
   var text=ReadOptionalText(item.GetProperty("text"),path+".text");
   ArtifactTable? table=null;ArtifactData? data=null;string? svg=null;
   if(kind=="image")
   {
    svg=ReadOptionalText(item.GetProperty("svg"),path+".svg");
    if(string.IsNullOrWhiteSpace(svg))throw ArgumentError(path+".svg","图示的 SVG 源码：根元素 <svg> 并带 viewBox",item.GetProperty("svg"));
   }
   if(kind=="table")
   {
    var columns=ReadStrings(item.GetProperty("columns"),path+".columns")??Array.Empty<string>();
    var rowNodes=item.GetProperty("rows");if(rowNodes.ValueKind!=JsonValueKind.Array)throw ArgumentError(path+".rows","表格行组成的 JSON 数组，或 null",rowNodes);
    var rows=new List<IReadOnlyList<string>>();var row=0;
    foreach(var cells in rowNodes.EnumerateArray())
    {
     if(cells.ValueKind!=JsonValueKind.Array)throw ArgumentError($"{path}.rows[{row}]","一行单元格组成的字符串数组",cells);
     var values=new List<string>();var cell=0;row++;
     foreach(var entry in cells.EnumerateArray())values.Add(ReadText(entry,$"{path}.rows[{row-1}][{cell++}]"));
     rows.Add(values);
    }
    table=new ArtifactTable(columns.ToArray(),rows);
   }
   if(kind=="document")
   {
    var target=item.GetProperty("target");if(target.ValueKind==JsonValueKind.Null)throw ArgumentError(path+".target","来源单据对象 {kind,id,revision}；单据数据段落必填",target);
    CheckObjectAt(target,path+".target","kind","id","revision");
    var codes=ReadStrings(item.GetProperty("fields"),path+".fields")??throw ArgumentError(path+".fields","字段编码数组，逐字使用返回的 availableFields",item.GetProperty("fields"));
    int? revision=null;
    if(target.GetProperty("revision").ValueKind!=JsonValueKind.Null)revision=(int)ReadInteger(target.GetProperty("revision"),path+".target.revision");
    data=new ArtifactData(ReadText(target.GetProperty("kind"),path+".target.kind"),ReadReference(target.GetProperty("id"),path+".target.id"),revision,codes);
   }
   blocks.Add(new ArtifactBlock(kind,text,table,data,svg));
  }
  return blocks;
 }
 static string ReadOptionalText(JsonElement value,string path)=>value.ValueKind==JsonValueKind.Null?"":ReadText(value,path);
 static IReadOnlyList<string>? ReadStrings(JsonElement value,string path)
 {
  if(value.ValueKind==JsonValueKind.Null)return null;
  if(value.ValueKind!=JsonValueKind.Array)throw ArgumentError(path,"字符串数组，或 null",value);
  var list=new List<string>();var i=0;foreach(var item in value.EnumerateArray())list.Add(ReadText(item,$"{path}[{i++}]"));
  return list;
 }
 static IReadOnlyList<ArtifactSource> ReadArtifactSources(JsonElement value,AgentGuard guard,string path)
 {
  if(value.ValueKind!=JsonValueKind.Array)throw ArgumentError(path,"来源单据组成的 JSON 数组；无来源填 []",value);
  var list=new List<ArtifactSource>();var i=0;
  foreach(var item in value.EnumerateArray())
  {
   var at=$"{path}[{i++}]";CheckObjectAt(item,at,"kind","id");
   var kind=ReadText(item.GetProperty("kind"),at+".kind");var source=new ArtifactSource(kind,ReadReference(item.GetProperty("id"),at+".id"));
   // A citation must be something this conversation actually read; the guard is the only honest list.
   var known=kind switch
   {
    "quotation" or "order" or "contract" or "shipment"=>guard.Documents.Any(d=>d.Kind==kind&&d.Id==source.Id),
    "file"=>guard.Files.Contains(source.Id),
    "chunk"=>guard.Knowledge.Any(k=>k.ChunkId==source.Id),
    _=>false
   };
   if(!known)throw new ToolArgumentsException(at,expected:"kind 与 id 逐字使用本对话已查询的单据、会话文件或检索片段；没有来源就填 []",actual:"来源未在本对话查询或类型不支持");
   list.Add(source);
  }
  return list;
 }
 static async Task ReadArtifactProposal(IWorkspace db,Actor a,AgentProposal p)
 {
  await AgentArtifactService.PreviewWithinAsync(db,a,JsonSerializer.Deserialize<AgentArtifactDraft>(p.PayloadJson)!);
  if(p.State=="confirmed"&&p.ResultId is Guid id)await AgentArtifactService.ReadableWithinAsync(db,a,id,"");
 }
 static async Task<Guid> ConfirmArtifact(IWorkspace db,Actor a,AgentProposal p,bool record)
 {
  var input=JsonSerializer.Deserialize<AgentArtifactDraft>(p.PayloadJson)!;
  var preview=await AgentArtifactService.PreviewWithinAsync(db,a,input);
  if(!await ModulePreviewMatches(db,a,p,preview,record))return Guid.Empty;
  var id=await AgentArtifactService.SaveWithinAsync(db,a,input);
  // Only a confirmed draft becomes renderable in this conversation.
  var c=await Access(db,a,p.ConversationId);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;guard.Artifacts.Add(id);
  await db.UpdateAgentGuardAsync(a,p.ConversationId,guard);
  if(record)await db.ChangeAgentProposalAsync(a,p.Id,"confirmed",id,preview.Title);
  return id;
 }
 async Task<(string Text,bool Prepared)> ExecuteArtifactRender(Guid conversation,Guid turn,AgentCall call,JsonElement args,CancellationToken token)
 {
  if(artifacts is null)throw new RuleViolation("当前环境尚未配置产物生成服务。");
  CheckObject(args,"id","format");
  var id=ReadReference(args.GetProperty("id"),"$.id");var format=ReadText(args.GetProperty("format"),"$.format");
  // Rendering reads the saved draft, so every member must already be able to open that draft and its sources.
  await run.Read(async(db,a)=>
  {
   await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);var guard=JsonSerializer.Deserialize<AgentGuard>(c.GuardJson)!;
   if(!guard.Artifacts.Contains(id))throw new RuleViolation("请先准备并确认产物草稿，使用返回的草稿 id。");
   foreach(var viewer in await Audience(db,a,c))await AgentArtifactService.ReadableWithinAsync(db,viewer,id,"");
   return true;
  });
  var file=await artifacts.RenderAsync(new RenderArtifact(id,format),token);
  await run.Read(async(db,a)=>
  {
   await Running(db,a,conversation,turn);var c=await Access(db,a,conversation);
   foreach(var viewer in await Audience(db,a,c))await AgentArtifactService.ReadableWithinAsync(db,viewer,id,format);
   return true;
  });
  // The receipt carries the reference only; the download entry is rendered by the system's output card.
  return(JsonSerializer.Serialize(new{artifact=new{Id=file.ArtifactId,file.Title,file.Layout,file.Format,file.Size,file.ContentHash},businessStateChanged=false},ContextJson),false);
 }
}
