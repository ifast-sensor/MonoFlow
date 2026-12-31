using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Template_metadata_upgrade_preserves_mapping_and_agent_reads_formula_and_images()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var inspector=new OfficeTemplateInspector();
  var service=new TemplateService(current,f.Db,inspector,new ChatTemplateAnalyzer());
  var bytes=ExcelTemplateCompatibilityTests.Workbook(true);var id=Guid.NewGuid();
  await service.UploadAsync(new(id,0,Guid.NewGuid(),"quotation","Excel fixture"),"fixture.xlsx",new MemoryStream(bytes));
  var t=await service.GetAsync(id);var mapping=TemplateIntakeTests.GoodMapping("quotation",inspector.Inspect("plain.xlsx",TemplateIntakeTests.Sample("quotation","xlsx")));
  await service.SaveMappingAsync(id,t.Version,mapping,false);t=await service.GetAsync(id);
  var legacy=inspector.Inspect("fixture.xlsx",bytes);legacy.Parser=TemplateStructure.ParserPrefix+"0";legacy.Images=[];legacy.Nodes=legacy.Nodes.Select(n=>n with{Formula=null}).ToList();legacy.Blockers=["旧版公式限制"];
  await f.Sql.ExecuteAsync("UPDATE print_template_revisions SET structure_json=@json WHERE id=@Id",new{json=JsonSerializer.Serialize(legacy),Id=t.RevisionId});
  var fresh=await service.GetAsync(id);var enriched=JsonSerializer.Deserialize<TemplateStructure>(fresh.StructureJson)!;
  Assert.Equal(t.Version,fresh.Version);Assert.Equal(t.MappingJson,fresh.MappingJson);Assert.Equal(t.RevisionId,fresh.RevisionId);Assert.Equal(bytes,(await service.DownloadAsync(t.RevisionId)).Data);
  Assert.Empty(enriched.Blockers);Assert.Single(enriched.Images);Assert.Contains(enriched.Nodes,n=>n.Formula=="B20*C20");
  var chat=await new TemplateConversationService(current,f.Db).CreateAsync(id);
  var brain=new ReplyCheckBrain([TemplateCall("read_print_template_mapping",new{}),TemplateCall("propose_template_patch",new{reason="明确清除旧样张",bindings=new[]{new{key="xl/worksheets/sheet1.xml/A21",field="$clear",prefix="",suffix=""}}}),Final("已读取完整上下文。")]);
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"读取模板");
  var view=await agent.GetAsync(chat);Assert.True(view.Turns.Last().State=="ready",view.Turns.Last().Error);
  var toolsJson=string.Join("\n",brain.Requests.SelectMany(r=>JsonSerializer.SerializeToElement(r).EnumerateArray().Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>m.GetProperty("content").GetString())));
  Assert.True(toolsJson.Contains("B20*C20"),toolsJson);
  Assert.Contains("formulaPolicy",JsonSerializer.Serialize(brain.Requests));
  var readResult=brain.Requests.SelectMany(r=>JsonSerializer.SerializeToElement(r).EnumerateArray().Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>JsonDocument.Parse(m.GetProperty("content").GetString()!).RootElement)).First(r=>r.TryGetProperty("nodes",out _));
  Assert.Empty(readResult.GetProperty("template").GetProperty("rowRoles").EnumerateObject());
  var patchResult=brain.Requests.SelectMany(r=>JsonSerializer.SerializeToElement(r).EnumerateArray().Where(m=>m.GetProperty("role").GetString()=="tool").Select(m=>JsonDocument.Parse(m.GetProperty("content").GetString()!).RootElement)).First(r=>r.TryGetProperty("patchId",out _));
  Assert.True(patchResult.TryGetProperty("reviewAfterApply",out var review));Assert.Empty(review.GetProperty("missingRequiredGroups").EnumerateArray());
  Assert.Equal(t.MappingJson,(await service.GetAsync(id)).MappingJson);
  Assert.Single(await new TemplateConversationService(current,f.Db).PatchesAsync(chat));
 });
 [PostgreSqlFact]public Task Template_fixed_text_tool_stores_reviewable_patch_without_editing_source()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var inspector=new OfficeTemplateInspector();var service=new TemplateService(current,f.Db,inspector,new ChatTemplateAnalyzer());
  var bytes=TemplateIntakeTests.Sample("shipment","xlsx");var id=Guid.NewGuid();await service.UploadAsync(new(id,0,Guid.NewGuid(),"shipment","Literal fixture"),"fixture.xlsx",new MemoryStream(bytes));
  var t=await service.GetAsync(id);var structure=JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!;var node=structure.Nodes.Single(n=>n.Text.Contains("SAMPLE_PRIVATE"));
  var chat=await new TemplateConversationService(current,f.Db).CreateAsync(id);const string text="收货说明\n核对数量后签字";
  var brain=new ReplyCheckBrain([TemplateCall("read_print_template_mapping",new{}),TemplateCall("propose_template_patch",new{reason="用户指定固定说明",bindings=new[]{new{key=node.Key,field="$text",prefix="",suffix="",text}}}),Final("修改建议已准备。")]);
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"把这处固定文字改成收货说明和核对数量后签字");
  var saved=Assert.Single(await new TemplateConversationService(current,f.Db).PatchesAsync(chat));var patch=JsonSerializer.Deserialize<TemplatePatch>(saved.PatchJson)!;
  Assert.Equal(text,Assert.Single(patch.Bindings).Text);Assert.Equal(t.MappingJson,(await service.GetAsync(id)).MappingJson);Assert.Equal(bytes,(await service.DownloadAsync(t.RevisionId)).Data);
  var mapping=TemplatePatchRules.Apply(patch,structure,"shipment",TemplateMapping.Empty(structure));await service.SaveMappingAsync(id,t.Version,mapping,false);
  Assert.Equal(text,JsonSerializer.Deserialize<TemplateMapping>((await service.GetAsync(id)).MappingJson)!.Bindings.Single(b=>b.Key==node.Key).Text);
 });
 [Fact]public void Template_tools_require_management_and_do_not_expose_publication_or_batch_writes()
 {
  var full=new Actor(Guid.NewGuid(),Guid.NewGuid(),"fixture",true,[new("template.manage",DataScope.All)]);
  var names=new[]{"list_print_templates","import_print_template","analyze_print_template"};var tools=AgentService.AvailableTools(full);
  Assert.All(names,name=>Assert.Contains(tools,t=>t.Name==name));
  Assert.All(names,name=>Assert.DoesNotContain(AgentService.AvailableTools(full with{Grants=[]}),t=>t.Name==name));
  Assert.DoesNotContain(tools,t=>t.Name=="publish_print_template");Assert.Equal(AgentToolEffect.AuxiliaryWrite,tools.Single(t=>t.Name=="import_print_template").Effect);
 }
 [PostgreSqlFact]public Task Chat_imports_and_analyzes_all_template_kinds_without_publishing_or_modifying_originals()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var analyzer=new ChatTemplateAnalyzer();var service=new TemplateService(current,f.Db,new OfficeTemplateInspector(),analyzer);
  foreach(var kind in new[]{"quotation","contract","shipment"})foreach(var format in new[]{"docx","xlsx"})
  {
   var chat=await f.Agent.CreateAsync();var bytes=TemplateIntakeTests.Sample(kind,format);var file=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"sample."+format,new MemoryStream(bytes));
   var brain=new TemplateChatBrain(file,kind);var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"把上传的文件整理成可复用模板");var view=await agent.GetAsync(chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Empty(view.Proposals);
   var t=Assert.Single(await service.ListAsync(kind),t=>t.Name==kind+"-"+file);t=await service.GetAsync(t.Id);Assert.Equal("needs_review",t.State);Assert.Equal(1,t.Revision);Assert.Null(t.PublishedId);Assert.NotEmpty(JsonSerializer.Deserialize<TemplateMapping>(t.MappingJson)!.Bindings);
   Assert.Equal(bytes,(await service.DownloadAsync(t.RevisionId)).Data);Assert.Equal(bytes,(await new ConversationAttachmentService(current,f.Db).DownloadAsync(file)).Data);
   var refs=view.Events.SelectMany(e=>e.Templates).ToArray();Assert.Equal(3,refs.Length);Assert.All(refs,r=>Assert.Equal(t.Id,r.Id));Assert.Equal("needs_review",refs.Last().State);Assert.Equal(t.Version,refs.Last().Version);
   // A later retry preserves the reviewed mapping and does not create another revision.
   await service.SaveMappingAsync(t.Id,t.Version,TemplateIntakeTests.GoodMapping(kind,JsonSerializer.Deserialize<TemplateStructure>(t.StructureJson)!),true);var reviewed=await service.GetAsync(t.Id);Assert.Equal(t.Id,await service.ImportConversationAsync(chat,file,kind,t.Name));Assert.Equal(reviewed.Version,(await service.GetAsync(t.Id)).Version);
  }
  Assert.Equal(6,analyzer.Calls);Assert.Equal(6,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_templates"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM print_template_publications"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
 });
 [PostgreSqlFact]public Task Chat_template_tools_reject_foreign_files_invalid_formats_and_unobserved_templates()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var analyzer=new ChatTemplateAnalyzer();var service=new TemplateService(current,f.Db,new OfficeTemplateInspector(),analyzer);var files=new ConversationAttachmentService(current,f.Db);var other=await f.Agent.CreateAsync();var outside=await files.UploadAsync(other,Guid.NewGuid(),"sample.docx",new MemoryStream(TemplateIntakeTests.Sample("contract","docx")));
  var chat=await f.Agent.CreateAsync();await Assert.ThrowsAsync<RuleViolation>(()=>service.ImportConversationAsync(chat,outside,"contract","错误来源"));
  var text=await files.UploadAsync(chat,Guid.NewGuid(),"sample.txt",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("sample")));
  foreach(var call in new[]{TemplateCall("import_print_template",new{fileId=outside,kind="contract",name="跨会话"}),TemplateCall("import_print_template",new{fileId=text,kind="contract",name="无版式"}),TemplateCall("analyze_print_template",new{id=Guid.NewGuid()})})
  {
   var brain=new ReplyCheckBrain([call,Final("未完成，原件或模板标识需要核对。")]);var agent=new AgentService(current,f.Db,new ProposalRequestModel(brain),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"整理模板");Assert.DoesNotContain(brain.Requests[1],m=>Content(m).Contains("analysisApplied"));Assert.Equal("ready",(await agent.GetAsync(chat)).Turns.Last().State);
  }
  Assert.Equal(0,analyzer.Calls);Assert.Empty(await service.ListAsync("contract"));
  var role=new RoleInfo{Name="受限",Grants=[]};await f.Workspace.SaveRoleAsync(role);var user=new UserEdit{Login="template-reader",Name="受限",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);await Assert.ThrowsAsync<RuleViolation>(()=>new TemplateService(new FixedUser(user.Id),f.Db,new OfficeTemplateInspector(),analyzer).ImportConversationAsync(chat,text,"contract","受限"));
 });
 [PostgreSqlFact]public Task Group_template_import_retries_share_the_same_draft_across_members()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var role=new RoleInfo{Name="模板同事",Grants=[new("template.manage",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);var member=new UserEdit{Login="template-member",Name="同事",Password="long-test-password",Roles=[role.Id]};await f.Workspace.SaveUserAsync(member);
  await new AgentService(new FixedUser(member.Id),f.Db,new ReplyCheckBrain([])).SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"模板协作",[member.Id]));var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(group,Guid.NewGuid(),"sample.docx",new MemoryStream(TemplateIntakeTests.Sample("contract","docx")));
  var analyzer=new ChatTemplateAnalyzer();var first=new TemplateService(new FixedUser(f.User),f.Db,new OfficeTemplateInspector(),analyzer);var second=new TemplateService(new FixedUser(member.Id),f.Db,new OfficeTemplateInspector(),analyzer);var id=await first.ImportConversationAsync(group,file,"contract","共用模板");Assert.Equal(id,await second.ImportConversationAsync(group,file,"contract","共用模板"));Assert.Single(await first.ListAsync("contract"));Assert.Single(await first.RevisionsAsync(id));
 });
 [PostgreSqlFact]public Task Interrupted_analysis_keeps_draft_and_stale_analysis_does_not_replace_new_revision()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var current=new FixedUser(f.User);var analyzer=new ChatTemplateAnalyzer();var service=new TemplateService(current,f.Db,new OfficeTemplateInspector(),analyzer);var chat=await f.Agent.CreateAsync();var bytes=TemplateIntakeTests.Sample("contract","docx");var file=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"sample.docx",new MemoryStream(bytes));
  analyzer.During=async(s,token)=>{await service.UploadAsync(new(s.TemplateId,(await service.GetAsync(s.TemplateId)).Version,Guid.NewGuid(),"contract","contract-"+file),"new.docx",new MemoryStream(TemplateIntakeTests.Zip(TemplateIntakeTests.Entries("contract","docx").Select(e=>(e.Name,e.Text.Replace("SAMPLE_PRIVATE","NEW_SAMPLE"))).ToList())));};
  var agent=new AgentService(current,f.Db,new ProposalRequestModel(new TemplateChatBrain(file,"contract")),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"整理模板");var t=await service.GetAsync(Assert.Single(await service.ListAsync("contract")).Id);Assert.Equal(2,t.Revision);Assert.Equal("uploaded",t.State);Assert.Equal("",t.MappingJson);Assert.Null(t.PublishedId);
  analyzer.During=(_,token)=>throw new OperationCanceledException();agent=new AgentService(current,f.Db,new ProposalRequestModel(new TemplateChatBrain(file,"contract")),templates:service);await agent.SendAsync(chat,Guid.NewGuid(),"继续整理模板");t=await service.GetAsync(t.Id);Assert.Equal("failed",t.State);Assert.Equal("cancelled",t.ErrorCode);Assert.Null(t.PublishedId);Assert.Equal(2,(await service.RevisionsAsync(t.Id)).Count);
  // Revocation hides the historical template card as well as its tool results.
  await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='template.manage'");Assert.All((await agent.GetAsync(chat)).Turns,t=>{Assert.True(t.ContentRestricted);Assert.Empty(t.Answer);});Assert.Empty((await agent.GetAsync(chat)).Events);
 });
 static AgentModelReply TemplateCall(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
 sealed class TemplateChatBrain(Guid file,string kind):IAgentModel
 {
  int step;
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   AgentModelReply reply;
   if(step<2)reply=TemplateCall("import_print_template",new{fileId=file,kind,name=kind+"-"+file});
   else if(step==2){var last=JsonSerializer.SerializeToElement(messages).EnumerateArray().Last(m=>m.GetProperty("role").GetString()=="tool");using var result=JsonDocument.Parse(last.GetProperty("content").GetString()!);var t=result.RootElement.GetProperty("template");reply=TemplateCall("analyze_print_template",new{id=t.GetProperty("id").GetGuid()});}
   else if(step==3)reply=TemplateCall("list_print_templates",new{kind,search=kind+"-"+file,page=1});
   else reply=Final("模板处理结果已保留，请在模板页面核对后试打发布。");step++;return Task.FromResult(reply);
  }
 }
 sealed class ChatTemplateAnalyzer:ITemplateAnalyzer
 {
  public int Calls;public Func<TemplateAnalysisSnapshot,CancellationToken,Task>? During;
  public async Task<TemplateAnalysisResult> AnalyzeAsync(TemplateAnalysisSnapshot s,CancellationToken token){Calls++;if(During is not null)await During(s,token);return new(TemplateIntakeTests.GoodMapping(s.Kind,s.Structure));}
 }
}
