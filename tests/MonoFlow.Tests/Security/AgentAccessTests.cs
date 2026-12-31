using System.Text.Json;
using Dapper;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MonoFlow.Web;
using System.Net;
using System.Net.Http.Json;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Agent_access_commits_without_chat_and_rechecks_grants_and_token_on_replay()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var tokens=new PersonalApiTokens(new FixedUser(f.User),f.Db);
        var secret=await tokens.CreateAsync("WorkBuddy");
        var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
        Assert.NotNull(identity);
        var access=new AgentAccessBusiness(new(identity!),f.Db);
        var tools=await access.ListAsync();
        Assert.Contains(tools,x=>x.Name=="save_quotation"&&!x.ReadOnly);
        Assert.Contains(tools,x=>x.Name=="check_delete_order"&&x.ReadOnly);
        var key=Guid.NewGuid();
        JsonElement Quote(int quantity)=>JsonSerializer.SerializeToElement(new{requestId=key,input=new{customerId=f.Customer,title="外部报价",lines=new[]{new{productId=f.Product,quantity,grossUnitPrice=113,taxRate=13}}}});
        var replies=await Task.WhenAll(access.CallAsync("save_quotation",Quote(2)),access.CallAsync("save_quotation",Quote(2)));
        Guid Id(object reply)=>JsonSerializer.SerializeToElement(reply).GetProperty("id").GetGuid();
        Assert.Equal(Id(replies[0]),Id(replies[1]));
        var quote=await new SalesService(new FixedUser(f.User),f.Db).QuoteAsync(Id(replies[0]));
        Assert.Equal(226m,quote.Gross);
        var draft=Assert.IsType<QuoteDraft>(await access.CallAsync("get_quotation_draft",JsonSerializer.SerializeToElement(new{id=quote.Id})));
        Assert.Equal(quote.Version,draft.Version);
        Assert.Equal(PricingCalculator.Inclusive,draft.PriceBasis);
        var commentId=Guid.NewGuid();
        var comment=JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{target=new{kind="quotation",id=quote.Id},id=commentId,version=0,body="已核对交期"}});
        Assert.Equal(commentId,Id(await access.CallAsync("save_document_comment",comment)));
        Assert.Equal(commentId,Id(await access.CallAsync("save_document_comment",comment)));
        var comments=JsonSerializer.SerializeToElement(await access.CallAsync("list_document_comments",JsonSerializer.SerializeToElement(new{kind="quotation",id=quote.Id})));
        Assert.Contains(comments.GetProperty("items").EnumerateArray(),item=>item.GetProperty("body").GetString()=="已核对交期");
        var sharedInput=JsonSerializer.SerializeToElement(new{search="AGENT-C",match="exact"});
        var customers=JsonSerializer.SerializeToElement(await access.CallAsync("find_customers",sharedInput),new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal(f.Customer,Assert.Single(customers.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>access.CallAsync("search_tools",sharedInput))).Code);
        Assert.Equal(0,f.Model.CallsInTurn);
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations"));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_conversations"));
        await Assert.ThrowsAsync<RuleViolation>(()=>access.CallAsync("save_quotation",Quote(3)));
        await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='quotation.write'");
        Assert.DoesNotContain(await access.ListAsync(),x=>x.Name=="save_quotation");
        Assert.Equal("access_denied",(await Assert.ThrowsAsync<RuleViolation>(()=>access.CallAsync("save_quotation",Quote(2)))).Code);
        var token=Assert.Single(await tokens.ListAsync());
        await tokens.RevokeAsync(token.Id);
        Assert.Null(await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret))));
        Assert.Equal("session_revoked",(await Assert.ThrowsAsync<RuleViolation>(()=>access.ListAsync())).Code);
    });

    [PostgreSqlFact]
    public Task Agent_access_saves_parameter_definition_without_chat_guard()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var tokens=new PersonalApiTokens(new FixedUser(f.User),f.Db);
        var secret=await tokens.CreateAsync("MCP 参数定义");
        var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
        var access=new AgentAccessBusiness(new(identity!),f.Db);
        var product=await f.Workspace.ProductAsync(f.Product);
        var id=Guid.NewGuid();
        var reply=JsonSerializer.SerializeToElement(await access.CallAsync("save_parameter_definition",JsonSerializer.SerializeToElement(new{requestId=Guid.NewGuid(),input=new{id,categoryId=product.CategoryId,key="INPUT_VOLTAGE",label="输入电压",kind="Text",unit="",required=false,sortOrder=10,active=true,version=0}})));
        Assert.Equal(id,reply.GetProperty("id").GetGuid());
        var definition=Assert.Single(await f.Workspace.ParameterDefinitionsAsync(product.CategoryId));
        Assert.Equal("INPUT_VOLTAGE",definition.Key);
        Assert.Equal("输入电压",definition.Label);
    });

    [PostgreSqlFact]
    public Task Agent_access_http_authenticates_each_request_and_archives_staged_original()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var tokens=new PersonalApiTokens(new FixedUser(f.User),f.Db);
        var secret=await tokens.CreateAsync("HTTP test");
        var builder=WebApplication.CreateBuilder();builder.WebHost.UseUrls("http://127.0.0.1:0");builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IUnitOfWork>(f.Db);
        builder.Services.AddSingleton<IImageOptimizer,MonoFlow.Infrastructure.ImageOptimizer>();
        builder.Services.AddAuthorization();builder.Services.AddAgentAccess();
        await using var app=builder.Build();app.Use(async(context,next)=>{try{await next(context);}catch(Exception ex){context.Response.StatusCode=500;await context.Response.WriteAsync(ex.ToString());}});app.UseAuthentication();app.UseAuthorization();app.MapAgentAccess();await app.StartAsync();
        using var client=new HttpClient{BaseAddress=new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single())};
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/event-stream");
        Task<HttpResponseMessage> Rpc(string method,object args)=>client.PostAsJsonAsync("/mcp",new{jsonrpc="2.0",id=1,method,@params=args});
        Assert.Equal(HttpStatusCode.Unauthorized,(await Rpc("tools/list",new{})).StatusCode);
        client.DefaultRequestHeaders.Authorization=new("Bearer",secret);
        var hello=await Rpc("initialize",new{protocolVersion="2025-11-25",capabilities=new{},clientInfo=new{name="regression",version="1"}});
        hello.EnsureSuccessStatusCode();Assert.Contains("serverInfo",await hello.Content.ReadAsStringAsync());
        client.DefaultRequestHeaders.Add("MCP-Protocol-Version","2025-11-25");
        var list=await Rpc("tools/list",new{});list.EnsureSuccessStatusCode();
        var body=await list.Content.ReadAsStringAsync();
        var payload=list.Content.Headers.ContentType?.MediaType=="text/event-stream"
            ?body.Split('\n').Single(line=>line.StartsWith("data:",StringComparison.Ordinal))[5..].Trim()
            :body;
        using var catalogue=JsonDocument.Parse(payload);
        var tools=catalogue.RootElement.GetProperty("result").GetProperty("tools").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!);
        var replacement=tools["replace_contract_evidence"].GetProperty("inputSchema").GetProperty("properties").GetProperty("input");
        Assert.True(replacement.GetProperty("properties").TryGetProperty("uploadFileId",out _));
        Assert.True(replacement.GetProperty("properties").TryGetProperty("replacementId",out _));
        var required=replacement.GetProperty("required").EnumerateArray().Select(x=>x.GetString()).ToArray();
        Assert.DoesNotContain("uploadFileId",required);
        Assert.DoesNotContain("replacementId",required);
        Assert.False(tools["create_customer"].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        Assert.True(tools["save_quotation"].GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
        foreach(var kind in new[]{"quotation","order","contract","shipment"})
        {
            var check="check_delete_"+kind;
            Assert.True(tools[check].GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
            var delete=tools["delete_"+kind];
            Assert.True(delete.GetProperty("annotations").GetProperty("destructiveHint").GetBoolean());
            Assert.Contains(check,delete.GetProperty("description").GetString());
        }
        var upload=await client.PostAsync("/mcp/files?name=contract.pdf",new ByteArrayContent("%PDF-1.4 original"u8.ToArray()));
        Assert.True(upload.IsSuccessStatusCode,await upload.Content.ReadAsStringAsync());var fileId=(await upload.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileId").GetGuid();
        var stored=await f.Sql.ExecuteScalarAsync<Guid>("SELECT file_id FROM agent_access_uploads WHERE id=@fileId",new{fileId});
        var args=new{name="archive_contract",arguments=new{requestId=Guid.NewGuid(),input=new{contract=new{title="外部合同归档",customerId=f.Customer,date=DateOnly.FromDateTime(DateTime.Today)},fileId}}};
        for(var i=0;i<2;i++){var saved=await Rpc("tools/call",args);saved.EnsureSuccessStatusCode();Assert.Contains("replayed",await saved.Content.ReadAsStringAsync());}
        Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
        Assert.Equal(stored,await f.Sql.QuerySingleAsync<Guid>("SELECT file_id FROM document_attachments"));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM agent_access_uploads"));
        var attachment=await f.Sql.ExecuteScalarAsync<Guid>("SELECT id FROM document_attachments");
        var download=await client.GetAsync("/mcp/attachments/"+attachment);
        download.EnsureSuccessStatusCode();
        Assert.Equal("%PDF-1.4 original",await download.Content.ReadAsStringAsync());
        var supplement="%PDF-1.4 signed supplement"u8.ToArray();
        var staged=await client.PostAsync("/mcp/files?name=supplement.pdf",new ByteArrayContent(supplement));
        staged.EnsureSuccessStatusCode();
        var pending=(await staged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fileId").GetGuid();
        var contract=await f.Sql.QuerySingleAsync<(Guid Id,long Version)>("SELECT id,version FROM contracts");
        var attach=new{name="attach_contract_file",arguments=new{requestId=Guid.NewGuid(),input=new{fileId=pending,id=contract.Id,version=contract.Version,category="其他",description="补充资料",containsPrices=true,contentChecked=true}}};
        for(var i=0;i<2;i++)
        {
            var response=await Rpc("tools/call",attach);
            response.EnsureSuccessStatusCode();
            Assert.Contains("replayed",await response.Content.ReadAsStringAsync());
        }
        var supplementId=await f.Sql.QuerySingleAsync<Guid>("SELECT id FROM document_attachments_read WHERE name='supplement.pdf'");
        var fileLookup=await Rpc("tools/call",new{name="read_document_attachment",arguments=new{id=supplementId}});
        Assert.Contains($"mcp/attachments/{supplementId}",await fileLookup.Content.ReadAsStringAsync());
        Assert.Equal(supplement,await client.GetByteArrayAsync("/mcp/attachments/"+supplementId));
        await f.Sql.ExecuteAsync("DELETE FROM role_grants WHERE permission='contract.attachment.read'");
        Assert.Equal(HttpStatusCode.NotFound,(await client.GetAsync("/mcp/attachments/"+supplementId)).StatusCode);
        await tokens.RevokeAsync(Assert.Single(await tokens.ListAsync()).Id);
        Assert.Equal(HttpStatusCode.Unauthorized,(await client.GetAsync("/mcp/attachments/"+attachment)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized,(await Rpc("tools/list",new{})).StatusCode);
    });
}
