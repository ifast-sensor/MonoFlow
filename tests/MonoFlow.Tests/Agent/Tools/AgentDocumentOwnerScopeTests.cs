using System.Text.Json;
using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed partial class AgentConversationTests
{
    [PostgreSqlFact]
    public Task Group_order_previews_use_the_selected_owner_and_check_the_actual_confirmer()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var grants=PermissionCatalog.All.Where(p=>p.Code!="order.write")
            .Select(p=>new Grant(p.Code,p.Code is "order.view" or "order.amount.read"?DataScope.Owner:DataScope.All)).ToList();
        var reader=await GroupUser(f,"order-reader",grants);
        await reader.Agent.SetPreferenceAsync("direct");
        var other=await GroupUser(f,"other-owner",[]);
        foreach(var (batch,allowed) in new[]{(false,true),(true,true),(false,false),(true,false)})
        {
            var owner=allowed?reader:other;
            var draft=new{ownerId=owner.Id,customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,
                lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=100,discountPercent=0,taxRate=13}}};
            var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),
                ("search_people",new{search=allowed?"order-reader":"other-owner"}),
                batch?("prepare_operations",new{steps=new[]{new{key="order",tool="prepare_order",arguments=draft}}}):("prepare_order",draft));
            var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
            var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"订单核对",[reader.Id]));
            await agent.SendAsync(group,Guid.NewGuid(),"核对订单",executorUserId:f.User);
            var cards=(await reader.Agent.GetAsync(group)).Proposals;
            if(!allowed)
            {
                Assert.Empty(cards);
                Assert.Empty((await agent.GetAsync(group)).Proposals);
                continue;
            }
            var card=Assert.Single(cards);
            await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,card.Id,card.Hash));
            await agent.ConfirmAsync(group,card.Id,card.Hash);
            Assert.Equal("confirmed",Assert.Single((await reader.Agent.GetAsync(group)).Proposals).State);
        }
        var orders=(await f.Sql.QueryAsync<(Guid Owner,Guid Creator)>("SELECT owner_id,created_by FROM orders")).ToList();
        Assert.Equal(2,orders.Count);
        Assert.All(orders,o=>Assert.Equal((reader.Id,f.User),o));
    });

    [PostgreSqlFact]
    public Task Group_order_and_contract_batch_checks_each_documents_owner()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var grants=PermissionCatalog.All.Where(p=>p.Code!="contract.write")
            .Select(p=>new Grant(p.Code,p.Code is "contract.view" or "contract.amount.read"?DataScope.Owner:DataScope.All)).ToList();
        var reader=await GroupUser(f,"contract-reader",grants);
        await reader.Agent.SetPreferenceAsync("direct");
        var order=new{customerCode="AGENT-C",date=BusinessDate.Today,terms="",discountReason="",negotiatedGross=(decimal?)null,
            lines=new[]{new{productCode="AGENT-P",quantity=1,unitPrice=100,discountPercent=0,taxRate=13}}};
        var contract=new{ownerId=reader.Id,orderId=new Dictionary<string,string>{{"$ref","order.id"}},date=BusinessDate.Today,
            title="销售合同",externalNumber="",effectiveFrom=(DateOnly?)null,effectiveTo=(DateOnly?)null,terms="",payments=Array.Empty<object>()};
        var steps=new[]{new{key="order",tool="prepare_order",arguments=(object)order},new{key="contract",tool="prepare_contract",arguments=(object)contract}};
        var brain=new OperationSequenceBrain(("search_customers",new{search="AGENT-C"}),("search_products",new{search="AGENT-P"}),
            ("search_people",new{search="contract-reader"}),("prepare_operations",new{steps}));
        var agent=new AgentService(new FixedUser(f.User),f.Db,new ProposalRequestModel(brain));
        var group=await agent.CreateGroupAsync(new(Guid.NewGuid(),"订单与合同",[reader.Id]));
        await agent.SendAsync(group,Guid.NewGuid(),"准备订单与合同",executorUserId:f.User);
        var view=await reader.Agent.GetAsync(group);
        Assert.True(view.Proposals.Count==1,brain.Feedback+" "+view.Turns.Last().Error);
        var card=view.Proposals.Single();
        Assert.Equal("batch",card.Operation);
        var denied=await Assert.ThrowsAsync<RuleViolation>(()=>reader.Agent.ConfirmAsync(group,card.Id,card.Hash));
        Assert.Equal("access_denied",denied.Code);
        await agent.ConfirmAsync(group,card.Id,card.Hash);
        Assert.Equal((f.User,reader.Id,f.User),await f.Sql.QuerySingleAsync<(Guid,Guid,Guid)>(
            "SELECT o.owner_id,c.owner_id,c.created_by FROM contracts c JOIN orders o ON o.id=c.order_id"));
    });

    [PostgreSqlFact]
    public Task Mcp_archive_requires_an_explicit_date_and_internal_owner_before_consuming_the_file()=>DbUpMigrationTests.InAgentDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var customerUser=await GroupUser(f,"customer-account",[]);
        await f.Sql.ExecuteAsync("UPDATE users SET customer_id=@Customer WHERE id=@Id",new{f.Customer,customerUser.Id});
        var secret=await new PersonalApiTokens(new FixedUser(f.User),f.Db).CreateAsync("archive-test");
        var identity=await f.Db.RunBusinessAsync(db=>db.FindPersonalTokenAsync(PersonalApiTokens.Digest(secret)));
        var mcp=new AgentAccessBusiness(new(identity!),f.Db);
        var schema=(await mcp.ListAsync()).Single(t=>t.Name=="archive_contract").Schema;
        var contractSchema=schema.GetProperty("properties").GetProperty("input").GetProperty("properties").GetProperty("contract");
        Assert.Contains(contractSchema.GetProperty("required").EnumerateArray(),field=>field.GetString()=="date");
        var fileId=await mcp.StageAsync(await AttachmentService.ReadUploadAsync("签署原件.pdf",ArchivePdf(),null));
        var requestId=Guid.NewGuid();
        Task<object> Archive(object contract)=>mcp.CallAsync("archive_contract",JsonSerializer.SerializeToElement(new{requestId,input=new{contract,fileId}}));
        var date=BusinessDate.Today.AddDays(-1);
        await Assert.ThrowsAsync<JsonException>(()=>Archive(new{customerId=f.Customer,title="缺日期"}));
        await Assert.ThrowsAsync<JsonException>(()=>Archive(new{customerId=f.Customer,title="空日期",date=(DateOnly?)null}));
        var error=await Assert.ThrowsAsync<RuleViolation>(()=>Archive(new{customerId=f.Customer,title="外部账号",date,ownerId=customerUser.Id}));
        Assert.Contains("负责人",error.Message);
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts"));
        var id=Guid.NewGuid();
        await Archive(new{id,customerId=f.Customer,title="历史合同",date});
        var saved=await new ContractService(new FixedUser(f.User),f.Db).GetAsync(id);
        Assert.Equal(date,saved.Date);
        Assert.Equal(f.User,saved.OwnerId);
    });
}
