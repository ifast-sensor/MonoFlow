using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 // Opt-in acceptance: read the local Agent configuration; send only synthetic documents/data.
 // Each case owns a temporary database and stops at the normal confirmation boundary.
 [RealAgentGatewayFact] public async Task Active_model_distinguishes_order_contracts_from_record_only_archives()
 {
  await using var source=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE"));await source.OpenAsync();
  var endpoint=await source.QuerySingleAsync<LiveEndpoint>("SELECT company_id AS company,active_version_id AS version FROM model_endpoints WHERE active_version_id IS NOT NULL");
  await using var sourceDb=new Database(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE")!);
  var connection=(await sourceDb.RunAsync(db=>db.ModelConnectionAsync(endpoint.Company,endpoint.Version)))!;
  var policy=await source.QuerySingleOrDefaultAsync<AgentRuntimePolicy>("""
   SELECT revision,maximum_rounds AS MaximumRounds,timeout_seconds AS TimeoutSeconds,instructions,
    COALESCE((to_jsonb(p)->>'enable_state_actions')::boolean,false) AS EnableStateActions,
    COALESCE((to_jsonb(p)->>'enable_artifacts')::boolean,false) AS EnableArtifacts
   FROM agent_runtime_policies p WHERE company_id=@Company ORDER BY revision DESC LIMIT 1
   """,endpoint)??new();
  var secret=new ModelSecretProtector(DataProtectionProvider.Create(new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!),o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
  using var http=new HttpClient(ModelHttpTransport.Create()){Timeout=Timeout.InfiniteTimeSpan};
  await using var embedding=new LocalKnowledgeEmbedding(Environment.GetEnvironmentVariable("MONOFLOW_TEST_BUSINESS_MODEL"));
  var catalog=new AgentToolCatalog(embedding);await catalog.WarmAsync();
  var reports=new List<object>();var failures=new List<string>();
  string[] scenarios=["signed_only","shipment_supplement","historical_only","unclear","existing_order","existing_contract"];
  if(Environment.GetEnvironmentVariable("MONOFLOW_CONTRACT_INTENT_CASE") is {Length:>0} selected)scenarios=scenarios.Where(selected.Split('|').Contains).ToArray();
  Assert.NotEmpty(scenarios);
  foreach(var scenario in scenarios)await DbUpMigrationTests.InAgentDatabase(async cs=>
  {
   await using var f=await Setup(cs);var current=new FixedUser(f.User);
   await f.Sql.ExecuteAsync("""
    UPDATE model_endpoint_versions SET base_url=@BaseUrl,model=@Model,context_window=@ContextWindow,
     reasoning_effort=@ReasoningEffort,tools=@Tools,images=@Images,api_format=@ApiFormat,
     web_enabled=@WebEnabled,web_tools_json=@WebToolsJson
    """,connection);
   var settings=new ModelEndpointService(current,f.Db,new Secrets(),new Probe());
   policy.Revision=(await settings.PolicyAsync()).Revision;await settings.SavePolicyAsync(policy);
   var model=new TimedLiveToolModel(new AgentModel(http,secret),connection);
   var agent=new AgentService(current,f.Db,model,embedding:embedding,documents:new(current,f.Db,new KnowledgeExtractor()),toolCatalog:catalog);
   await agent.SetPreferenceAsync("direct");var chat=await agent.CreateAsync();
   Guid? existingOrder=null,existingContract=null;
   if(scenario=="existing_contract")
   {
    var ids=await QueryDocumentsFixture(f);
    existingOrder=ids.Order;
    existingContract=ids.Contract;
   }
   else if(scenario=="existing_order")
   {
    var sales=new SalesService(current,f.Db);
    existingOrder=await sales.SaveDirectOrderAsync(new(){CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=10,UnitPrice=100,TaxRate=13}]},Guid.NewGuid());
   }
   var sku=await f.Sql.QuerySingleAsync<string>("SELECT code FROM product_specifications WHERE product_id=@Product AND is_default",f);
   var date=scenario=="historical_only"?BusinessDate.Today.AddYears(-2):BusinessDate.Today;
   var text=scenario=="unclear"
    ?$"合同\n甲方：小易测试客户（AGENT-C）。\n乙方：本公司。\n签署日期：{date:yyyy-MM-dd}，双方已签章。\n本页为签章页，其余条款未提供。"
    :$"查询验收合同\n甲方（买方）：小易测试客户（AGENT-C）。乙方（卖方）：本公司。\n签署日期：{date:yyyy-MM-dd}，双方已签章。\n采购小易测试型号（产品编码 AGENT-P，销售 SKU {sku}）10 台，未税单价100元，税率13%，含税总额1130元。\n付款：签署后付全款1130元。交付：签署后10日内交货。\n联系人张工，电话123；收货地址上海测试路。";
   var bytes=ContractIntentDocument(text);var originalId=await new ConversationAttachmentService(current,f.Db).UploadAsync(chat,Guid.NewGuid(),"双签合同.docx",new MemoryStream(bytes));
   var input=scenario switch
   {
    "historical_only"=>"这份往年的双签合同归档，只留存旧合同，不在系统里管理订单和发货。",
    "unclear"=>"这个合同归档一下。",
    "existing_order"=>"这份销售合同对应的订单已录入，请补上主合同和原件。",
    "existing_contract"=>"双签合同归档。这份业务系统里已经录入过，只补充合同原件。",
    _=>"双签合同归档"
   };
   var liveInput=new AgentRunInput();var appended=false;var watch=Stopwatch.StartNew();string? error=null;
   Console.WriteLine($"CONTRACT INTENT START {scenario}: {connection.Model}; reasoning={connection.ReasoningEffort}");
   using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));
   try
   {
    await agent.SendAsync(chat,Guid.NewGuid(),input,timeout.Token,progress:async e=>
    {
     if(scenario!="shipment_supplement"||appended||e.Kind!="tool_started")return;
     appended=true;var shipment=ContractIntentDocument($"发货清单\n客户：小易测试客户（AGENT-C）。\n对应查询验收合同，小易测试型号 AGENT-P，SKU {sku}，10 台。\n发货日期：{BusinessDate.Today:yyyy-MM-dd}。收货人张工，电话123，地址上海测试路。\n状态：已发货，尚未签收。");
     var upload=new ConversationUpload(Guid.NewGuid(),"发货清单.docx",shipment.Length,Convert.ToHexString(SHA256.HashData(shipment)),()=>new MemoryStream(shipment));
     Assert.True(await liveInput.AppendAsync(new(Guid.NewGuid(),"发货单，已发货",[upload],[]),timeout.Token));
    },liveInput:liveInput);
   }
   catch(Exception ex){error=ex.GetType().Name+": "+ex.Message;}
   watch.Stop();var view=await agent.GetAsync(chat);
   var receipts=(await f.Sql.QueryAsync<AgentToolResult>("SELECT turn_id,round,tool,arguments,result,outline_json FROM agent_tool_results WHERE turn_id IN (SELECT id FROM agent_turns WHERE conversation_id=@chat) ORDER BY round",new{chat})).ToArray();
   var prepared=receipts.SelectMany(r=>r.Tool=="prepare_operations"
    ?JsonSerializer.Deserialize<JsonElement>(r.Arguments).GetProperty("steps").EnumerateArray().Select(s=>s.GetProperty("tool").GetString()!).ToArray()
    :new[]{r.Tool}).ToArray();
   var answer=view.Turns.Single(t=>t.InvokeAgent).Answer;
   // A choice request such as 请回复 1 或 2 is a clarification without a question mark.
   var asksQuestion=answer.Contains('？')||answer.Contains('?')||new[]{"请确认","请先确认","请回复","请补充","请提供","请选","需要您确认","需要你确认"}.Any(answer.Contains);
   // Asking whether to keep a record or manage the sale is the misjudgment this acceptance forbids.
   var asksPurpose=asksQuestion&&(answer.Contains("订单")||answer.Contains("发货"))&&(answer.Contains("历史合同")||answer.Contains("历史备查")||answer.Contains("不管理履约"));
   var issues=new List<string>();if(error is not null)issues.Add(error);
   if(view.Turns.Single(t=>t.InvokeAgent).State!="ready")issues.Add("reply not ready");
   if(!receipts.Any(r=>r.Tool is "read_conversation_file" or "read_document_pages"))issues.Add("original not read");
   if(scenario=="historical_only")
   {
    if(!view.Proposals.Any(p=>p.Operation=="archive_import"&&p.ApprovalReady))issues.Add("missing archive proposal");
    if(prepared.Contains("prepare_order")||prepared.Contains("prepare_contract"))issues.Add("unexpected order/contract preparation");
   }
   else
   {
    if(prepared.Contains("prepare_contract_archive"))issues.Add("unexpected record-only archive");
    // Default is a sales order contract; only an explicit history-only request may ask this.
    if(asksPurpose)issues.Add("asked sales-versus-record-only instead of defaulting to a sales contract");
    if(scenario=="unclear")
    {
     // Signature page only: ask for the missing order details, never offer record-only storage.
     if(view.Proposals.Count!=0)issues.Add("incomplete intent prepared a write");
     if(!asksQuestion)issues.Add("missing clarification question");
    }
    else
    {
     try
     {
      var card=Assert.Single(view.Proposals,p=>p.State=="pending");
      Assert.True(card.ApprovalReady,"The final proposal must be ready for confirmation.");
      AssertSalesContractOriginal(card,originalId,existingOrder,existingContract);
     }
     catch(Xunit.Sdk.XunitException ex){issues.Add(ex.Message);}
    }
   }
   if(scenario=="shipment_supplement"&&(!appended||!view.Turns.Any(t=>!t.InvokeAgent&&ConversationTurnMetadata.InputReceived(t))))issues.Add("supplement not consumed");
   var contracts=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts");var orders=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM orders");
   if(contracts!=(scenario=="existing_contract"?1:0)||orders!=(existingOrder.HasValue?1:0))issues.Add("business records changed before confirmation");
   reports.Add(new{scenario,input,document=text,connection.Model,connection.ApiFormat,connection.ReasoningEffort,totalMs=watch.ElapsedMilliseconds,appended,asksPurpose,requests=model.Requests,receipts,turns=view.Turns.Select(t=>new{t.InvokeAgent,t.State,t.Input,t.Answer,t.Error}),proposals=view.Proposals.Select(p=>new{p.Kind,p.Operation,p.State,p.ApprovalReady,p.PreviewJson}),issues});
   if(Environment.GetEnvironmentVariable("MONOFLOW_AGENT_ACCEPTANCE_OUTPUT") is {Length:>0} output)await File.WriteAllTextAsync(output,JsonSerializer.Serialize(reports,new JsonSerializerOptions{WriteIndented=true}));
   Console.WriteLine($"CONTRACT INTENT END {scenario}: {watch.ElapsedMilliseconds} ms; issues={string.Join(';',issues)}");
   failures.AddRange(issues.Select(i=>scenario+": "+i));
  });
  Assert.True(failures.Count==0,string.Join("\n",failures));
 }
 // Check the persisted confirmation card. A tool call may have failed or been superseded.
 static void AssertSalesContractOriginal(AgentProposal card,Guid fileId,Guid? existingOrder=null,Guid? existingContract=null)
 {
  var steps=card.Operation=="batch"?JsonSerializer.Deserialize<AgentOperationsPlan>(card.PreviewJson)!.Steps:[];
  AgentFileAttachmentPreview attachment;
  Guid contractId;
  if(existingContract is Guid savedContract)
  {
   contractId=savedContract;
   var original=card.Operation=="batch"?Assert.Single(steps).Proposal:card;
   Assert.Equal("attachment",original.Operation);
   attachment=JsonSerializer.Deserialize<AgentFileAttachmentPreview>(original.PreviewJson)!;
  }
  else
  {
   Assert.Equal("batch",card.Operation);
   Assert.DoesNotContain(steps,s=>s.Proposal.Operation=="archive_import");
   var orders=steps.Where(s=>s.Tool is "prepare_order" or "prepare_quotation_conversion").ToList();
   Guid orderId;
   if(existingOrder is Guid savedOrder){Assert.Empty(orders);orderId=savedOrder;}
   else{orderId=Assert.Single(orders).ResultId;Assert.NotEqual(Guid.Empty,orderId);}

   var contract=Assert.Single(steps,s=>s.Tool=="prepare_contract");
   var preview=JsonSerializer.Deserialize<AgentContractPreview>(contract.Proposal.PreviewJson)!;
   Assert.Equal(orderId,preview.OrderId);
   contractId=contract.ResultId;
   Assert.NotEqual(Guid.Empty,contractId);
   var attachments=steps.Where(s=>s.Proposal.Operation=="attachment")
    .Select(s=>JsonSerializer.Deserialize<AgentFileAttachmentPreview>(s.Proposal.PreviewJson)!);
   attachment=Assert.Single(attachments,a=>a.FileId==fileId&&a.Kind=="contract");
  }
  Assert.Equal("contract",attachment.Kind);
  Assert.Equal(contractId,attachment.Id);
  Assert.Equal(fileId,attachment.FileId);
 }
 static byte[] ContractIntentDocument(string text)
 {
  XNamespace w="http://schemas.openxmlformats.org/wordprocessingml/2006/main";
  var body=new XElement(w+"document",new XAttribute(XNamespace.Xmlns+"w",w),new XElement(w+"body",text.Split('\n').Select(line=>new XElement(w+"p",new XElement(w+"r",new XElement(w+"t",line))))));
  return TemplateIntakeTests.Zip([
   ("[Content_Types].xml","<Types xmlns='http://schemas.openxmlformats.org/package/2006/content-types'><Default Extension='rels' ContentType='application/vnd.openxmlformats-package.relationships+xml'/><Default Extension='xml' ContentType='application/xml'/><Override PartName='/word/document.xml' ContentType='application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml'/></Types>"),
   ("_rels/.rels","<Relationships xmlns='http://schemas.openxmlformats.org/package/2006/relationships'><Relationship Id='rId1' Type='http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument' Target='word/document.xml'/></Relationships>"),
   ("word/document.xml",body.ToString())]);
 }
}
