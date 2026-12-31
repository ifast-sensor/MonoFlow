using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;
namespace MonoFlow.Tests;

public sealed class GlobalInboxTests
{
    [PostgreSqlFact]
    public Task Assigned_tasks_share_counts_search_and_history_and_disappear_on_revocation()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var role=new RoleInfo{Name="待办执行人",Grants=[new("order.view",DataScope.Business),new("order.amount.read",DataScope.Business),new("workitem.complete",DataScope.Business)]};
        await f.Workspace.SaveRoleAsync(role);
        var user=new UserEdit{Login="assignee",Name="执行人",Password="test-password-123",Roles=[role.Id]};await f.Workspace.SaveUserAsync(user);
        var draft=new OrderDraft{CustomerId=f.Customer.Id,Lines=[new(){ProductId=f.Product.Id,UnitPrice=100}]};await f.Sales.SaveDirectOrderAsync(draft,Guid.NewGuid());
        var target=new BusinessTarget("order",draft.Id);var collaboration=new CollaborationService(f.User,f.Db);
        async Task Share(Guid[] members){var info=await collaboration.GetAsync(target);await collaboration.ShareAsync(new(target,info.Document.Version,Guid.NewGuid(),info.Document.Access.OwnerId,members,"测试分享"));}
        await Share([user.Id]);var info=await collaboration.GetAsync(target);
        var id=await collaboration.CreateAsync(new(target,info.Document.Version,Guid.NewGuid(),user.Id,"核对付款节点",BusinessDate.Today.AddDays(-1)));
        var inbox=new BusinessInboxService(new FixedUser(user.Id),f.Db);
        var preview=await inbox.PreviewAsync();Assert.Equal(1,preview.Tasks.Total);
        var entry=Assert.Single(preview.Tasks.Items);Assert.Equal(id,entry.Id);Assert.Equal("workitem",entry.Source);Assert.Equal("核对付款节点",entry.Title);Assert.EndsWith("?section=activity",entry.Url);
        Assert.Equal(preview.Tasks.Total,(await inbox.PageAsync(new(){PageSize=1},true)).Total);
        Assert.Equal(1,(await inbox.PageAsync(new(){Search="付款"},true)).Total);Assert.Equal(0,(await inbox.PageAsync(new(){Search="无关"},true)).Total);
        await Share([]);Assert.Equal(0,(await inbox.PreviewAsync()).Tasks.Total);Assert.Equal(0,(await inbox.PageAsync(new(),true,true)).Total);
        await Share([user.Id]);var task=Assert.Single((await new CollaborationService(new FixedUser(user.Id),f.Db).TasksAsync(new())).Items);
        await new CollaborationService(new FixedUser(user.Id),f.Db).ActAsync(new(task.Id,task.Version,Guid.NewGuid(),"complete","已核对"));
        Assert.Equal(0,(await inbox.PreviewAsync()).Tasks.Total);Assert.Equal("completed",Assert.Single((await inbox.PageAsync(new(),true,true)).Items).Status);
    });

    [PostgreSqlFact]
    public Task Notifications_page_all_sources_mark_only_the_recipient_and_do_not_complete_tasks()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await RemainingRolloutTests.Fixture.Create(cs);
        var quote=f.Quote();await f.Sales.SaveQuoteAsync(quote,Guid.NewGuid());var document=await f.Sales.QuoteAsync(quote.Id);await f.Sales.ActAsync(new(document.Id,document.Version,Guid.NewGuid()),"issue");
        var processor=new BusinessEventProcessor(f.Db);for(var i=0;i<20&&await processor.ProcessOneAsync();i++){}
        var actor=await f.Workspace.MeAsync();var conversation=Guid.NewGuid();
        await f.Db.RunBusinessAsync(async db=>{await db.CreateConversationGroupAsync(actor,conversation,"测试群聊");return true;});
        await f.Sql.ExecuteAsync("INSERT INTO conversation_notices(id,company_id,user_id,conversation_id,kind) SELECT gen_random_uuid(),@CompanyId,@Id,@conversation,'direct' FROM generate_series(1,65)",new{actor.CompanyId,actor.Id,conversation});
        var target=new BusinessTarget("quotation",quote.Id);var collab=new CollaborationService(f.User,f.Db);var info=await collab.GetAsync(target);
        await collab.CreateAsync(new(target,info.Document.Version,Guid.NewGuid(),actor.Id,"通知已读不完成待办",null));
        var inbox=new BusinessInboxService(f.User,f.Db);var preview=await inbox.PreviewAsync();Assert.Equal(66,preview.Notifications.Total);Assert.Equal(6,preview.Notifications.Items.Count);
        Assert.Equal(66,(await inbox.PageAsync(new(){PageSize=100})).Items.Count);Assert.Equal(65,(await inbox.PageAsync(new(){Search="测试群聊"})).Total);
        var notice=Assert.Single((await inbox.PageAsync(new(){Search="测试群聊",PageSize=1})).Items);Assert.Equal("conversation",notice.Source);Assert.Equal("/xiaoyi/"+conversation,notice.Url);
        var outsider=new UserEdit{Login="other",Name="其他人",Password="test-password-123",Roles=[]};await f.Workspace.SaveUserAsync(outsider);
        var otherInbox=new BusinessInboxService(new FixedUser(outsider.Id),f.Db);Assert.Equal(0,(await otherInbox.PreviewAsync()).Notifications.Total);
        await Assert.ThrowsAsync<RuleViolation>(()=>otherInbox.MarkReadAsync(notice.Id,notice.Source));
        var changed=0;inbox.Changed+=()=>changed++;await inbox.MarkReadAsync(notice.Id,notice.Source);Assert.Equal(1,changed);
        var after=await inbox.PreviewAsync();Assert.Equal(65,after.Notifications.Total);Assert.Equal(2,after.Tasks.Total);
        Assert.Equal(66,(await inbox.PageAsync(new(){PageSize=100},history:true)).Total);
        await Assert.ThrowsAsync<RuleViolation>(()=>inbox.MarkReadAsync(notice.Id,"workitem"));
        var unread=(await inbox.PageAsync(new(){PageSize=100})).Items;
        var business=Assert.Single(unread,n=>n.Source=="business");var group=unread.First(n=>n.Source=="conversation");
        InboxSelection[] selected=[new(business.Id,business.Source),new(group.Id,group.Source)];
        await inbox.MarkReadManyAsync(selected);Assert.Equal(63,(await inbox.PreviewAsync()).Notifications.Total);
        await inbox.DeleteManyAsync(selected);Assert.Equal(64,(await inbox.PageAsync(new(){PageSize=100},history:true)).Total);
        Assert.Equal(2,await f.Sql.ExecuteScalarAsync<int>("SELECT (SELECT count(*) FROM business_notifications WHERE dismissed_at IS NOT NULL)+(SELECT count(*) FROM conversation_notices WHERE dismissed_at IS NOT NULL)"));
        Assert.Equal("issued",(await f.Sales.QuoteAsync(quote.Id)).Status);Assert.Equal(2,(await inbox.PreviewAsync()).Tasks.Total);Assert.Single((await inbox.PreviewAsync()).Tasks.Items,e=>e.Source=="workitem");Assert.Single((await inbox.PreviewAsync()).Tasks.Items,e=>e.Code.StartsWith("flow/"));
        var owned=(await inbox.PageAsync(new(){PageSize=1})).Items.Single();var foreignNotice=Guid.NewGuid();
        await f.Sql.ExecuteAsync("INSERT INTO conversation_notices(id,company_id,user_id,conversation_id,kind) VALUES(@foreignNotice,@CompanyId,@user,@conversation,'direct')",new{foreignNotice,actor.CompanyId,user=outsider.Id,conversation});
        InboxSelection[] mixed=[new(owned.Id,owned.Source),new(foreignNotice,"conversation")];
        await Assert.ThrowsAsync<RuleViolation>(()=>inbox.MarkReadManyAsync(mixed));
        await Assert.ThrowsAsync<RuleViolation>(()=>inbox.DeleteManyAsync(mixed));
        Assert.True(await f.Sql.ExecuteScalarAsync<bool>("SELECT read_at IS NULL AND dismissed_at IS NULL FROM conversation_notices WHERE id=@Id",owned));
        await Assert.ThrowsAsync<RuleViolation>(()=>inbox.DeleteManyAsync([]));
    });
}
