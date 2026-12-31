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
 sealed class FivePageContractExtractor:IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {
  public List<int> Calls=[];public bool FailThird;public string PageProfile=>"five-page-contract-v1";public bool CanSlice(string name)=>true;
  public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new Exception("must read slices");
  public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)
  {
   Calls.Add(startPage);if(startPage==3&&FailThird)throw new RuleViolation("ocr_failed");
   var review=startPage==2;var text=startPage==3?"款到发货，100%，65000元":startPage==5?"附件1：产品明细，1台":$"第{startPage}页";
   page(new(startPage,5,[new($"PDF · page {startPage}",text,Ocr:review?new("test",100,100,0,true,"low_confidence",[]):null)]));return Task.FromResult(new KnowledgeSliceResult(5,startPage,review));
  }
 }
 [PostgreSqlFact]public Task Conversation_read_continues_after_review_and_replaces_incomplete_legacy_cache()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await DocumentOperationsSetup(f,false);var legacy=JsonSerializer.Serialize(new KnowledgeExtraction("conversation-pages-v1",[new("PDF · page 1","旧缓存")],true));await f.Sql.ExecuteAsync("UPDATE conversation_files SET extraction_json=@legacy WHERE id=@id",new{legacy,id=setup.File});
  var extractor=new FivePageContractExtractor();var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);var progress=new List<KnowledgeExtractionProgress>();var read=await service.ReadAsync(setup.Chat,setup.File,[f.User],default,p=>{progress.Add(p);return Task.CompletedTask;});
  Assert.True(read.IsComplete);Assert.True(read.NeedsReview);Assert.Equal(5,read.TotalPages);Assert.Equal(5,read.ReadPages);Assert.Equal(new[]{2},read.ReviewPages);Assert.Contains(read.Sections,s=>s.Text.Contains("款到发货"));Assert.Contains(read.Sections,s=>s.Text.Contains("附件1"));Assert.Equal(new[]{1,2,3,4,5},extractor.Calls);Assert.Equal(5,progress.Last().Page);
  await service.ReadAsync(setup.Chat,setup.File,[f.User],default);Assert.Equal(5,extractor.Calls.Count);
 });
 [PostgreSqlFact]public Task Complete_cache_without_page_numbers_reports_all_pages_as_read()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await DocumentOperationsSetup(f,false);var extractor=new FivePageContractExtractor();
  var cached=JsonSerializer.Serialize(new ConversationExtraction("conversation-pages-v2/"+extractor.PageProfile,5,5,[new("PDF · page 1","一"),new("PDF · page 2","二"),new("PDF · page 3","三"),new("PDF · page 4","四"),new("PDF · page 5","五")],[],[]));
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET extraction_json=@cached WHERE id=@id",new{cached,id=setup.File});
  var read=await new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor).ReadAsync(setup.Chat,setup.File,[f.User],default);
  Assert.Empty(extractor.Calls);Assert.Equal(new[]{1,2,3,4,5},read.ReadPageNumbers);Assert.True(read.IsComplete);
 });
 [PostgreSqlFact]public Task Conversation_read_reports_failed_page_continues_and_retries_incomplete_cache()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var setup=await DocumentOperationsSetup(f,false);var extractor=new FivePageContractExtractor{FailThird=true};var service=new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor);
  var read=await service.ReadAsync(setup.Chat,setup.File,[f.User],default);Assert.False(read.IsComplete);Assert.Equal(4,read.ReadPages);Assert.Equal(3,Assert.Single(read.FailedPages).Page);Assert.Contains(read.Sections,s=>s.Location.EndsWith("5"));
  extractor.FailThird=false;extractor.Calls.Clear();read=await service.ReadAsync(setup.Chat,setup.File,[f.User],default);Assert.True(read.IsComplete);Assert.Contains(read.Sections,s=>s.Text.Contains("款到发货"));Assert.Equal(new[]{3},extractor.Calls);
 });
 sealed class MasterContractBrain:IAgentModel
 {
  public Guid[] Files=[];public string Receipt="";public int Step;public bool BadPrice,IncludeActions=true;
  static object Ref(string path)=>new Dictionary<string,string>{{"$ref",path}};
  static AgentModelReply Call(string tool,object args)=>new("",new(Guid.NewGuid().ToString(),tool,JsonSerializer.Serialize(args)));
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   Step++;if(Step<=Files.Length)return Task.FromResult(Call("read_conversation_file",new{fileId=Files[Step-1],offset=0,limit=10}));
   if(Step==Files.Length+1)return Task.FromResult(Call("list_product_categories",new{}));
   if(Step>Files.Length+2){Receipt=JsonSerializer.Serialize(messages.Last(m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool"));return Task.FromResult(new AgentModelReply("请核对两组客户、订单、合同和附件，确认后保存。"));}
   using var response=JsonDocument.Parse(JsonSerializer.Serialize(messages.Last()));using var categories=JsonDocument.Parse(response.RootElement.GetProperty("content").GetString()!);var category=categories.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();
   var steps=new List<object>();for(var i=0;i<2;i++){
    var suffix=i.ToString();var customer="customer"+suffix;var product="product"+suffix;var order="order"+suffix;var review="review"+suffix;var confirm="confirm"+suffix;var contract="contract"+suffix;var price=i==0?100m:200m;var amount=i==0?100m:226m;
    steps.Add(new{key=customer,tool="prepare_customer",dependsOn=Array.Empty<string>(),arguments=(object)new{code="",name="待创建合同客户"+suffix,customerType="企业",contactName="",phone="",email="",taxNo="",address="合同公司地址"+suffix}});
    steps.Add(new{key=product,tool="prepare_product",dependsOn=Array.Empty<string>(),arguments=(object)new{code="CONTRACT-MODEL-"+suffix,name="待创建合同型号"+suffix,categoryId=category,unit=i==0?"瓶":"根",unitPrice=(decimal?)null}});
    steps.Add(new{key=order,tool="prepare_order",dependsOn=new[]{customer,product},arguments=(object)new{customerCode=Ref(customer+".code"),date=BusinessDate.Today.ToString("yyyy-MM-dd"),terms="合同条款",discountReason="按合同明确约定的成交价格",negotiatedGross=i==0?(decimal?)100:null,lines=new[]{new{productCode=Ref(product+".code"),quantity=1,unitPrice=price,discountPercent=0,taxRate=13,deliveryDate=(string?)null}}}});
    if(!IncludeActions)continue;
    steps.Add(new{key=review,tool="prepare_business_action",dependsOn=new[]{order},arguments=(object)new{kind="order",id=Ref(order+".id"),action="review",note="用户明确核对合同成交价格",date=(string?)null,fileId=(string?)null}});
    steps.Add(new{key=confirm,tool="prepare_business_action",dependsOn=new[]{review},arguments=(object)new{kind="order",id=Ref(review+".id"),action="confirm",note="",date=(string?)null,fileId=(string?)null}});
    steps.Add(new{key=contract,tool="prepare_contract",dependsOn=new[]{confirm},arguments=(object)new{orderId=Ref(confirm+".id"),date=BusinessDate.Today.ToString("yyyy-MM-dd"),title="设备销售合同"+suffix,externalNumber="EXT-MASTER-"+suffix,effectiveFrom=(string?)null,effectiveTo=(string?)null,terms="",counterpartySigner=(string?)null,counterpartySignerTitle=(string?)null,payments=new[]{new{label="全款",trigger="发货前",dueDate=(string?)null,amount=BadPrice?amount+1:amount}}}});
    if(Files.Length>i)steps.Add(new{key="original"+suffix,tool="prepare_file_attachment",dependsOn=new[]{contract},arguments=(object)new{fileId=Files[i],kind="contract",id=Ref(contract+".id"),category="合同正文",description="对应合同原件",containsPrices=true}});
   }
   return Task.FromResult(Call("prepare_operations",new{steps}));
  }
 }
 static async Task<(AgentService Agent,MasterContractBrain Brain,Guid Chat)> MasterContractSetup(Fixture f)
 {
  var brain=new MasterContractBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:new(new FixedUser(f.User),f.Db,new KnowledgeExtractor()));var chat=await agent.CreateAsync();var attachments=new ConversationAttachmentService(new FixedUser(f.User),f.Db);var files=new List<Guid>();
  for(var i=0;i<2;i++)files.Add(await attachments.UploadAsync(chat,Guid.NewGuid(),"合同"+i+".txt",new MemoryStream(Encoding.UTF8.GetBytes("客户"+i+"及产品明细。按合同成交价创建客户订单和合同，复核并确认订单，关联本份原件。"))));brain.Files=files.ToArray();return(agent,brain,chat);
 }
 [PostgreSqlFact]public Task Missing_masters_two_contracts_and_order_review_are_previewed_then_saved_atomically()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await MasterContractSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"按两份合同分别新建客户和缺失型号，核对成交价格并办理订单复核确认、建立合同和附件关联");var view=await s.Agent.GetAsync(s.Chat);Assert.Equal("ready",Assert.Single(view.Turns).State);var p=Assert.Single(view.Proposals);var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(p.PayloadJson)!;Assert.Equal(14,plan.Steps.Count);Assert.Contains("prepared",s.Brain.Receipt);Assert.DoesNotContain("SO-"+BusinessDate.Today.Year,s.Brain.Receipt);Assert.DoesNotContain("CT-"+BusinessDate.Today.Year,s.Brain.Receipt);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
  var result=await s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash);Assert.Equal(result,await s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(3,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(3,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders WHERE status='confirmed' AND reviewed_by IS NOT NULL"));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions pv JOIN products p ON p.id=pv.product_id WHERE p.code LIKE 'CONTRACT-MODEL-%'"));
  var saved=await s.Agent.GetAsync(s.Chat);Assert.Equal("confirmed",Assert.Single(saved.Proposals).State);foreach(var file in s.Brain.Files){var hash=await f.Sql.ExecuteScalarAsync<string>("SELECT sha256 FROM conversation_files_read WHERE id=@file",new{file});Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments_read WHERE sha256=@hash",new{hash}));}
 });
 [PostgreSqlFact]public Task Failed_late_attachment_rolls_back_new_customers_products_review_orders_and_contracts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await MasterContractSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备完整合同入库");var p=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await f.Sql.ExecuteAsync("UPDATE stored_files SET name='已变更.txt' WHERE id=(SELECT file_id FROM conversation_files WHERE id=@id)",new{id=s.Brain.Files[1]});await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action IN ('order.review','order.confirm')"));
 });
 [PostgreSqlFact]public Task Duplicate_customer_appearing_after_preview_invalidates_whole_master_plan()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await MasterContractSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备入库");var p=Assert.Single((await s.Agent.GetAsync(s.Chat)).Proposals);await f.Workspace.SaveCustomerAsync(new(){Code="EXISTING-NEW",Name="待创建合同客户1"});await Assert.ThrowsAsync<RuleViolation>(()=>s.Agent.ConfirmAsync(s.Chat,p.Id,p.Hash));Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Invalid_contract_payment_returns_business_feedback_without_leaving_simulated_masters()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var s=await MasterContractSetup(f);s.Brain.BadPrice=true;await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"准备合同入库");var view=await s.Agent.GetAsync(s.Chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);Assert.Contains("blocked",s.Brain.Receipt);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
 [PostgreSqlFact]public Task Shared_group_can_preview_virtual_customers_products_and_dependent_contracts()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await EnableOperations(f);var role=(await f.Workspace.RolesAsync()).Single(r=>r.Name=="打印验收");var member=await GroupUser(f,"master-group",role.Grants.ToList());await member.Agent.SetPreferenceAsync("direct");var brain=new MasterContractBrain();var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"新客户合同",[member.Id]));await agent.SendAsync(group,Guid.NewGuid(),"按两个客户分别建单，复核并确认订单和合同",executorUserId:f.User);var view=await agent.GetAsync(group);Assert.Equal("ready",Assert.Single(view.Turns).State);var p=Assert.Single(view.Proposals);Assert.Single((await member.Agent.GetAsync(group)).Proposals);await member.Agent.ConfirmAsync(group,p.Id,p.Hash);await agent.ConfirmAsync(group,p.Id,p.Hash);Assert.Single((await member.Agent.GetAsync(group)).Proposals);Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
 });
 sealed class SingleMasterBrain(bool product,string code,string name,decimal? price=null):IAgentModel
 {
  public string Feedback="";int round;
  static AgentModelReply Call(string name,object args)=>new("",new(Guid.NewGuid().ToString(),name,JsonSerializer.Serialize(args)));
  public Task<AgentModelReply> CompleteAsync(ModelConnection connection,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
  {
   round++;if(product&&round==1)return Task.FromResult(Call("list_product_categories",new{}));
   if(round==(product?2:1)){
    if(!product)return Task.FromResult(Call("prepare_customer",new{code,name}));
    using var envelope=JsonDocument.Parse(JsonSerializer.Serialize(messages.Last()));using var categories=JsonDocument.Parse(envelope.RootElement.GetProperty("content").GetString()!);var category=categories.RootElement.GetProperty("items")[0].GetProperty("id").GetGuid();return Task.FromResult(Call("prepare_product",new{code,name,categoryId=category,unit="个",unitPrice=price}));
   }
   Feedback=JsonSerializer.Serialize(messages.Last(m=>JsonSerializer.SerializeToElement(m).GetProperty("role").GetString()=="tool"));return Task.FromResult(new AgentModelReply("已核对实际工具反馈。"));
  }
 }
 [PostgreSqlFact]public Task Standalone_customer_proposal_uses_customer_read_permission_and_saves_idempotently()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new SingleMasterBrain(false,"","独立客户资料");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"新建客户");var p=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal("customer",p.Kind);var id=await agent.ConfirmAsync(chat,p.Id,p.Hash);Assert.Equal(id,await agent.ConfirmAsync(chat,p.Id,p.Hash));Assert.Equal("confirmed",Assert.Single((await agent.GetAsync(chat)).Proposals).State);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE name='独立客户资料'"));
 });
 [PostgreSqlFact]public Task Existing_customer_returns_candidates_and_never_prepares_duplicate_record()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var brain=new SingleMasterBrain(false,"AGENT-C","新的名字");var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"建立客户");var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);Assert.Empty(view.Proposals);Assert.Contains("existing_candidates",brain.Feedback);Assert.Contains("AGENT-C",brain.Feedback);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));
 });
 [PostgreSqlFact]public Task Product_only_creation_needs_no_price_permission_and_price_write_is_still_enforced()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var user=await GroupUser(f,"model-only",[new("product.view",DataScope.All),new("product.write",DataScope.All)]);var brain=new SingleMasterBrain(true,"NO-PRICE-MODEL","型号资料");var agent=new AgentService(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"只新增型号，不建立价目表");var view=await agent.GetAsync(chat);Assert.Equal("ready",Assert.Single(view.Turns).State);var proposal=Assert.Single(view.Proposals);Assert.Equal("product",proposal.Kind);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE product_id=@id",new{id=proposal.ResultId}));
  brain=new SingleMasterBrain(true,"FORBIDDEN-PRICE","无权设置价格",99);agent=new(new FixedUser(user.Id),f.Db,new ProposalRequestModel(brain));chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"建立价格");Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products WHERE code='FORBIDDEN-PRICE'"));
 });
 [PostgreSqlFact]public Task Contract_plan_without_state_capability_never_creates_missing_master_records()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await MasterContractSetup(f);await s.Agent.SendAsync(s.Chat,Guid.NewGuid(),"建立订单与合同");var view=await s.Agent.GetAsync(s.Chat);Assert.Empty(view.Proposals);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM products"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));
 });
}
