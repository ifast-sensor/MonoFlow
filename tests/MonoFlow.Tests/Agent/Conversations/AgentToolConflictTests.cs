using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 public class ToolFaultWorkspace:DispatchProxy
 {
  public Func<MethodInfo,object?[],object?> InvokeMethod=null!;
  protected override object? Invoke(MethodInfo? method,object?[]? args)=>InvokeMethod(method!,args!);
 }
 // Fail after the selected callback, inside the real transaction: writes must roll back.
 sealed class ToolTransactionFaults(IUnitOfWork inner):IUnitOfWork
 {
  public string Method="SaveConversationExtractionAsync",Code="data_conflict";
  public int Remaining,Attempts;
  public Action? OnFailure;
  public Func<Task>? AfterFailure;
  public bool FailInsideAttachment;
  public Task<T> RunAsync<T>(Func<IWorkspace,Task<T>> action)=>inner.RunAsync(action);
  public Task<T> RunBusinessAsync<T>(Func<IWorkspace,Task<T>> action)=>inner.RunBusinessAsync(async db=>{
   var matched=false;var proxy=DispatchProxy.Create<IWorkspace,ToolFaultWorkspace>();
   ((ToolFaultWorkspace)proxy).InvokeMethod=(method,args)=>{
    var name=method.Name;
    if(name==Method)matched=true;
    if(FailInsideAttachment&&name=="AddAttachmentAsync"){
     Attempts++;if(Remaining-->0)return Task.FromException<Guid>(new Npgsql.PostgresException("PRIVATE_SQL_DETAIL","ERROR","ERROR","40P01"));
    }
    try{return method.Invoke(db,args);}
    catch(TargetInvocationException ex)when(ex.InnerException is not null){ExceptionDispatchInfo.Capture(ex.InnerException).Throw();throw;}
   };
   var result=await action(proxy);
   if(matched&&!FailInsideAttachment){Attempts++;if(Remaining-->0){OnFailure?.Invoke();if(AfterFailure is not null)await AfterFailure();throw new RuleViolation("injected transient transaction failure",Code);}}
   return result;
  });
 }
 [PostgreSqlFact]
 public Task Customer_quote_retry_and_revision_preserve_prices_numbers_and_original_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);
  object[] Steps(decimal price,string code="")=>[
   new{key="customer",tool="prepare_customer",arguments=(object)new{code,name="含税报价重试客户"}},
   new{key="quote",tool="prepare_quotation",arguments=(object)new{customerCode=new Dictionary<string,string>{{"$ref","customer.code"}},date=BusinessDate.Today,validUntil=BusinessDate.Today.AddDays(30),terms="",discountReason="按客户约定价格",negotiatedGross=(decimal?)null,priceBasis="inclusive",lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=(decimal?)null,grossUnitPrice=200m,discountPercent=0,taxRate=13},new{productCode="AGENT-P",quantity=200,unitPrice=(decimal?)null,grossUnitPrice=price,discountPercent=0,taxRate=13}}}}
  ];
  var counter=await f.Sql.ExecuteScalarAsync<long>("SELECT coalesce(sum(last_value),0) FROM customer_code_counters");
  var faults=new ToolTransactionFaults(f.Db){Method="AddAgentProposalAsync",Remaining=1};
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_operations",new{steps=Steps(20.001m)}));
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备客户和报价，保存前确认");
  var original=Assert.Single((await agent.GetAsync(chat)).Proposals);Assert.Equal(2,faults.Attempts);
  Assert.Equal(counter+1,await f.Sql.ExecuteScalarAsync<long>("SELECT coalesce(sum(last_value),0) FROM customer_code_counters"));
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  var plan=JsonSerializer.Deserialize<AgentOperationsPlan>(original.PayloadJson)!;var customer=JsonSerializer.Deserialize<SalesCustomerPreview>(plan.Steps[0].Proposal.PreviewJson)!;
  async Task<(AgentService Agent,OperationSequenceBrain Brain)> Revise(int failures){
   faults.Remaining=failures;faults.Attempts=0;
   var next=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("prepare_operations",new{replaceProposalId=original.Id,expectedHash=original.Hash,steps=Steps(20m,customer.Code)}));
   var service=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(next));await service.SendAsync(chat,Guid.NewGuid(),"修订贴片含税单价为20整，保存前确认");return(service,next);
  }
  var failed=await Revise(10);Assert.Equal(3,faults.Attempts);Assert.Contains("temporarily_unavailable",failed.Brain.Feedback);
  var retained=Assert.Single((await failed.Agent.GetAsync(chat)).Proposals,p=>p.State=="pending");Assert.Equal(original.Id,retained.Id);Assert.Equal(original.Hash,retained.Hash);
  var corrected=await Revise(1);Assert.Equal(2,faults.Attempts);var pending=Assert.Single((await corrected.Agent.GetAsync(chat)).Proposals,p=>p.State=="pending");
  var revised=JsonSerializer.Deserialize<AgentOperationsPlan>(pending.PayloadJson)!;var preview=JsonSerializer.Deserialize<AgentQuotePreview>(revised.Steps[1].Proposal.PreviewJson)!;Assert.Equal(4200m,preview.Totals.Gross);
  await corrected.Agent.ConfirmAsync(chat,pending.Id,pending.Hash);await corrected.Agent.ConfirmAsync(chat,pending.Id,pending.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM customers WHERE name='含税报价重试客户'"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));Assert.Equal(4200m,await f.Sql.ExecuteScalarAsync<decimal>("SELECT gross FROM quotation_versions"));
 });
 [Fact]
 public async Task Preparation_retry_propagates_cancellation_before_replaying()
 {
  using var cancellation=new CancellationTokenSource();var calls=0;
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>BusinessExecutor.RetryConflict<int>(()=>{calls++;cancellation.Cancel();throw new RuleViolation("事务竞争","data_conflict");},"test-prepare",cancellation.Token,()=>true));
  Assert.Equal(1,calls);
 }
 [Fact]
 public void Preparation_replay_is_explicit_and_checks_every_new_and_retained_step()
 {
  JsonElement Args(object value)=>JsonSerializer.SerializeToElement(value);
  Assert.True(AgentService.DatabaseOnlyPreparation("prepare_order",Args(new{})));
  Assert.False(AgentService.DatabaseOnlyPreparation("prepare_future_tool",Args(new{})));
  Assert.False(AgentService.DatabaseOnlyPreparation("commit_proposal",Args(new{})));
  Assert.False(AgentService.DatabaseOnlyPreparation("prepare_business_action",Args(new{kind="contract",action="approve"})));
  var safe=Args(new{tool="prepare_business_action",steps=new[]{new{key="review",arguments=new{kind="order",action="review"}},new{key="confirm",arguments=new{kind="order",action="confirm"}}}});
  Assert.True(AgentService.DatabaseOnlyPreparation("prepare_operations",safe));
  var unsafePlan=Args(new{steps=new object[]{new{key="order",tool="prepare_order",arguments=new{}},new{key="file",tool="prepare_file_attachment",arguments=new{}}}});
  Assert.False(AgentService.DatabaseOnlyPreparation("prepare_operations",unsafePlan));
  Assert.False(AgentService.DatabaseOnlyPreparation("prepare_operations",safe,new(){Kind="contract",Operation="attachment"}));
 }
 static object[] ExistingOrderContractSteps(Guid order)=>new object[]{
   new{key="delivery",tool="prepare_order_delivery",arguments=new{orderId=order,recipient="测试收货人",phone="123",shippingAddress="测试交付地址"}},
   new{key="review",tool="prepare_business_action",arguments=new{kind="order",id=order,action="review",note="核对用户约定优惠"}},
   new{key="confirm",tool="prepare_business_action",arguments=new{kind="order",id=order,action="confirm"}},
   new{key="contract",tool="prepare_contract",arguments=new{orderId=new Dictionary<string,string>{{"$ref","confirm.id"}},date=BusinessDate.Today,title="组合重试合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="约定条款",payments=new[]{new{label="全款",trigger="签署后",dueDate=(DateOnly?)null,amount=90}}}}
  };
 [PostgreSqlFact]
 public Task Database_only_combination_retries_once_without_another_model_call_or_business_save()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var sales=new SalesService(new FixedUser(f.User),f.Db);
  var draft=new OrderDraft{CustomerId=f.Customer,DiscountReason="用户约定优惠",Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,DiscountPercent=10}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  var steps=ExistingOrderContractSteps(draft.Id);
  var brain=new OperationSequenceBrain(("get_order",new{id=draft.Id}),("prepare_operations",new{steps}));var faults=new ToolTransactionFaults(f.Db){Method="AddAgentProposalAsync",Remaining=1};
  var log=new HistoryAccessLog();var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain),logger:log);var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"补全交付资料、复核确认订单并准备合同，保存前确认");
  var view=await agent.GetAsync(chat);Assert.True(view.Proposals.Count==1,string.Join("\n",log.Entries)+view.Turns.Last().Error);var proposal=Assert.Single(view.Proposals);Assert.Equal("pending",proposal.State);Assert.Equal(2,faults.Attempts);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_tool_results WHERE turn_id=@turn AND tool='prepare_operations'",new{turn}));
  var before=await sales.OrderAsync(draft.Id);Assert.Equal("draft",before.Status);Assert.NotEqual("测试收货人",before.Recipient);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
  await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(chat,proposal.Id,proposal.Hash);
  Assert.Equal("confirmed",(await sales.OrderAsync(draft.Id)).Status);Assert.Equal("测试收货人",(await sales.OrderAsync(draft.Id)).Recipient);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
 });
 [PostgreSqlFact]
 public Task Existing_order_delivery_review_confirmation_contract_and_original_share_one_visible_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var scenario=await DocumentOperationsSetup(f);var sales=new SalesService(new FixedUser(f.User),f.Db);
  var draft=new OrderDraft{CustomerId=f.Customer,DiscountReason="用户约定优惠",Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100,DiscountPercent=10}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  var steps=ExistingOrderContractSteps(draft.Id).Append(new{key="original",tool="prepare_file_attachment",arguments=new{fileId=scenario.File,kind="contract",id=new Dictionary<string,string>{{"$ref","contract.id"}},category="合同正文",description="用户提供的合同原件",containsPrices=true}}).ToArray();
  var brain=new OperationSequenceBrain(("list_conversation_files",new{}),("get_order",new{id=draft.Id}),("prepare_operations",new{steps}));var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
  await agent.SendAsync(scenario.Chat,Guid.NewGuid(),"按约定补齐交付、复核确认订单、创建合同并关联现有原件，保存前统一确认");var view=await agent.GetAsync(scenario.Chat);Assert.True(view.Proposals.Count==1,brain.Feedback);Assert.All(view.Turns,t=>Assert.False(t.ContentRestricted));var proposal=Assert.Single(view.Proposals);Assert.Equal(5,JsonSerializer.Deserialize<AgentOperationsPlan>(proposal.PayloadJson)!.Steps.Count);
  await agent.ConfirmAsync(scenario.Chat,proposal.Id,proposal.Hash);await agent.ConfirmAsync(scenario.Chat,proposal.Id,proposal.Hash);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE category='合同正文'"));Assert.All((await agent.GetAsync(scenario.Chat)).Turns,t=>Assert.False(t.ContentRestricted));
 });
 [PostgreSqlFact]
 public Task Attachment_batch_conflict_is_not_replayed_and_keeps_step_diagnostics_without_database_details()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);await EnableOperations(f);var scenario=await DocumentOperationsSetup(f);var faults=new ToolTransactionFaults(f.Db){Method="AddAttachmentAsync",Remaining=1,FailInsideAttachment=true};
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(new StopOnTemporaryModel(scenario.Brain)),documents:new(new FixedUser(f.User),faults,new MonoFlow.Infrastructure.KnowledgeExtractor()));
  var turn=Guid.NewGuid();await agent.SendAsync(scenario.Chat,turn,"准备订单、确认、合同和原件关联");
  var result=await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='prepare_operations'",new{turn});using var json=JsonDocument.Parse(result!);var receipt=json.RootElement;
  Assert.True(receipt.GetProperty("status").GetString()=="temporarily_unavailable",result);Assert.Equal("data_conflict",receipt.GetProperty("code").GetString());Assert.Equal("original",receipt.GetProperty("context").GetProperty("stepKey").GetString());Assert.Equal("prepare_file_attachment",receipt.GetProperty("context").GetProperty("tool").GetString());
  Assert.True(Guid.TryParseExact(receipt.GetProperty("diagnosticId").GetString(),"N",out _));Assert.Equal(1,receipt.GetProperty("attempts").GetInt32());Assert.Equal(1,faults.Attempts);Assert.DoesNotContain("PRIVATE_SQL_DETAIL",result);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders"));Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));Assert.Empty((await agent.GetAsync(scenario.Chat)).Proposals);
 });
 sealed class StopOnTemporaryModel(IAgentModel inner):IAgentModel
 {
  public Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token)
   =>ReceiptStatus(messages)=="temporarily_unavailable"?Task.FromResult(new AgentModelReply("本次准备暂未完成，已保存结果保留。")):inner.CompleteAsync(c,messages,tools,token);
 }
 [PostgreSqlFact]
 public Task Preparation_conflicts_are_bounded_maintenance_is_not_retried_and_original_data_is_preserved()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  foreach(var code in new[]{"data_conflict","maintenance_busy"}){
   var faults=new ToolTransactionFaults(f.Db){Method="AddAgentProposalAsync",Code=code,Remaining=10};var brain=new OperationSequenceBrain(("get_order",new{id=draft.Id}),("prepare_order_delivery",new{orderId=draft.Id,recipient="不得提前保存"}));var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();var turn=Guid.NewGuid();await agent.SendAsync(chat,turn,"准备收货资料修改");
   Assert.Equal(code=="data_conflict"?3:1,faults.Attempts);Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.NotEqual("不得提前保存",(await sales.OrderAsync(draft.Id)).Recipient);
   var result=await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@turn AND tool='prepare_order_delivery'",new{turn});using var json=JsonDocument.Parse(result!);Assert.Equal(code,json.RootElement.GetProperty("code").GetString());Assert.Equal(faults.Attempts,json.RootElement.GetProperty("attempts").GetInt32());
  }
 });
 [PostgreSqlFact]
 public Task Preparation_retry_reauthorizes_after_transaction_rollback()=>DbUpMigrationTests.InAgentDatabase(async cs=>
 {
  await using var f=await Setup(cs);var sales=new SalesService(new FixedUser(f.User),f.Db);var draft=new OrderDraft{CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]};await sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
  var faults=new ToolTransactionFaults(f.Db){Method="AddAgentProposalAsync",Remaining=1,AfterFailure=async()=>{await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='order.write'");}};
  var brain=new OperationSequenceBrain(("get_order",new{id=draft.Id}),("prepare_order_delivery",new{orderId=draft.Id,recipient="不得越权保存"}));var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"准备修改收货人");
  Assert.Equal(1,faults.Attempts);Assert.Empty((await agent.GetAsync(chat)).Proposals);Assert.Contains("blocked",brain.Feedback);Assert.NotEqual("不得越权保存",(await sales.OrderAsync(draft.Id)).Recipient);
 });
 [PostgreSqlFact]public Task Document_checkpoint_retries_database_only_and_cancellation_rolls_back()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var faults=new ToolTransactionFaults(f.Db){Remaining=1};var extractor=new CountingDocumentExtractor();
  var reader=new ConversationDocumentService(new FixedUser(f.User),faults,extractor);
  var result=await reader.ReadAsync(s.Chat,s.File,[f.User],default);
  Assert.Equal(1,extractor.Calls);Assert.Equal(2,faults.Attempts);Assert.NotEmpty(result.Sections);
  Assert.NotNull(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));
  await f.Sql.ExecuteAsync("UPDATE conversation_files SET extraction_json=NULL WHERE id=@id",new{id=s.File});
  using var cancellation=new CancellationTokenSource();faults.Remaining=1;faults.Attempts=0;faults.OnFailure=cancellation.Cancel;
  await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>reader.ReadAsync(s.Chat,s.File,[f.User],cancellation.Token));
  Assert.Equal(2,extractor.Calls);Assert.Equal(1,faults.Attempts);Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));
 });
 [PostgreSqlFact]public Task Exhausted_cache_conflict_keeps_read_results_and_pending_proposal()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var faults=new ToolTransactionFaults(f.Db){Remaining=3};var extractor=new CountingDocumentExtractor();
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_product_update",new{id=f.Product,changes=new{description="待确认变更"}}),("read_conversation_file",new{fileId=s.File,offset=0}));
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain,requireConfirmation:true,confirmationReason:"测试待确认"),documents:new(new FixedUser(f.User),faults,extractor));
  await agent.SendAsync(s.Chat,Guid.NewGuid(),"准备变更并核对附件，待我确认");var view=await agent.GetAsync(s.Chat);
  Assert.Equal(1,extractor.Calls);Assert.Equal(3,faults.Attempts);Assert.Contains("needs_review",brain.Feedback);Assert.DoesNotContain("unreadable",brain.Feedback);Assert.DoesNotContain("data_conflict",brain.Feedback);
  Assert.Contains(view.Events,e=>e.Tool=="read_conversation_file"&&e.Kind=="tool_completed"&&e.Status=="completed");
  Assert.Equal("pending",Assert.Single(view.Proposals).State);Assert.NotEqual("待确认变更",(await f.Workspace.ProductAsync(f.Product)).Description);
  Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));
 });
 sealed class ArmToolFaultModel(IAgentModel inner,Action<AgentModelReply> arm):IAgentModel
 {
  public async Task<AgentModelReply> CompleteAsync(ModelConnection c,IReadOnlyList<object> messages,IReadOnlyList<AgentTool> tools,CancellationToken token){var reply=await inner.CompleteAsync(c,messages,tools,token);arm(reply);return reply;}
 }
 [PostgreSqlFact]public Task Source_read_conflict_pauses_only_that_operation_and_independent_queries_continue()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var faults=new ToolTransactionFaults(f.Db);var extractor=new CountingDocumentExtractor();
  var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}),("prepare_product_update",new{id=f.Product,changes=new{description="保留待确认"}}),("read_conversation_file",new{fileId=s.File,offset=0}),("get_product",new{id=f.Product}));
  var armed=new ArmToolFaultModel(brain,reply=>{if(reply.Call?.Name=="read_conversation_file"){faults.Method="ConversationFileMetadataAsync";faults.Remaining=3;faults.Attempts=0;}});
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(armed,requireConfirmation:true,confirmationReason:"测试待确认"),documents:new(new FixedUser(f.User),faults,extractor));
  await agent.SendAsync(s.Chat,Guid.NewGuid(),"准备变更并分别核对附件和产品");var view=await agent.GetAsync(s.Chat);var turn=Assert.Single(view.Turns);
  var failed=Assert.Single(view.Events,e=>e.Tool=="read_conversation_file"&&e.Kind=="tool_completed"&&e.Status=="temporarily_unavailable");
  Assert.Contains(view.Events,e=>e.Tool=="get_product"&&e.Kind=="tool_completed"&&e.Status=="completed"&&e.Sequence>failed.Sequence);
  var result=await f.Sql.ExecuteScalarAsync<string>("SELECT result FROM agent_tool_results WHERE turn_id=@id AND tool='read_conversation_file'",new{id=turn.Id});
  using var receipt=JsonDocument.Parse(result!);Assert.Equal("affected_operation",receipt.RootElement.GetProperty("recovery").GetProperty("scope").GetString());
  Assert.Equal(0,extractor.Calls);Assert.Contains("AGENT-P",brain.Feedback);Assert.Equal("pending",Assert.Single(view.Proposals).State);
 });
 [PostgreSqlFact]public Task Cache_fallback_does_not_return_content_after_access_is_revoked()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var s=await DocumentOperationsSetup(f,false);var faults=new ToolTransactionFaults(f.Db){Remaining=3};var extractor=new CountingDocumentExtractor();
  faults.AfterFailure=async()=>{if(faults.Remaining==0)await f.Sql.ExecuteAsync("UPDATE agent_conversations SET closed=true WHERE id=@id",new{id=s.Chat});};
  var reader=new ConversationDocumentService(new FixedUser(f.User),faults,extractor);
  var error=await Assert.ThrowsAsync<RuleViolation>(()=>reader.ReadAsync(s.Chat,s.File,[f.User],default));
  Assert.Equal("document_access_denied",error.Code);Assert.Equal(1,extractor.Calls);Assert.Equal(3,faults.Attempts);
  Assert.Null(await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@id",new{id=s.File}));
 });
 [PostgreSqlFact]public Task Unchanged_references_do_not_rewrite_the_conversation_row()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var guard=new AgentGuard();guard.Products.Add(f.Product);
  async Task Save()=>await f.Db.RunBusinessAsync(async db=>{await db.UpdateAgentGuardAsync(await db.ActorAsync(f.User),chat,guard);return true;});
  async Task<string> Version()=>(await f.Sql.ExecuteScalarAsync<string>("SELECT xmin::text FROM agent_conversations WHERE id=@chat",new{chat}))!;
  await Save();var before=await Version();await Save();Assert.Equal(before,await Version());guard.Files.Add(Guid.NewGuid());await Save();Assert.NotEqual(before,await Version());
 });
 sealed class ConflictPageUnderstanding(Func<Task> afterRead):IDocumentPageUnderstanding
 {
  public int Calls;
  public async Task<DocumentPageUnderstanding> ReadAsync(ModelConnection connection,DocumentPageImage page,CancellationToken token){Calls++;await afterRead();return new("已读取的原图文字","fixture",null);}
 }
 [PostgreSqlFact]public Task Registered_page_reads_do_not_write_guards_or_repeat_model_vision()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET images=true");var s=await DocumentOperationsSetup(f,false);
  var faults=new ToolTransactionFaults(f.Db){Method="UpdateAgentGuardAsync"};var renderer=new PageRenderer();var vision=new ConflictPageUnderstanding(()=>{faults.Attempts=0;faults.Remaining=1;return Task.CompletedTask;});
  var brain=new OperationSequenceBrain(("inspect_conversation_page",new{fileId=s.File,page=1}));
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain),documents:new(new FixedUser(f.User),faults,new UnavailableOcr(),renderer),pageUnderstanding:vision);
  await agent.SendAsync(s.Chat,Guid.NewGuid(),"核对原图");var view=await agent.GetAsync(s.Chat);
  Assert.Equal(1,renderer.Calls);Assert.Equal(1,vision.Calls);Assert.Equal(0,faults.Attempts);Assert.Contains("needs_review",brain.Feedback);
  Assert.Contains(view.Events.SelectMany(e=>e.Files),r=>r.Id==s.File);
 });
 [PostgreSqlFact]public Task Source_change_during_vision_still_blocks_returning_the_extracted_content()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET images=true");var s=await DocumentOperationsSetup(f,false);var renderer=new PageRenderer();
  var vision=new ConflictPageUnderstanding(async()=>{await f.Sql.ExecuteAsync("UPDATE stored_files SET name='changed.txt' WHERE id=(SELECT file_id FROM conversation_files WHERE id=@id)",new{id=s.File});});
  var brain=new OperationSequenceBrain(("inspect_conversation_page",new{fileId=s.File,page=1}));
  var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain),documents:new(new FixedUser(f.User),f.Db,new UnavailableOcr(),renderer),pageUnderstanding:vision);
  await agent.SendAsync(s.Chat,Guid.NewGuid(),"核对原图");Assert.Equal(1,vision.Calls);Assert.Contains("document_integrity_failed",brain.Feedback);Assert.DoesNotContain("已读取的原图文字",brain.Feedback);Assert.DoesNotContain("temporarily_unavailable",brain.Feedback);
 });
 sealed class ConcurrentRangePages:IKnowledgeExtractor,IKnowledgeSlicedExtractor
 {
  readonly RangePages inner=new();readonly TaskCompletionSource both=new(TaskCreationOptions.RunContinuationsAsynchronously);int entered;
  public string PageProfile=>inner.PageProfile;public bool CanSlice(string name)=>inner.CanSlice(name);
  public KnowledgeExtraction Extract(string name,byte[] bytes)=>throw new NotSupportedException();
  public Task<KnowledgeSliceResult> ExtractSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token)=>throw new NotSupportedException();
  public async Task<KnowledgeSliceResult> ExtractConversationSliceAsync(string name,byte[] bytes,int startPage,Action<KnowledgePageResult> page,CancellationToken token){if(Interlocked.Increment(ref entered)==2)both.TrySetResult();await both.Task.WaitAsync(TimeSpan.FromSeconds(10),token);return await new RangePages().ExtractConversationSliceAsync(name,bytes,startPage,page,token);}
 }
 [PostgreSqlFact]public Task Concurrent_document_ranges_merge_checkpoints_instead_of_losing_cached_pages()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var chat=await f.Agent.CreateAsync();var file=await new ConversationAttachmentService(new FixedUser(f.User),f.Db).UploadAsync(chat,Guid.NewGuid(),"并发读取.pdf",new MemoryStream(PdfFixture("scan")));
  var reader=new ConversationDocumentService(new FixedUser(f.User),f.Db,new ConcurrentRangePages());
  await Task.WhenAll(reader.ReadAsync(chat,file,[f.User],default,startPage:1,endPage:4),reader.ReadAsync(chat,file,[f.User],default,startPage:5,endPage:8));
  var cached=JsonSerializer.Deserialize<ConversationExtraction>((await f.Sql.ExecuteScalarAsync<string>("SELECT extraction_json FROM conversation_files WHERE id=@file",new{file}))!)!;
  Assert.Equal(Enumerable.Range(1,8),cached.ReadPageNumbers);Assert.Equal(8,cached.Sections.Count);
  var extractor=new RangePages();await new ConversationDocumentService(new FixedUser(f.User),f.Db,extractor).ReadAsync(chat,file,[f.User],default,startPage:1,endPage:8);Assert.Empty(extractor.Starts);
 });
 [Fact]public void Checkpoint_merge_preserves_nonpaged_text_and_review_flags()
 {
  var text=new ConversationExtraction("text",1,1,[new("正文","正文内容")],[1],[]){ReadPageNumbers=[1]};
  Assert.Same(text,ConversationDocumentService.MergeCheckpoint(text,text));
  var first=new ConversationExtraction("pages",2,1,[new("page 1","第一页"){Page=1}],[1],[]){ReadPageNumbers=[1]};
  var second=new ConversationExtraction("pages",2,1,[],[],[]){ReadPageNumbers=[2]};
  var merged=ConversationDocumentService.MergeCheckpoint(first,second);Assert.True(merged.IsComplete);Assert.Equal(new[]{1},merged.ReviewPages);Assert.Single(merged.Sections);
 }
 [PostgreSqlFact]public Task Read_tool_transaction_conflict_is_retried_before_returning_to_the_model()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);var faults=new ToolTransactionFaults(f.Db){Method="ProductAsync",Remaining=1};var brain=new OperationSequenceBrain(("search_products",new{search="AGENT-P"}),("get_product",new{id=f.Product}));
  var agent=new AgentService(new FixedUser(f.User),faults,new ProposalRequestModel(brain));var chat=await agent.CreateAsync();await agent.SendAsync(chat,Guid.NewGuid(),"核对产品");var view=await agent.GetAsync(chat);
  Assert.True(faults.Attempts>=2);Assert.Contains("AGENT-P",brain.Feedback);Assert.DoesNotContain("data_conflict",brain.Feedback);Assert.DoesNotContain(view.Events,e=>e.Status is "blocked" or "temporarily_unavailable");
 });
}
