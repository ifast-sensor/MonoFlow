using Dapper;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Npgsql;
using Xunit;
namespace MonoFlow.Tests;
public sealed class DocumentFlowRuntimeTests
{
    [Fact] public void Action_permissions_include_the_guards_enforced_at_execution()
    {
        Assert.Equal(new[]{"order.replace","order.amount.read"},DocumentFlowService.ActionPermissions("order","replace","cancelled"));
        Assert.Equal(new[]{"order.replace","order.amount.read","order.cancel"},DocumentFlowService.ActionPermissions("order","replace","confirmed"));
        Assert.Equal(new[]{"contract.terminate","contract.amount.read","contract.attachment.read"},DocumentFlowService.ActionPermissions("contract","terminate","signed"));
        Assert.Equal(new[]{"contract.sign","contract.amount.read","contract.attachment.read"},DocumentFlowService.ActionPermissions("contract","sign","approved"));
        Assert.Equal(new[]{"shipment.receive"},DocumentFlowService.ActionPermissions("shipment","receive","posted"));
    }
    [PostgreSqlFact] public Task Reviews_return_preview_and_confirmation_share_real_business_guards()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var flow=await f.Flows.GetDraftAsync("order");Review(flow,f.Role);await f.Flows.PublishAsync(flow,Guid.NewGuid());
        var order=await f.Order();var target=new DocumentFlowTarget("order",order.Id);var view=await f.Flows.GetForDocumentAsync(target);
        Assert.DoesNotContain(view.Actions,x=>x.Code=="confirm");await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid())));
        var submit=new DocumentActionCommand("order",order.Id,order.Version,Guid.NewGuid(),"submit","提交商务审核");
        var preview=await f.Actions.PreviewAsync(submit);Assert.Equal("草稿",preview.FromStage);Assert.Equal("商务审核",preview.ToStage);
        Assert.Equal("draft",(await f.Flows.GetForDocumentAsync(target)).Instance.Stage);Assert.Equal(order.Version,(await f.Sales.OrderAsync(order.Id)).Version);
        Assert.Empty(await f.Sql.QueryAsync<string>("SELECT action FROM document_flow_events WHERE instance_id=@id",new{id=view.Instance.Id}));
        var checkedSubmit=submit with{DefinitionId=preview.DefinitionId,FlowVersion=preview.FlowVersion};await f.Actions.ExecuteAsync(checkedSubmit);await f.Actions.ExecuteAsync(checkedSubmit);
        Assert.Equal("review",(await f.Flows.GetForDocumentAsync(target)).Instance.Stage);order=await f.Sales.OrderAsync(order.Id);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Sales.SaveOrderDraftAsync(new(){Id=order.Id,Version=order.Version,CustomerId=f.Customer,Lines=[new(){ProductId=f.Product,Quantity=1,UnitPrice=100}]},Guid.NewGuid()));
        await f.Actions.ExecuteAsync(new("order",order.Id,order.Version,Guid.NewGuid(),"return","资料需要修正"));order=await f.Sales.OrderAsync(order.Id);
        Assert.Equal("draft",(await f.Flows.GetForDocumentAsync(target)).Instance.Stage);Assert.Equal(2,(await f.Flows.GetForDocumentAsync(target)).Events.Count);
        Assert.False(Assert.Single(await f.Workspace.PreviewDeleteAsync("order",[new(order.Id,order.Version)])).Allowed);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Actions.ExecuteAsync(checkedSubmit with{Key=Guid.NewGuid(),Version=order.Version}));
        await f.Actions.ExecuteAsync(submit with{Key=Guid.NewGuid(),Version=order.Version});order=await f.Sales.OrderAsync(order.Id);
        await f.Actions.ExecuteAsync(new("order",order.Id,order.Version,Guid.NewGuid(),"confirm_draft"));Assert.Equal("confirmed",(await f.Sales.OrderAsync(order.Id)).Status);
    });
    [PostgreSqlFact] public Task Publishing_pins_existing_documents_and_draft_save_allows_incomplete_graphs()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var old=await f.Order();var oldView=await f.Flows.GetForDocumentAsync(new("order",old.Id));
        var draft=await f.Flows.GetDraftAsync("order");draft.Stages.Insert(1,new(){Key="review",Label="审核",Status="draft"});await f.Flows.SaveDraftAsync(draft,Guid.NewGuid());
        draft=await f.Flows.GetDraftAsync("order");await Assert.ThrowsAsync<RuleViolation>(()=>f.Flows.PublishAsync(draft,Guid.NewGuid()));
        draft.Stages.RemoveAll(s=>s.Key=="review");Review(draft,f.Role);await f.Flows.PublishAsync(draft,Guid.NewGuid());
        var current=await f.Order();var view=await f.Flows.GetForDocumentAsync(new("order",current.Id));Assert.NotEqual(oldView.Definition.Id,view.Definition.Id);
        Assert.Equal(oldView.Definition.Id,(await f.Flows.GetForDocumentAsync(new("order",old.Id))).Definition.Id);
        Assert.Contains((await f.Flows.GetAvailableActionsAsync(new("order",old.Id))),x=>x.Code=="confirm");Assert.DoesNotContain(view.Actions,x=>x.Code=="confirm");
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Flows.PublishAsync(draft,Guid.NewGuid()));
    });
    [PostgreSqlFact] public Task Role_and_scope_are_required_and_not_automatically_granted()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var draft=await f.Flows.GetDraftAsync("order");Review(draft,f.Role);await f.Flows.PublishAsync(draft,Guid.NewGuid());var order=await f.Order();
        var other=new RoleInfo{Name="业务办理",Grants=PermissionCatalog.All.Where(p=>p.Code!="document.flow.act").Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await f.Workspace.SaveRoleAsync(other);
        var user=new UserEdit{Login="other",Name="其他办理人",Password="long-test-password",Roles=[other.Id]};await f.Workspace.SaveUserAsync(user);
        var limited=new DocumentFlowService(new FixedUser(user.Id),f.Db);Assert.DoesNotContain(await limited.GetAvailableActionsAsync(new("order",order.Id)),x=>x.Code=="advance");
        await Assert.ThrowsAsync<RuleViolation>(()=>new DocumentActionService(new FixedUser(user.Id),f.Db).ExecuteAsync(new("order",order.Id,order.Version,Guid.NewGuid(),"submit","审核")));
        Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM role_grants WHERE role_id=@id AND permission='document.flow.act'",new{id=other.Id}));
    });
    [PostgreSqlFact] public Task Empty_drafts_can_be_deleted_but_roles_used_by_active_flows_are_preserved()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var order=await f.Order();await f.Workspace.DeleteAsync("order",[new(order.Id,order.Version)]);Assert.Equal(0,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_flow_instances WHERE document_id=@id",new{id=order.Id}));
        var role=new RoleInfo{Name="未分配审核角色",Grants=[new("document.flow.act",DataScope.All)]};await f.Workspace.SaveRoleAsync(role);var draft=await f.Flows.GetDraftAsync("order");Review(draft,role.Id);await f.Flows.PublishAsync(draft,Guid.NewGuid());
        role=(await f.Workspace.RolesAsync()).Single(r=>r.Id==role.Id);await Assert.ThrowsAsync<RuleViolation>(()=>f.Workspace.DeleteRoleAsync(role.Id,role.Version));
    });
    [PostgreSqlFact] public Task Contract_review_freezes_body_attachments_until_return()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var order=await f.Order();await f.Sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));
        var config=await f.Flows.GetDraftAsync("contract");config.Stages.Insert(1,new(){Key="review",Label="商务审核",Status="draft"});config.Transitions.Single(t=>t.Action=="approve").From="review";config.Transitions.Add(new(){Key="submit",From="draft",To="review",Label="提交审核",RoleId=f.Role});config.Transitions.Add(new(){Key="return",From="review",To="draft",Label="退回",RoleId=f.Role});await f.Flows.PublishAsync(config,Guid.NewGuid());
        var contracts=new ContractService(new FixedUser(f.User),f.Db);var input=new ContractDraft{OrderId=order.Id,Title="设备合同",Terms="合同条款",Payments=[new(){Label="合同款",Amount=100}]};await contracts.SaveAsync(input,Guid.NewGuid());var contract=await contracts.GetAsync(input.Id);var attachments=new AttachmentService(new FixedUser(f.User),f.Db);
        var body=await attachments.UploadAsync(new(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"合同正文","",true,true),"draft.pdf",new MemoryStream("%PDF-1.7 draft"u8.ToArray()));
        contract=await contracts.GetAsync(input.Id);await f.Actions.ExecuteAsync(new("contract",contract.Id,contract.Version,Guid.NewGuid(),"submit","提交"));contract=await contracts.GetAsync(input.Id);
        var beforeFlow=await f.Flows.GetForDocumentAsync(new("contract",contract.Id,contract.VersionId));
        var title=ContractService.Draft(contract);title.Title="审批中的业务标题纠错";await contracts.SaveAsync(title,Guid.NewGuid());contract=await contracts.GetAsync(contract.Id);
        Assert.Equal(title.Title,contract.Title);Assert.Equal("draft",contract.Status);
        Assert.Equal(beforeFlow.Instance.Stage,(await f.Flows.GetForDocumentAsync(new("contract",contract.Id,contract.VersionId))).Instance.Stage);
        var mixed=ContractService.Draft(contract);mixed.Title="不能夹带条款";mixed.Terms="新条款";await Assert.ThrowsAsync<RuleViolation>(()=>contracts.SaveAsync(mixed,Guid.NewGuid()));
        await Assert.ThrowsAsync<RuleViolation>(()=>attachments.ReplaceWithFileAsync(new(body,contract.Version,Guid.NewGuid(),"替换正文"),"new.pdf",new MemoryStream("%PDF-1.7 new"u8.ToArray())));
        var command=new AttachmentUpload(new("contract",contract.Id,contract.VersionId),contract.Version,Guid.NewGuid(),"合同正文","",true,true);await Assert.ThrowsAsync<RuleViolation>(()=>attachments.UploadAsync(command,"body.pdf",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 body"))));
        await f.Actions.ExecuteAsync(new("contract",contract.Id,contract.Version,Guid.NewGuid(),"return","退回修改正文"));contract=await contracts.GetAsync(input.Id);await attachments.UploadAsync(command with{Version=contract.Version,Key=Guid.NewGuid()},"body.pdf",new MemoryStream(System.Text.Encoding.UTF8.GetBytes("%PDF-1.7 body")));Assert.Equal(2,(await attachments.ListAsync(command.Target)).Count);
    });
    [PostgreSqlFact] public Task Review_tasks_follow_roles_and_live_permissions_and_protect_commercial_notes()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);
        var reviewerRole=new RoleInfo{Name="部门审批",Grants=[new("order.view",DataScope.All),new("order.amount.read",DataScope.All),new("order.confirm",DataScope.All)]};await f.Workspace.SaveRoleAsync(reviewerRole);
        var reviewer=new UserEdit{Login="reviewer",Name="审批人",Password="long-test-password",Roles=[reviewerRole.Id]};await f.Workspace.SaveUserAsync(reviewer);
        var readerRole=new RoleInfo{Name="只看阶段",Grants=[new("order.view",DataScope.All)]};await f.Workspace.SaveRoleAsync(readerRole);
        var reader=new UserEdit{Login="reader",Name="查看人",Password="long-test-password",Roles=[readerRole.Id]};await f.Workspace.SaveUserAsync(reader);
        var config=await f.Flows.GetDraftAsync("order");Review(config,f.Role);config.Transitions.Single(t=>t.Action=="confirm").RoleId=reviewerRole.Id;await f.Flows.PublishAsync(config,Guid.NewGuid());
        var order=await f.Order();var command=new DocumentActionCommand("order",order.Id,order.Version,Guid.NewGuid(),"submit","商务底价 90 元，折扣 10%");
        var before=await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_outbox");await f.Actions.PreviewAsync(command);Assert.Equal(before,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_outbox"));
        await f.Actions.ExecuteAsync(command);await f.Actions.ExecuteAsync(command);Assert.Equal(1,await f.Sql.ExecuteScalarAsync<int>("SELECT count(*) FROM business_outbox WHERE event_type='order.flow.changed'"));
        var processor=new BusinessEventProcessor(f.Db);for(var i=0;i<100&&await processor.ProcessOneAsync();i++){}
        var inbox=new BusinessInboxService(new FixedUser(reviewer.Id),f.Db);var entry=Assert.Single((await inbox.PageAsync(new(){Search="商务审核"},true)).Items);Assert.Equal(order.Id,entry.ResourceId);Assert.Contains("确认销售订单",entry.Title);
        Assert.DoesNotContain((await new BusinessInboxService(new FixedUser(reader.Id),f.Db).PageAsync(new(),true)).Items,e=>e.ResourceId==order.Id);
        Assert.Equal(command.Note,Assert.Single((await f.Flows.GetForDocumentAsync(new("order",order.Id))).Events).Note);
        var hidden=await new DocumentFlowService(new FixedUser(reader.Id),f.Db).GetForDocumentAsync(new("order",order.Id));Assert.Equal("review",hidden.Instance.Stage);Assert.Equal("",Assert.Single(hidden.Events).Note);
        reviewerRole=(await f.Workspace.RolesAsync()).Single(r=>r.Id==reviewerRole.Id);reviewerRole.Grants.RemoveAll(g=>g.Permission=="order.confirm");await f.Workspace.SaveRoleAsync(reviewerRole);
        // Revocation hides the cached task immediately, before the outbox worker runs.
        Assert.Equal(0,(await inbox.PageAsync(new(),true)).Total);for(var i=0;i<100&&await processor.ProcessOneAsync();i++){}
        Assert.Equal("cancelled",await f.Sql.ExecuteScalarAsync<string>("SELECT status FROM automatic_work_items WHERE id=@id",new{id=entry.Id}));
    });
    [PostgreSqlFact] public Task Exception_actions_select_the_configured_branch_and_reject_stale_flow_versions()=>DbUpMigrationTests.InDatabase(async cs=>
    {
        await using var f=await Setup(cs);var config=await f.Flows.GetDraftAsync("order");config.Transitions.Add(new(){Key="cancel_other",From="draft",To="cancelled",Action="cancel",Label="客户取消"});await f.Flows.PublishAsync(config,Guid.NewGuid());
        var order=await f.Order();var view=await f.Flows.GetForDocumentAsync(new("order",order.Id));Assert.Equal(2,view.Actions.Count(a=>a.Code=="cancel"));
        var action=view.Actions.Single(a=>a.Key=="cancel_other");var command=new DocumentActionCommand("order",order.Id,order.Version,Guid.NewGuid(),action.Key,"客户确认取消"){DefinitionId=action.DefinitionId,FlowVersion=action.FlowVersion};
        var preview=await f.Actions.PreviewAsync(command);Assert.Equal("客户取消",preview.ActionLabel);Assert.Equal("draft",(await f.Sales.OrderAsync(order.Id)).Status);
        await Assert.ThrowsAsync<RuleViolation>(()=>f.Actions.ExecuteAsync(command with{FlowVersion=action.FlowVersion+1}));await f.Actions.ExecuteAsync(command);Assert.Equal("cancelled",(await f.Sales.OrderAsync(order.Id)).Status);
    });
    static void Review(DocumentFlowDefinition d,Guid role)
    {
        d.Stages.Insert(1,new(){Key="review",Label="商务审核",Status="draft"});d.Transitions.Single(t=>t.Action=="confirm").From="review";
        d.Transitions.Add(new(){Key="submit",From="draft",To="review",Label="提交审核",RoleId=role});d.Transitions.Add(new(){Key="return",From="review",To="draft",Label="退回修改",RoleId=role});
    }
    static async Task<Fixture> Setup(string cs,bool migrate=true)
    {
        var db=new Database(cs);if(migrate)await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");var sql=new NpgsqlConnection(cs);var user=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");var ws=new WorkspaceService(new FixedUser(user),db);
        var role=new RoleInfo{Name="审核办理",Grants=PermissionCatalog.All.Where(p=>migrate||p.Code!="document.flow.act").Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(role);var u=Assert.Single(await ws.UsersAsync());await ws.SaveUserAsync(new(){Id=u.Id,Version=u.Version,Login=u.Login,Name=u.Name,Roles=u.Roles.Append(role.Id).ToArray()});
        var category=new Category{Name="设备"};await ws.SaveCategoryAsync(category);var customer=new Customer{Code="C",Name="客户"};await ws.SaveCustomerAsync(customer);var product=new Product{Code="P",Name="设备",CategoryId=category.Id};await ws.SaveProductAsync(product);await ws.SetDefaultSkuPricesAsync(product.Id,1,[new(){Minimum=1,UnitPrice=100}]);return new(db,sql,user,role.Id,ws,customer.Id,product.Id);
    }
    sealed record Fixture(Database Db,NpgsqlConnection Sql,Guid User,Guid Role,WorkspaceService Workspace,Guid Customer,Guid Product):IAsyncDisposable
    {
        public SalesService Sales=>new(new FixedUser(User),Db);public DocumentFlowService Flows=>new(new FixedUser(User),Db);public DocumentActionService Actions=>new(new FixedUser(User),Db);
        public async Task<SalesDocument> Order(){var draft=new OrderDraft{CustomerId=Customer,Lines=[new(){ProductId=Product,Quantity=1,UnitPrice=100}]};await Sales.SaveOrderDraftAsync(draft,Guid.NewGuid());return await Sales.OrderAsync(draft.Id);}
        public async ValueTask DisposeAsync(){await Sql.DisposeAsync();await Db.DisposeAsync();}
    }
}
