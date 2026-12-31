using System.Net;
using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
 [PostgreSqlFact]public Task Weixin_text_confirms_the_delivered_draft_once()=>ConfirmDraftFromWeixin(false);
 [PostgreSqlFact]public Task Weixin_voice_transcript_confirms_the_delivered_draft_once()=>ConfirmDraftFromWeixin(true);
 [PostgreSqlFact]public Task Weixin_queued_confirmation_cannot_confirm_a_revised_draft()=>ConfirmDraftFromWeixin(false,revise:true);
 [PostgreSqlFact]public Task Weixin_confirmation_rejects_permission_revoked_after_delivery()=>ConfirmDraftFromWeixin(false,revoke:true);
 [PostgreSqlFact]public Task Weixin_unsent_notice_does_not_authorize_a_confirmation()=>ConfirmDraftFromWeixin(false,failNotice:true);
 [PostgreSqlFact]public Task Weixin_reconnection_requires_a_freshly_delivered_notice()=>ConfirmDraftAfterReconnection(false);
 [PostgreSqlFact]public Task Weixin_reconnection_rejects_a_confirmation_already_queued_on_the_old_connection()=>ConfirmDraftAfterReconnection(true);
 [PostgreSqlFact]public Task Weixin_reconnection_does_not_authorize_a_notice_that_failed_to_resend()=>ConfirmDraftAfterReconnection(false,failResend:true);
 [PostgreSqlFact]public Task Weixin_legacy_queued_confirmation_requires_a_fresh_notice()=>ConfirmDraftAfterReconnection(true,legacyInput:true);

 [PostgreSqlFact]public Task Weixin_upgrade_protects_confirmations_already_queued_with_uncertain_delivery()=>ConfirmDraftFromWeixin(false,upgrade:true);

 static Task ConfirmDraftFromWeixin(bool voice,bool revise=false,bool revoke=false,bool failNotice=false,bool upgrade=false)=>DbUpMigrationTests.InPreviousDatabase(async cs=>{
  await using var f=await Setup(cs);
  const string text="就按这份确认";
  var sent=new List<string>();
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   var reply=body.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!;
   if(failNotice&&reply.StartsWith("待确认"))return new HttpResponseMessage(HttpStatusCode.BadRequest);
   sent.Add(reply);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals);
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),binding.Id,"in/2",
   client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),"answer",null)));

  var brain=new SemanticConfirmationModel(proposal){MessageText=text};
  await using var provider=BackgroundProvider(f,brain,new(f.User));
  await DeliverWeixin(f,provider,client,binding);
  var notices=await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id));
  var offer=WeixinConfirmation.ReadReceipt(client,Assert.Single(notices))?.Offer;
  if(failNotice)Assert.Null(offer);
  else
  {
   Assert.NotNull(offer);
   Assert.Equal(proposal.Hash,offer.Target.ExpectedHash);
   Assert.Equal(binding.Generation,offer.Generation);
   var reply=Assert.Single(sent);
   var title=JsonSerializer.Deserialize<AgentQuotePreview>(proposal.PreviewJson)!.Title;
   Assert.False(string.IsNullOrWhiteSpace(title));
   Assert.Contains($"业务标题 · {ConversationText.Compact(title,80)}\n客户 · ",reply);
   Assert.Contains("可直接用自己的话回复",reply);
  }

  var timestamp=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
  object item=voice?new{voice_item=new{text}}:new{text_item=new{text}};
  var inbound=new{message_id=3,create_time_ms=timestamp,message_type=1,from_user_id=binding.Peer,context_token="context",item_list=new[]{item}};
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("confirm",inbound));
  binding=(await f.Agent.MyWeixinAsync())!;
  var input=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),row=>row.Phase=="input");
  brain.MessageId=input.Id;
  Assert.Equal(failNotice?null:proposal.Id,input.ProposalId);
  if(upgrade){
   // Recreate the previous schema with a confirmation already queued under the old rules.
   await f.Sql.ExecuteAsync("""
    ALTER TABLE weixin_messages DROP COLUMN web_confirmation_only;
    DELETE FROM schemaversions WHERE scriptname LIKE '%.20261128_001_weixin_receipt_confirmation.sql';
    INSERT INTO weixin_messages(id,binding_id,external_id,payload,phase,failure,completed_at)
    VALUES(gen_random_uuid(),@Id,'notification/upgrade','','failed','notification/unconfirmed',now())
    """,binding);
   await f.Db.MigrateAsync();
   Assert.True(Assert.Single(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id))).WebConfirmationOnly);
   Assert.True(Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.Id==input.Id).WebConfirmationOnly);
  }
  if(revise){
   await f.Sql.ExecuteAsync("UPDATE agent_proposals SET hash='revised' WHERE id=@Id",new{proposal.Id});
   proposal.Hash="revised";
  }
  if(revoke)brain.BeforeCommit=()=>f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");
  await CloseWeixinWindow(f,3);
  await DeliverWeixin(f,provider,client,binding);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),binding.ConversationId);
  await DeliverWeixin(f,provider,client,binding);
  await DeliverWeixin(f,provider,client,binding);
  if(revise||revoke||failNotice||upgrade){
   Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
   Assert.DoesNotContain(sent,reply=>reply.StartsWith("已确认并保存"));
   return;
  }

  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("replay",inbound));
  await DeliverWeixin(f,provider,client,binding);
  var view=await f.Agent.GetAsync(binding.ConversationId);
  Assert.Equal("manual",Assert.Single(view.Proposals).ConfirmationSource);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Equal(proposal.Id,AgentService.ConfirmedProposalByMessage(Assert.Single(view.Turns,t=>t.Id==input.Id)));
  Assert.Single(sent,reply=>reply.StartsWith("已确认并保存"));
  Assert.Equal(2,sent.Count);
 });

 [PostgreSqlFact]public Task Weixin_batch_accepts_a_voice_paraphrase_without_a_confirmation_keyword()=>WeixinBatchDecision(true);
 [PostgreSqlFact]public Task Weixin_batch_keeps_the_original_card_when_user_questions_confirmation()=>WeixinBatchDecision(false);

 static Task WeixinBatchDecision(bool agree)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var sent=new List<string>();
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   sent.Add(body.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  var steps=new[]{"微信组合甲","微信组合乙"}.Select((name,i)=>new{key="c"+i,arguments=new{name,parentId=(Guid?)null}}).ToArray();
  var preparation=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(new OperationSequenceBrain(("prepare_operations",new{tool="prepare_product_category",steps}))));
  await preparation.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备两项分类");
  var proposal=Assert.Single((await preparation.GetAsync(binding.ConversationId)).Proposals);
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),binding.Id,"in/2",client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),agree?"outputs":"answer",null)));
  f.Model.Mode="text";
  IAgentModel model=agree?new SemanticConfirmationModel(proposal):f.Model;
  await using var provider=BackgroundProvider(f,model,new(f.User));
  await DeliverWeixin(f,provider,client,binding);
  var notice=Assert.Single(sent);
  Assert.Contains("微信组合甲",notice);Assert.Contains("微信组合乙",notice);Assert.Contains("可直接用自己的话回复",notice);
  var reply=agree?"都核对过了，两项就照这个办吧":"先别确认，第二项能改个名字吗？";
  object item=agree?new{voice_item=new{text=reply}}:new{text_item=new{text=reply}};
  var inbound=new{message_id=3,create_time_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),message_type=1,from_user_id=binding.Peer,context_token="context",item_list=new[]{item}};
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("decision",inbound));
  await CloseWeixinWindow(f,3);
  await DeliverWeixin(f,provider,client,binding);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),binding.ConversationId);
  await DeliverWeixin(f,provider,client,binding);
  await WeixinWorker.ReceiveAsync(f.Db,client,(await f.Agent.MyWeixinAsync())!,WxBatch("repeat",inbound));
  await DeliverWeixin(f,provider,client,binding);
  var view=await f.Agent.GetAsync(binding.ConversationId);
  var original=Assert.Single(view.Proposals);
  Assert.Equal(proposal.Id,original.Id);
  Assert.Equal(agree?"confirmed":"pending",original.State);
  Assert.Equal(agree?2:0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM product_categories WHERE name IN ('微信组合甲','微信组合乙')"));
  Assert.Equal(agree?1:0,sent.Count(r=>r.StartsWith("已确认并保存")));
 });

 [Theory]
 [InlineData("quotation","新增报价草稿")]
 [InlineData("order","新增订单草稿")]
 [InlineData("contract","新增合同草稿")]
 public void Weixin_single_confirmation_summary_places_the_business_title_first(string kind,string action)
 {
  string Preview(string? title)=>JsonSerializer.Serialize(new{
   Title=title,CustomerName="验收客户",Date=new DateOnly(2026,11,27),Amount=300m,
   Currency="CNY",Totals=new{Gross=300m},Lines=new[]{new{ProductName="测试设备"}}
  });
  var proposal=new AgentProposal{Kind=kind,Operation="create",PreviewJson=Preview("设备采购\n 二期")};
  var notice=Assert.IsType<WeixinConfirmation.Notice>(WeixinConfirmation.Preview(proposal));
  var reply=WeixinDelivery.ReplyWithConfirmation("请核对","https://example.test/review",[proposal],[notice],true);
  Assert.StartsWith($"待确认 · 1 张卡\n• {action}\n业务标题 · 设备采购 二期\n客户 · 验收客户",reply);
  Assert.Single(reply.Split('\n'),line=>line.Contains("设备采购"));

  proposal.PreviewJson=Preview(null);
  Assert.StartsWith("客户 · 验收客户",Assert.IsType<WeixinConfirmation.Notice>(WeixinConfirmation.Preview(proposal)).Summary);
 }

 [Fact]
 public void Weixin_multiple_confirmation_summaries_append_only_existing_preview_titles()
 {
  AgentProposal Proposal(string kind,string operation,string json)=>new(){Kind=kind,Operation=operation,PreviewJson=json,PayloadJson="""{"Title":"提交参数不应显示"}"""};
  var longTitle=new string('甲',90);
  var proposals=new[]{
   Proposal("order","create","""{"Title":"一期订单"}"""),
   Proposal("contract","update","""{"Before":{"Title":"旧标题"},"After":{"Title":"二期合同"}}"""),
   Proposal("contract","archive_import","""{"Name":"合同","After":{"title":"存量合同标题"}}"""),
   Proposal("quotation","create","""{"Before":{"Title":"无关旧标题"}}"""),
   Proposal("shipment","create",JsonSerializer.Serialize(new{Title=longTitle})),
   Proposal("contract","create","""{"Title":"超出展示条数"}""")
  };
  const string link="https://example.test/review";
  var notices=proposals.Select((p,i)=>new WeixinConfirmation.Notice(new(p.Id,p.Hash),"操作摘要 "+(i+1),false)).ToArray();
  var reply=WeixinDelivery.ReplyWithConfirmation("请核对",link,proposals,notices,false);
  Assert.StartsWith("待确认 · 6 张卡",reply);
  Assert.Contains("修改合同草稿 · 二期合同",reply);
  Assert.Contains("新建发货单 · "+longTitle[..80],reply);
  foreach(var n in Enumerable.Range(1,6))Assert.Contains("操作摘要 "+n,reply);
  Assert.Contains(link,reply);
  Assert.DoesNotContain("旧标题",reply);
  Assert.DoesNotContain("提交参数不应显示",reply);
  Assert.Contains("超出展示条数",reply);
  Assert.DoesNotContain("可直接用自己的话回复",reply);

 }

 [PostgreSqlFact]public Task Weixin_receipt_refresh_reissues_an_offer_and_clears_web_only()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  using var http=new HttpClient();
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals);
  var key="receipt/"+proposal.Id;
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),binding.Id,key,
   client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),"receipt",proposal.Id)));
  await f.Sql.ExecuteAsync("UPDATE weixin_messages SET web_confirmation_only=true WHERE external_id=@key",new{key});
  var offer=new WeixinConfirmation.Offer(new(proposal.Id,proposal.Hash),DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),binding.Generation);
  Assert.True(await f.Db.RunBusinessAsync(w=>w.UpsertWeixinReceiptAsync(new(Guid.NewGuid(),binding.Id,key,
   client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId,Offer:offer))),"receipt",proposal.Id))));
  var row=Assert.Single(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id)));
  Assert.False(row.WebConfirmationOnly);
  Assert.Equal(offer,WeixinConfirmation.ReadReceipt(client,row)?.Offer);
 });

 [PostgreSqlFact] public Task Weixin_resends_original_archive_card_and_accepts_the_next_reply_once()=>ConfirmResentArchive(false);
 [RealAgentGatewayFact]public Task Active_gateway_confirms_the_resent_archive_from_weixin()=>ConfirmResentArchive(true);

 static Task ConfirmResentArchive(bool live)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  var sent=new List<string>();
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   sent.Add(body.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var binding=await PairWeixin(f,client);
  var contract=await PaidContract(new FixedUser(f.User),f.Db,(await CorrectionFamily(f)).Contract);
  await f.Db.RunAsync(async w=>{
   var actor=await w.ActorAsync(f.User);
   var policy=await w.AgentPolicyAsync(actor.CompanyId);
   policy.EnableStateActions=true;
   await w.SaveAgentPolicyAsync(actor,policy);
   return true;
  });
  var current=new FixedUser(f.User);
  var prepare=new AgentService(current,f.Db,new ProposalRequestModel(new OperationSequenceBrain(
   ("get_contract",new{id=contract.Id}),("prepare_business_action",new{kind="contract",id=contract.Id,action="archive",@checked=true}))));
  await prepare.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备将这份合同归档");
  var proposal=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals);
  f.Model.Mode="text";
  await using var provider=BackgroundProvider(f,f.Model,new(f.User));
  var inbound=new{message_id=31,create_time_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),message_type=1,from_user_id=binding.Peer,context_token="ctx",item_list=new[]{new{text_item=new{text="就按这份确认"}}}};
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("c31",inbound));
  await CloseWeixinWindow(f,31);
  await DeliverWeixin(f,provider,client,binding);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),binding.ConversationId);
  await DeliverWeixin(f,provider,client,binding);
  var summary=Assert.Single(sent);
  Assert.Contains(contract.Number,summary);
  Assert.Contains("已签署",summary);
  Assert.Contains("已归档",summary);
  Assert.Contains("可直接用自己的话回复",summary);
  Assert.Contains("?message="+proposal.TurnId,summary);
  var receipt=Assert.Single(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id,true)));
  var envelope=WeixinConfirmation.ReadReceipt(client,receipt)!;
  Assert.Equal(proposal.TurnId,envelope.Turn);
  Assert.Equal(proposal.Hash,envelope.Offer!.Target.ExpectedHash);
  var contracts=new ContractService(current,f.Db);
  Assert.Equal("signed",(await contracts.GetAsync(contract.Id)).Status);

  var decision=inbound with{message_id=32,create_time_ms=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),item_list=new[]{new{text_item=new{text="好的 确认归档"}}}};
  binding=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,binding,WxBatch("c32",decision));
  await CloseWeixinWindow(f,32);
  using var gatewayHttp=live?new HttpClient(ModelHttpTransport.Create()){Timeout=Timeout.InfiniteTimeSpan}:null;
  IAgentModel model=new SemanticConfirmationModel(proposal){CheckTarget=true};
  if(gatewayHttp is not null){
   var source=Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_SOURCE")!;
   await using var sql=new NpgsqlConnection(source);
   var endpoint=await sql.QuerySingleAsync<LiveEndpoint>("SELECT company_id AS company,active_version_id AS version FROM model_endpoints WHERE active_version_id IS NOT NULL");
   await using var sourceDb=new Database(source);
   var connection=(await sourceDb.QueryAsync(w=>w.ModelConnectionAsync(endpoint.Company,endpoint.Version)))!;
   var keys=new DirectoryInfo(Environment.GetEnvironmentVariable("MONOFLOW_REAL_AGENT_KEYS")!);
   var secrets=new ModelSecretProtector(DataProtectionProvider.Create(keys,o=>o.SetApplicationName("MonoFlow.ModelSecrets")));
   model=new LiveGatewayModel(new AgentModel(gatewayHttp,secrets),connection);
   await f.Sql.ExecuteAsync("UPDATE model_endpoint_versions SET model=@Model,context_window=@ContextWindow,reasoning_effort=@ReasoningEffort,api_format=@ApiFormat",connection);
  }
  var incoming=Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.Phase=="input");
  Assert.Equal(proposal.Id,incoming.ProposalId);
  await using var approver=BackgroundProvider(f,model,new(f.User));
  await DeliverWeixin(f,approver,client,binding);
  await WaitRun(approver.GetRequiredService<AgentRunService>(),binding.ConversationId,TimeSpan.FromMinutes(3));
  await DeliverWeixin(f,approver,client,binding);
  await WeixinWorker.ReceiveAsync(f.Db,client,(await f.Agent.MyWeixinAsync())!,WxBatch("replay",decision));
  await DeliverWeixin(f,approver,client,binding);
  var decisionTurn=(await f.Agent.GetAsync(binding.ConversationId)).Turns.Single(t=>t.Id==incoming.Id);
  Assert.True((await contracts.GetAsync(contract.Id)).Status=="archived",$"{decisionTurn.State}: {decisionTurn.Error} {decisionTurn.Answer}");
  Assert.Single(sent,r=>r.StartsWith("已确认并保存"));
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action='contract.archive' AND resource_id=@Id",new{contract.Id}));
 });
 [PostgreSqlFact] public Task Weixin_does_not_bind_a_delayed_reply_to_an_older_card_until_reshown()=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);using var http=new HttpClient();var client=new WeixinClient(http,new EphemeralDataProtectionProvider());var binding=await PairWeixin(f,client);
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"准备第一份报价");
  var a=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals);
  await f.Agent.SendAsync(binding.ConversationId,Guid.NewGuid(),"另建一份报价");
  var b=Assert.Single((await f.Agent.GetAsync(binding.ConversationId)).Proposals,p=>p.Id!=a.Id);
  var delivered=DateTimeOffset.UtcNow.AddSeconds(-20).ToUnixTimeMilliseconds();
  foreach(var p in new[]{a,b}){
   WeixinConfirmation.Offer? offer=p.Id==a.Id?new(new(p.Id,p.Hash),delivered,binding.Generation):null;
   await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),binding.Id,"receipt/"+p.Id,client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",p.TurnId,Offer:offer))),"receipt",p.Id)));
  }
  var input=JsonSerializer.SerializeToElement(new{create_time_ms=delivered+10000,item_list=new[]{new{text_item=new{text="好的"}}}});
  var both=await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id,true));
  Assert.Null(WeixinConfirmation.Match(client,both,input,binding.Generation));
  await f.Sql.ExecuteAsync("UPDATE agent_proposals SET state='cancelled' WHERE id=@Id",new{b.Id});
  var remaining=await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id,true));
  Assert.Null(WeixinConfirmation.Match(client,remaining,input,binding.Generation));
  var renewed=new WeixinConfirmation.Offer(new(a.Id,a.Hash),delivered+15000,binding.Generation);
  await f.Db.RunBusinessAsync(w=>w.UpsertWeixinReceiptAsync(new(Guid.NewGuid(),binding.Id,"receipt/"+a.Id,
   client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",a.TurnId,Offer:renewed))),"receipt",a.Id)));
  var latest=await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id,true));
  Assert.Null(WeixinConfirmation.Match(client,latest,input,binding.Generation));
  var next=JsonSerializer.SerializeToElement(new{create_time_ms=renewed.DeliveredAt+1,item_list=new[]{new{text_item=new{text="就照这份办"}}}});
  Assert.Equal(renewed.Target,WeixinConfirmation.Match(client,latest,next,binding.Generation));
 });

 static Task ConfirmDraftAfterReconnection(bool queued,bool failResend=false,bool legacyInput=false)=>DbUpMigrationTests.InAgentDatabase(async cs=>{
  await using var f=await Setup(cs);
  const string text="就按这份确认";
  var sent=new List<string>();
  using var http=new HttpClient(new WeixinHttp(async(req,ct)=>{
   using var body=JsonDocument.Parse(await req.Content!.ReadAsStringAsync(ct));
   var reply=body.RootElement.GetProperty("msg").GetProperty("item_list")[0].GetProperty("text_item").GetProperty("text").GetString()!;
   if(failResend&&reply.StartsWith("待确认")&&sent.Any(r=>r.StartsWith("待确认")))return new HttpResponseMessage(HttpStatusCode.BadRequest);
   sent.Add(reply);
   return WeixinResponse(new{ret=0});
  }));
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var previous=await PairWeixin(f,client);
  await f.Agent.SendAsync(previous.ConversationId,Guid.NewGuid(),"准备报价");
  var proposal=Assert.Single((await f.Agent.GetAsync(previous.ConversationId)).Proposals);
  await f.Db.RunBusinessAsync(w=>w.AddWeixinMessageAsync(new(Guid.NewGuid(),previous.Id,"in/2",
   client.Seal(JsonSerializer.Serialize(new WeixinDelivery.Envelope("context",proposal.TurnId))),"answer",null)));
  async Task<WeixinConfirmation.Offer> ReadOffer(WeixinBinding binding){
   var row=Assert.Single(await f.Db.QueryAsync(w=>w.WeixinPendingConfirmationNoticesAsync(binding.Id)));
   return Assert.IsType<WeixinConfirmation.Offer>(WeixinConfirmation.ReadReceipt(client,row)?.Offer);
  }
  object Reply(WeixinBinding binding,int id,long timestamp)=>new{message_id=id,create_time_ms=timestamp,message_type=1,from_user_id=binding.Peer,context_token="context",item_list=new[]{new{text_item=new{text}}}};
  async Task<WeixinMessage> Receive(WeixinBinding binding,int id,long timestamp){
   var connection=(await f.Agent.MyWeixinAsync())!;
   Assert.Equal(binding.Generation,connection.Generation);
   await WeixinWorker.ReceiveAsync(f.Db,client,connection,WxBatch("confirm-"+id,Reply(binding,id,timestamp)));
   await CloseWeixinWindow(f,id);
   return Assert.Single(await f.Db.QueryAsync(w=>w.PendingWeixinAsync(binding.Id)),m=>m.Phase=="input");
  }
  var oldBrain=new SemanticConfirmationModel(proposal){MessageText=text};
  await using var provider=BackgroundProvider(f,oldBrain,new(f.User));
  await DeliverWeixin(f,provider,client,previous,includeWelcome:true);
  var oldOffer=await ReadOffer(previous);
  Assert.Equal(previous.Generation,oldOffer.Generation);
  var early=queued?await Receive(previous,3,oldOffer.DeliveredAt):null;
  if(early is not null){
   Assert.Equal(proposal.Id,early.ProposalId);
   if(legacyInput){
    var legacy=client.Seal(JsonSerializer.Serialize(new{Context="context",Text=text,Files=Array.Empty<WeixinUpload>(),Confirmation=oldOffer.Target}));
    await f.Sql.ExecuteAsync("UPDATE weixin_messages SET payload=@legacy WHERE id=@Id",new{legacy,early.Id});
   }
  }
  await f.Db.RunBusinessAsync(async w=>{await w.PauseWeixinAsync(previous.Generation);return true;});
  await f.Agent.ConnectWeixinAsync(previous.Generation,previous.Peer,"another-bot",client.Seal("new-token"),previous.Endpoint,previous.Site,client.Seal("234567"));
  var pairing=(await f.Agent.MyWeixinAsync())!;
  await WeixinWorker.ReceiveAsync(f.Db,client,pairing,WxBatch("paired",WxInput(10,"234567")));
  var current=(await f.Agent.MyWeixinAsync())!;
  Assert.Equal("active",current.State);
  Assert.Equal(previous.Id,current.Id);
  Assert.NotEqual(previous.Generation,current.Generation);

  if(!queued){
   early=await Receive(current,3,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
   Assert.Null(early.ProposalId);
  }
  oldBrain.MessageId=early!.Id;
  await DeliverWeixin(f,provider,client,current,includeWelcome:true);
  await WaitRun(provider.GetRequiredService<AgentRunService>(),current.ConversationId);
  await DeliverWeixin(f,provider,client,current);
  Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  if(queued){
   Assert.Contains(sent,r=>r.StartsWith("微信连接已更新"));
   Assert.False(await f.Agent.MessageSavedAsync(current.ConversationId,early.Id));
  }

  var fresh=await ReadOffer(current);
  if(failResend){
   Assert.Equal(oldOffer,fresh);
   var stillUnscoped=await Receive(current,4,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
   Assert.Null(stillUnscoped.ProposalId);
   return;
  }
  Assert.Equal(current.Generation,fresh.Generation);
  Assert.Equal(oldOffer.Target,fresh.Target);
  Assert.Equal(2,sent.Count(r=>r.StartsWith("待确认")&&r.Contains($"/xiaoyi/{current.ConversationId}?message={proposal.TurnId}")));
  var confirmation=await Receive(current,4,fresh.DeliveredAt);
  Assert.Equal(proposal.Id,confirmation.ProposalId);
  var newBrain=new SemanticConfirmationModel(proposal){MessageId=confirmation.Id,MessageText=text};
  await using var reconnected=BackgroundProvider(f,newBrain,new(f.User));
  await DeliverWeixin(f,reconnected,client,current);
  await WaitRun(reconnected.GetRequiredService<AgentRunService>(),current.ConversationId);
  await DeliverWeixin(f,reconnected,client,current);
  Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
  Assert.Single(sent,r=>r.StartsWith("已确认并保存"));
 });

 [Fact]
 public void Weixin_action_preview_serializes_business_identity()
 {
  var preview=new AgentActionPreview("contract",Guid.NewGuid(),"CT-2026-000047",3,"archive","signed","archived","",null,null,null,"合同归档"){Title="年度设备采购合同",CustomerName="验收客户"};
  using var json=JsonDocument.Parse(JsonSerializer.Serialize(preview));
  Assert.Equal("年度设备采购合同",json.RootElement.GetProperty("Title").GetString());
  Assert.Equal("验收客户",json.RootElement.GetProperty("CustomerName").GetString());
 }

 [Fact]
 public void Weixin_action_summary_adds_title_and_customer_before_status_lines()
 {
  var preview=JsonSerializer.Serialize(new AgentActionPreview("contract",Guid.NewGuid(),"CT-2026-000047",3,"archive","signed","archived","",null,null,null,"合同归档"){Title="年度设备采购合同",CustomerName="验收客户"});
  var proposal=new AgentProposal{Kind="contract",Operation="action",PreviewJson=preview};
  const string card="归档合同 · CT-2026-000047\n已签署 → 已归档";
  var summary=WeixinCardSummary.AddBusinessIdentity(card,proposal);
  Assert.StartsWith("业务标题 · 年度设备采购合同\n客户 · 验收客户\n\n"+card,summary);
  Assert.Equal(summary,WeixinCardSummary.AddBusinessIdentity(summary,proposal));

  var nested=new AgentProposal{Kind="contract",Operation="update",PreviewJson="""{"After":{"Title":"归档合同","CustomerName":"历史客户"}}"""};
  Assert.StartsWith("业务标题 · 归档合同\n客户 · 历史客户\n\n摘要",WeixinCardSummary.AddBusinessIdentity("摘要",nested));
 }

 [Fact]
 public void Weixin_confirmation_context_rejects_old_messages_and_ambiguous_notices()
 {
  using var http=new HttpClient();
  var client=new WeixinClient(http,new EphemeralDataProtectionProvider());
  var target=new MessageConfirmationTarget(Guid.NewGuid(),"hash");
  var generation=Guid.NewGuid();
  var notice=new WeixinMessage(Guid.NewGuid(),Guid.NewGuid(),"receipt/"+target.ProposalId,client.Seal(JsonSerializer.Serialize(
   new WeixinDelivery.Envelope("context",Guid.NewGuid(),Offer:new(target,1000,generation)))),"receipt",target.ProposalId);
  var legacy=notice with{Payload=client.Seal(JsonSerializer.Serialize(new{Offer=new{Target=target,DeliveredAt=1000}}))};
  JsonElement Inbound(long time)=>JsonSerializer.SerializeToElement(new{create_time_ms=time,item_list=new[]{new{text_item=new{text="确认"}}}});
  Assert.Equal(target,WeixinConfirmation.Match(client,[notice],Inbound(1001),generation));
  Assert.Null(WeixinConfirmation.Match(client,[notice],Inbound(999),generation));
  Assert.Null(WeixinConfirmation.Match(client,[notice],Inbound(1001),Guid.NewGuid()));
  Assert.Null(WeixinConfirmation.Match(client,[legacy],Inbound(1001),generation));
  Assert.Null(WeixinConfirmation.Match(client,[notice with{Phase="done",Payload=""}],Inbound(1001),generation));
  Assert.Null(WeixinConfirmation.Match(client,[notice,notice with{Id=Guid.NewGuid()}],Inbound(1001),generation));
  Assert.Null(WeixinConfirmation.Match(client,[notice],JsonSerializer.SerializeToElement(new{}),generation));
 }
}
