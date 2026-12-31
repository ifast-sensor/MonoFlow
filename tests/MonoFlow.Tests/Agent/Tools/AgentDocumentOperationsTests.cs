using System.Text;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;
public sealed partial class AgentConversationTests
{
 static async Task EnableOperations(Fixture f,bool enabled=true)=>await f.Db.RunAsync(async db=>{var a=await db.ActorAsync(f.User);var p=await db.AgentPolicyAsync(a.CompanyId);p.EnableStateActions=enabled;await db.SaveAgentPolicyAsync(a,p);return true;});
 static async Task<(AgentService Agent,DocumentOperationsBrain Brain,Guid Chat,Guid File)> DocumentOperationsSetup(Fixture f,bool batch=true)
 {
  var brain=new DocumentOperationsBrain{Batch=batch};var reader=new ConversationDocumentService(new FixedUser(f.User),f.Db,new KnowledgeExtractor());var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:reader);var chat=await agent.CreateAsync();
  var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"设备合同.txt",new MemoryStream(Encoding.UTF8.GetBytes("合同编号 EXT-2026-01\n客户 AGENT-C\n型号 AGENT-P 数量10，未税单价100，税率0%。\n签署后支付300，验收后支付700。\n用户提供的交付条款。")));brain.File=file;return(agent,brain,chat,file);
 }
 [PostgreSqlFact]public Task Document_tools_read_uploaded_text_with_sources_without_creating_business_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"这是一个合同文档，看看内容");var view=await s.Agent.GetAsync(s.Chat);Assert.Equal("ready",view.Turns.Single().State);Assert.Empty(view.Proposals);Assert.Contains("签署后支付300",s.Brain.ReadText);Assert.Contains(view.Events.SelectMany(e=>e.Files),r=>r.Id==s.File&&r.Locations.Count>0);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.NotNull(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));
  var extractor=new CountingDocumentExtractor();var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);await service.ReadAsync(s.Chat,s.File,[f.User],default);Assert.Equal(0,extractor.Calls);
 });
 [PostgreSqlFact]public Task Document_operation_set_previews_without_writes_then_atomically_saves_order_contract_and_original()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"根据这份合同查重并入库，核对订单成交内容后一起办理订单确认及合同原件关联");var view=await s.Agent.GetAsync(s.Chat);Assert.Equal("ready",view.Turns.Single().State);var p=Assert.Single(view.Proposals);Assert.Equal("batch",p.Operation);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!;Assert.Equal(4,plan.Steps.Count);Assert.Contains("confirm",JsonSerializer.Deserialize<AgentBusinessAction>(plan.Steps[1].Proposal.PayloadJson)!.Action);Assert.Equal(new[]{"contract"},plan.Steps[3].DependsOn);
  AssertSalesContractOriginal(p,s.File);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.confirm'"));
  var ids=await Task.WhenAll(s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash),s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(ids[0],ids[1]);Assert.Equal("confirmed",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM orders"));Assert.Equal("draft",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM contract_versions"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  var original=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(s.File);var contract=(await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items.Single();var attached=(await new AttachmentService(new FixedUser(f.User),f.Db).ListAsync(new("contract",contract.Id,contract.VersionId))).Single();var downloaded=await new AttachmentService(new FixedUser(f.User),f.Db).DownloadAsync(attached.Id);Assert.Equal(original.Data,downloaded.Data);Assert.Equal(original.Sha256,downloaded.Sha256);Assert.Equal("合同正文",downloaded.Category);Assert.Null(contract.SignedDate);
  await s.Agent.RespondToProposalAsync(s.Chat,p.Id,p.Hash,true);await s.Agent.RespondToProposalAsync(s.Chat,p.Id,p.Hash,true);Assert.Equal(0,s.Brain.ContinuationCalls);Assert.Equal(2,(await s.Agent.GetAsync(s.Chat)).Turns.Count);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_turns WHERE continuation_proposal_id IS NOT NULL"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var external=await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new(){ExternalNumber="EXT-2026-01"});Assert.Single(external.Items);Assert.Single((await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new(){FileSha256=original.Sha256})).Items);
 });
 [PostgreSqlFact]public Task Operation_set_rolls_back_earlier_steps_if_original_changes_or_state_actions_are_disabled()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"一起准备入库和订单确认");var p=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await f.Sql.ExecuteAsync("UPDATE stored_files SET name='更换后的文件.txt' WHERE id=(SELECT file_id FROM conversation_files WHERE id=@id)",new{id=s.File});await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='order.confirm'"));
  await f.Sql.ExecuteAsync("UPDATE stored_files SET name='设备合同.txt' WHERE id=(SELECT file_id FROM conversation_files WHERE id=@id)",new{id=s.File});await EnableOperations(f,false);await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Operation_set_rejects_future_dependencies_and_does_not_implicitly_confirm_orders()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f);s.Brain.BadDependency=true;await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备入库");var view=await s.Agent.GetAsync(s.Chat);AssertRejectedTurn(view,s.Brain.Rejection);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"入库");view=await s.Agent.GetAsync(s.Chat);AssertRejectedTurn(view,s.Brain.Rejection);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Late_group_member_cannot_read_earlier_uploaded_document_through_model_tools()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var person=await GroupUser(f,"doc-late",[new("order.view",DataScope.All)]);var brain=new DocumentOperationsBrain{Batch=false};var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:new(new FixedUser(f.User),f.Db,new KnowledgeExtractor()));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"文档",[]));var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(group,Guid.NewGuid(),"仅原成员.txt",new MemoryStream(Encoding.UTF8.GetBytes("旧成员文档秘密")));var member=new AgentService(new FixedUser(person.Id),f.Db,new ProposalRequestModel(brain));await member.SetPreferenceAsync("direct");await agent.InviteAsync(group,person.Id);brain.File=file;await agent.SendAsync(group,Guid.NewGuid(),"读取文档");var view=await agent.GetAsync(group);Assert.Equal("ready",view.Turns.Single().State);Assert.Contains("blocked",brain.ReadText);Assert.DoesNotContain("旧成员文档秘密",brain.ReadText);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));await Assert.ThrowsAsync<RuleViolation>(()=>new ConversationDocumentService(new FixedUser(f.User),f.Db,new KnowledgeExtractor()).ReadAsync(group,file,[f.User,person.Id],default));
 });
 [PostgreSqlFact]public Task Document_read_preserves_long_original_sections_and_reports_ocr_review()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var extractor=new CountingDocumentExtractor();var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);var result=await service.ReadAsync(s.Chat,s.File,[f.User],default);Assert.True(result.NeedsReview);Assert.Equal(12000,result.Sections.Single().Text.Length);Assert.Equal(1,extractor.Calls);result=await service.ReadAsync(s.Chat,s.File,[f.User],default);Assert.Equal(1,extractor.Calls);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"阅读");Assert.Contains("needs_review",s.Brain.ReadText);Assert.Contains("字符8001–12000",s.Brain.ReadText);
 });
 sealed class CountingDocumentExtractor:IKnowledgeExtractor{public int Calls;public KnowledgeExtraction Extract(string name,byte[] bytes){Calls++;return new("test-ocr",[new("P1",new string('原',12000))],true);}}
 [PostgreSqlFact]public Task Cached_document_still_checks_original_integrity_and_cancelled_page_read_is_not_cached()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,new KnowledgeExtractor());await service.ReadAsync(s.Chat,s.File,[f.User],default);await StoredFileTest.Tamper(f.Db,f.Sql,s.File,Encoding.UTF8.GetBytes("改动内容"));var rejected=await Assert.ThrowsAsync<RuleViolation>(()=>service.ReadAsync(s.Chat,s.File,[f.User],default));Assert.Equal("document_integrity_failed",rejected.Code);
  s=await DocumentOperationsSetup(f,false);using var cancellation=new CancellationTokenSource();var cancelled=new ConversationDocumentService(new FixedUser(f.User),f.Db,new CancelledPageExtractor(cancellation));await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>cancelled.ReadAsync(s.Chat,s.File,[f.User],cancellation.Token));Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));await service.ReadAsync(s.Chat,s.File,[f.User],default);
 });
 sealed class CancelledPageExtractor(CancellationTokenSource source):IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {
  public bool CanSlice(string name)=>true;public string PageProfile=>"cancel-test";public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new Exception("must use cancellable slices");
  public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token){source.Cancel();return Task.FromCanceled<KnowledgeSliceResult>(token);}
 }
 [PostgreSqlFact]public Task Page_range_only_extracts_requested_pages_and_reuses_cached_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"长合同.pdf",new MemoryStream(PdfBytes()));
  var extractor=new RangePages();var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);
  var first=await service.ReadAsync(chat,file,[f.User],default,startPage:5,endPage:8);
  Assert.Equal(new[]{5,6,7,8},first.ReadPageNumbers);Assert.Equal(28,first.TotalPages);Assert.Equal(4,first.ReadPages);Assert.Equal(new[]{5},extractor.Starts);
  extractor.Starts.Clear();var cached=await service.ReadAsync(chat,file,[f.User],default,startPage:6,endPage:7);
  Assert.Empty(extractor.Starts);Assert.Equal(new[]{5,6,7,8},cached.ReadPageNumbers);
  extractor.Starts.Clear();var next=await service.ReadAsync(chat,file,[f.User],default,startPage:9,endPage:12);
  Assert.Equal(new[]{9},extractor.Starts);Assert.Equal(new[]{5,6,7,8,9,10,11,12},next.ReadPageNumbers);
  extractor.Starts.Clear();var full=await service.ReadAsync(chat,file,[f.User],default);
  Assert.True(full.IsComplete);Assert.Equal(28,full.ReadPages);Assert.Equal(28,full.ReadPageNumbers.Count);Assert.Contains(1,extractor.Starts);Assert.Contains(13,extractor.Starts);Assert.DoesNotContain(5,extractor.Starts);
 });
 [PostgreSqlFact]public Task Failed_page_retry_resumes_from_checkpoint_without_repeating_saved_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"断点合同.pdf",new MemoryStream(PdfBytes()));
  var extractor=new RangePages{FailPage=6};var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);
  var first=await service.ReadAsync(chat,file,[f.User],default,startPage:1,endPage:8);
  Assert.Contains(6,first.FailedPages.Select(f=>f.Page));Assert.DoesNotContain(6,first.ReadPageNumbers);Assert.Equal(new[]{1,2,3,4,5,7,8},first.ReadPageNumbers);
  extractor.FailPage=null;extractor.Starts.Clear();
  var second=await service.ReadAsync(chat,file,[f.User],default,startPage:1,endPage:8);
  Assert.Equal(new[]{6},extractor.Starts);Assert.Empty(second.FailedPages);Assert.Equal(new[]{1,2,3,4,5,6,7,8},second.ReadPageNumbers);Assert.False(second.IsComplete);
  var truncated=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"截断合同.pdf",new MemoryStream(PdfBytes()));
  var bounded=await new ConversationDocumentService(new FixedUser(f.User),f.Db,new RangePages{FailPage=7}).ReadAsync(chat,truncated,[f.User],default,startPage:1,endPage:6);
  Assert.Empty(bounded.FailedPages);Assert.Equal(new[]{1,2,3,4,5,6},bounded.ReadPageNumbers);
  var reread=new RangePages();var checkpoint=await new ConversationDocumentService(new FixedUser(f.User),f.Db,reread).ReadAsync(chat,truncated,[f.User],default,startPage:1,endPage:6);
  Assert.Empty(reread.Starts);Assert.Equal(new[]{1,2,3,4,5,6},checkpoint.ReadPageNumbers);
  var timed=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"超时合同.pdf",new MemoryStream(PdfBytes()));
  var timeout=await new ConversationDocumentService(new FixedUser(f.User),f.Db,new RangePages{FailPage=6,FailCode="pdf_timeout"}).ReadAsync(chat,timed,[f.User],default,startPage:1,endPage:8);
  Assert.Equal("pdf_timeout",Assert.Single(timeout.FailedPages).Reason);Assert.Equal(new[]{1,2,3,4,5,7,8},timeout.ReadPageNumbers);
 });
 [PostgreSqlFact]public Task Conversation_file_tool_returns_only_the_requested_pages_and_lists_unread_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"分段合同.pdf",new MemoryStream(PdfBytes()));
  var extractor=new RangePages();var brain=new RangeReadBrain(file);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor));
  await agent.SendAsync(chat,Guid.NewGuid(),"只看合同第5到8页");
  using var receipt=JsonDocument.Parse(brain.ReadText);var root=receipt.RootElement;
  Assert.Equal(28,root.GetProperty("totalPages").GetInt32());Assert.Equal(new[]{5,6,7,8},root.GetProperty("readPageNumbers").EnumerateArray().Select(x=>x.GetInt32()));Assert.Equal("selected_document_pages",root.GetProperty("readScope").GetString());
  Assert.Equal(24,root.GetProperty("unreadPages").GetArrayLength());Assert.Contains(root.GetProperty("unreadPages").EnumerateArray(),x=>x.GetInt32()==1);Assert.Contains(root.GetProperty("unreadPages").EnumerateArray(),x=>x.GetInt32()==28);Assert.False(root.GetProperty("isComplete").GetBoolean());
  var sections=root.GetProperty("sections").EnumerateArray().ToArray();Assert.Equal(4,sections.Length);Assert.All(sections,s=>Assert.Contains("PDF · page",s.GetProperty("location").GetString()));Assert.Contains(sections,s=>s.GetProperty("location").GetString()!.EndsWith("page 5"));Assert.DoesNotContain(sections,s=>s.GetProperty("location").GetString()!.EndsWith("page 4"));
 });
 sealed class RangeReadBrain(Guid file):IAgentModel
 {
  int step;public string ReadText="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   if(step++==0)return Task.FromResult(new AgentModelReply("",new(Guid.NewGuid().ToString(),"read_conversation_file",JsonSerializer.Serialize(new{fileId=file,offset=0,startPage=5,endPage=8}))));
   var element=JsonSerializer.SerializeToElement(messages.Last(message=>JsonSerializer.SerializeToElement(message).GetProperty("role").GetString()=="tool"));ReadText=element.GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("已读取指定页。"));
  }
 }
 static byte[] PdfBytes()=>File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory,"Fixtures","knowledge-text.pdf"));
 sealed class RangePages:IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {  public List<int> Starts=[];public int? FailPage;public string FailCode="ocr_failed";public string PageProfile=>"range-fixture";
  public bool CanSlice(string name)=>name.EndsWith(".pdf",StringComparison.OrdinalIgnoreCase);
  public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new InvalidOperationException("must slice");
  public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>throw new NotSupportedException();
  public Task<KnowledgeSliceResult> ExtractConversationSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)
  {
   Starts.Add(startPage);var end=Math.Min(startPage+4-1,28);var last=startPage-1;
   for(var n=startPage;n<=end;n++){if(n==FailPage)throw new RuleViolation(FailCode);page(new(n,28,[new("PDF · page "+n,"body"+n){Page=n}]));last=n;}
   return Task.FromResult(new KnowledgeSliceResult(28,last,false));
  }
 }
 [PostgreSqlFact]public Task Group_operation_set_accepts_another_authorized_member_and_preserves_shared_access()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="打印验收");var member=await GroupUser(f,"doc-group",role.Grants.ToList());await member.Agent.SetPreferenceAsync("direct");var group=await f.Agent.CreateGroupAsync(new(Guid.NewGuid(),"共同文档",[member.Id]));var files=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var file=await files.UploadAsync(group,Guid.NewGuid(),"共同合同.txt",new MemoryStream(Encoding.UTF8.GetBytes("合同原文")));var brain=new DocumentOperationsBrain{File=file};var requested=new AgentService(new FixedUser(member.Id),f.Db,new ProposalRequestModel(brain),documents:new(new FixedUser(member.Id),f.Db,new KnowledgeExtractor()));await requested.SendAsync(group,Guid.NewGuid(),"共同核对入库，管理员确认",executorUserId:f.User);var view=await requested.GetAsync(group);Assert.Equal("ready",view.Turns.Single().State);var p=Assert.Single(view.Proposals);await requested.ConfirmAsync(group,p.Id,p.Hash);await f.Agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Equal("confirmed",Assert.Single((await requested.GetAsync(group)).Proposals).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
 });
 [PostgreSqlFact]public Task Duplicate_original_is_reported_to_model_and_continuation_cannot_overtake_a_new_request()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"入库");var p=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash);var contract=(await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items.Single();var brain=new DuplicateOriginalBrain(s.File,contract.Id);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(s.Chat,Guid.NewGuid(),"给已有合同关联同一原件");var view=await agent.GetAsync(s.Chat);Assert.Equal("ready",view.Turns.Last().State);Assert.Contains("duplicate_attachment",brain.Feedback);Assert.DoesNotContain(view.Proposals,x=>x.State=="pending");Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments"));await s.Agent.RespondToProposalAsync(s.Chat,p.Id,p.Hash,true);
 });
 // 合同等单据的附件固定按含价格处理，containsPrices 不参与结果。模型仍可能按字符串提交，
 // 不能为一个无关字段反复纠正参数；发货单才校验这个布尔值。
 [PostgreSqlFact]public Task Contract_attachment_ignores_irrelevant_price_flag()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await DocumentOperationsSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"入库");var p=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash);var contract=(await new ContractService(new FixedUser(f.User),f.Db).PageAsync(new())).Items.Single();var extra=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(s.Chat,Guid.NewGuid(),"补充原件.txt",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("新增的合同补充原件")));var brain=new QuotedPriceFlagBrain(extra,contract.Id);var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));await agent.SendAsync(s.Chat,Guid.NewGuid(),"给已有合同关联原件");var view=await agent.GetAsync(s.Chat);
  Assert.Equal("ready",view.Turns.Last().State);
  Assert.DoesNotContain("invalid_arguments",brain.ShapeFeedback);
  Assert.True(brain.Required.Contains("containsPrices"));Assert.Contains("shipment",brain.Declared);
  var attached=Assert.Single(view.Proposals,x=>x.State=="pending");Assert.Equal("attachment",attached.Operation);Assert.True(JsonDocument.Parse(attached.PayloadJson).RootElement.GetProperty("ContainsPrices").GetBoolean());
  AssertSalesContractOriginal(attached,extra,existingContract:contract.Id);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments"));await agent.ConfirmAsync(s.Chat,attached.Id,attached.Hash);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments"));
 });
 [Fact]public void Only_shipment_attachments_require_a_json_boolean_price_flag()
 {
  using var contract=JsonDocument.Parse("""{"kind":"contract","containsPrices":"true"}""");Assert.True(AgentService.ReadContainsPrices(contract.RootElement));
  using var shipment=JsonDocument.Parse("""{"kind":"shipment","containsPrices":"true"}""");var invalid=Record.Exception(()=>AgentService.ReadContainsPrices(shipment.RootElement))!;
  Assert.Equal("ToolArgumentsException",invalid.GetType().Name);Assert.Equal("$.containsPrices",invalid.GetType().GetProperty("Path")!.GetValue(invalid));
  using var boolean=JsonDocument.Parse("""{"kind":"shipment","containsPrices":false}""");Assert.False(AgentService.ReadContainsPrices(boolean.RootElement));
  using var missing=JsonDocument.Parse("""{"kind":"shipment"}""");var missingException=Record.Exception(()=>AgentService.ReadContainsPrices(missing.RootElement))!;Assert.Equal("MissingInputException",missingException.GetType().Name);
 }
 sealed class QuotedPriceFlagBrain(Guid file,Guid contract):IAgentModel
 {
  public string ShapeFeedback="",Declared="";public string[] Required=[];
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var all=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(all,m=>m.GetProperty("role").GetString()=="user");var outputs=all.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var n=outputs.Length;
   if(tools.FirstOrDefault(t=>t.Name=="prepare_file_attachment") is {} tool){var schema=tool.Schema;Required=schema.GetProperty("required").EnumerateArray().Select(x=>x.GetString()!).ToArray();Declared=schema.GetProperty("properties").GetProperty("containsPrices").GetProperty("description").GetString()!;}
   AgentModelReply Call(string key,string name,object args)=>new("",new(key,name,JsonSerializer.Serialize(args)));
   if(n==0)return Task.FromResult(Call("qpf-0","list_conversation_files",new{}));if(n==1)return Task.FromResult(Call("qpf-1","search_contracts",new{search="",page=1,externalNumber="EXT-2026-01"}));if(n==2)return Task.FromResult(Call("qpf-2","get_contract",new{id=contract}));
   if(n==3)return Task.FromResult(Call("qpf-3","prepare_file_attachment",new{fileId=file,kind="contract",id=contract,category="合同正文",description="合同原件",containsPrices="true"}));
   ShapeFeedback=outputs[3].GetProperty("content").GetString()!;
   if(n==4&&ShapeFeedback.Contains("invalid_arguments",StringComparison.Ordinal))return Task.FromResult(Call("qpf-4","prepare_file_attachment",new{fileId=file,kind="contract",id=contract,category="合同正文",description="合同原件"}));
   return Task.FromResult(new AgentModelReply("已准备原件关联，等待确认。"));
  }
 }
 sealed class DuplicateOriginalBrain(Guid file,Guid contract):IAgentModel
 {
  public string Feedback="";
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var all=JsonSerializer.SerializeToElement(messages).EnumerateArray().ToArray();var start=Array.FindLastIndex(all,m=>m.GetProperty("role").GetString()=="user");var outputs=all.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var n=outputs.Length;
   AgentModelReply Call(string name,object args)=>new("",new("dup-"+n,name,JsonSerializer.Serialize(args)));
   if(n==0)return Task.FromResult(Call("list_conversation_files",new{}));if(n==1)return Task.FromResult(Call("search_contracts",new{search="",page=1,externalNumber="EXT-2026-01"}));if(n==2)return Task.FromResult(Call("get_contract",new{id=contract}));if(n==3){var detail=JsonDocument.Parse(outputs[2].GetProperty("content").GetString()!).RootElement.GetProperty("detail").GetProperty("summary");return Task.FromResult(Call("prepare_file_attachment",new{fileId=file,kind="contract",id=contract,category="合同正文",description="重复原件",containsPrices=true}));}
   Feedback=outputs.Last().GetProperty("content").GetString()!;return Task.FromResult(new AgentModelReply("该原件已经关联，未重复保存。"));
  }
 }
 sealed class DocumentOperationsBrain:IAgentModel
 {
  public string? Rejection;public Guid File;public bool Batch=true,BadDependency;public string ReadText="";public int ContinuationCalls;
  static object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   var json=JsonSerializer.SerializeToElement(messages);var all=json.EnumerateArray().ToArray();if(all.Any(m=>m.TryGetProperty("content",out var text)&&text.ValueKind==JsonValueKind.String&&text.GetString()!.StartsWith("[执行结果事件]"))){ContinuationCalls++;return Task.FromResult(new AgentModelReply("已保存订单、合同和原件，处理完成。"));}
   Rejection=RejectedReceiptStatus(messages);if(Batch&&Rejection is not null)return Task.FromResult(new AgentModelReply("操作已被拒绝，未创建或确认单据。"));
   if(PreparedReceipt(messages))return Task.FromResult(new AgentModelReply("已核对组合操作，请确认。"));
   var start=Array.FindLastIndex(all,m=>m.GetProperty("role").GetString()=="user");var outputs=all.Skip(start+1).Where(m=>m.GetProperty("role").GetString()=="tool").ToArray();var n=outputs.Length;
   AgentModelReply Call(string name,object args)=>new("",new("doc-"+n,name,JsonSerializer.Serialize(args)));
   if(n==0)return Task.FromResult(Call("read_conversation_file",Batch?new{fileId=File,offset=0,limit=10}:(object)new{fileId=File,offset=0}));ReadText=outputs[0].GetProperty("content").GetString()!;
   if(!Batch){
    ReadText=string.Join("\n",outputs.Select(o=>o.GetProperty("content").GetString()));
    using var lastRead=JsonDocument.Parse(outputs[^1].GetProperty("content").GetString()!);
    if(lastRead.RootElement.TryGetProperty("nextOffset",out var next)&&next.ValueKind==JsonValueKind.Number)return Task.FromResult(Call("read_conversation_file",new{fileId=File,offset=next.GetInt32()}));
    return Task.FromResult(new AgentModelReply("这是合同参考文档，未创建业务单据。"));
   }
   if(n==1)return Task.FromResult(Call("search_contracts",new{search="",page=1,externalNumber="EXT-2026-01"}));
   if(n==2)return Task.FromResult(Call("search_customers",new{search="AGENT-C"}));if(n==3)return Task.FromResult(Call("search_products",new{search="AGENT-P"}));
   var steps=new object[]{
    new{key="order",tool="prepare_order",dependsOn=BadDependency?new[]{"future"}:Array.Empty<string>(),arguments=(object)new{customerCode="AGENT-C",date=BusinessDate.Today,terms="用户提供的交付条款",discountReason="",negotiatedGross=(decimal?)null,lines=new[]{new{productCode="AGENT-P",quantity=10,unitPrice=(decimal?)null,discountPercent=0,taxRate=0,deliveryDate=(DateOnly?)null}}}},
    new{key="confirm",tool="prepare_business_action",dependsOn=new[]{"order"},arguments=(object)new{kind="order",id=Ref("order.id"),action="confirm",note="核对成交约定",date=(DateOnly?)null,fileId=(Guid?)null}},
    new{key="contract",tool="prepare_contract",dependsOn=new[]{"confirm"},arguments=(object)new{orderId=Ref("order.id"),date=BusinessDate.Today,title="设备销售合同",externalNumber="EXT-2026-01",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="用户提供的交付条款",payments=new[]{new{label="首款",trigger="签署后",dueDate=(DateOnly?)null,amount=300},new{label="尾款",trigger="验收后",dueDate=(DateOnly?)null,amount=700}}}},
    new{key="original",tool="prepare_file_attachment",dependsOn=new[]{"contract"},arguments=(object)new{fileId=File,kind="contract",id=Ref("contract.id"),category="合同正文",description="客户上传原件",containsPrices=true}}
   };return Task.FromResult(Call("prepare_operations",new{steps}));
  }
 }
}
