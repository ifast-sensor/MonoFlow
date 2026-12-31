using System.Text.Json;
using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class BulkDeleteTests
{
    private sealed class User(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync()=>Task.FromResult(id); }
    [Fact] public void Batch_boundaries_and_delivery_scope_are_explicit()
    {
        Assert.Throws<RuleViolation>(()=>DeleteKinds.Validate("user",[new(Guid.NewGuid(),1)]));
        Assert.Throws<RuleViolation>(()=>DeleteKinds.Validate("customer",[]));
        var item=new DeleteItem(Guid.NewGuid(),1);
        Assert.Throws<RuleViolation>(()=>DeleteKinds.Validate("customer",[item,item]));
        Assert.Throws<RuleViolation>(()=>DeleteKinds.Validate("customer",Enumerable.Range(0,101).Select(_=>new DeleteItem(Guid.NewGuid(),1)).ToArray()));
        PermissionCatalog.Validate([new("shipment.delete",DataScope.Delivery)]);
        PermissionCatalog.Validate([new("shipment.delete",DataScope.Owner)]);
        var specialOnly=new Actor(Guid.NewGuid(),Guid.NewGuid(),"special",true,[new(DeleteKinds.SpecialDeletePermission,DataScope.All)]);
        Assert.True(DeleteKinds.SupportsSpecialDelete("contract"));
        Assert.False(DeleteKinds.SupportsSpecialDelete("customer"));
        Assert.True(DeleteKinds.CanRemove(specialOnly,"contract",true));
        Assert.False(DeleteKinds.CanRemove(specialOnly,"contract"));
        Assert.False(DeleteKinds.CanRemove(specialOnly,"customer",true));
    }
    // The review-and-confirm flow is shared, but knowledge documents are removed by their owner under
    // knowledge.remove; a mapping mistake here would silently hide or expose the toolbar for one of the lists.
    [Fact] public void Knowledge_shares_the_batch_flow_under_its_own_remove_permission()
    {
        Assert.Equal("knowledge.remove", DeleteKinds.RemovePermission("knowledge"));
        foreach (var kind in new[] { "customer", "product", "quotation", "order", "contract", "shipment", "loan" })
            Assert.Equal(kind + ".delete", DeleteKinds.RemovePermission(kind));
        DeleteKinds.Validate("knowledge", [new DeleteItem(Guid.NewGuid(), 1)]);
        Assert.Contains("knowledge", DeleteKinds.All);
    }
    [PostgreSqlFact] public async Task Batch_deletion_enforces_scopes_state_versions_references_atomicity_and_audit()
    {
        var name="monoflow_test_"+Guid.NewGuid().ToString("N");
        await using var admin=new NpgsqlConnection(Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN"));await admin.OpenAsync();await admin.ExecuteAsync($"CREATE DATABASE {name}");
        var cs=new NpgsqlConnectionStringBuilder(admin.ConnectionString){Database=name,Pooling=false}.ConnectionString;
        bool passed=false;
        try
        {
            await using var db=new Database(cs);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-test-password");
            await using var sql=new NpgsqlConnection(cs);await sql.OpenAsync();var id=await sql.ExecuteScalarAsync<Guid>("SELECT id FROM users WHERE login='admin'");
            var user=new User(id);var ws=new WorkspaceService(user,db);var sales=new SalesService(user,db);var contracts=new ContractService(user,db);var ship=new ShipmentService(user,db);
            foreach(var code in PermissionCatalog.All.Select(p=>p.Code).Where(c=>c.EndsWith(".delete"))) await DocumentPrintTests.Strip(ws,code); // 预置业务角色含删除，批量删除的授权门要靠显式收回。
            Assert.DoesNotContain((await ws.MeAsync()).Grants,g=>g.Permission.EndsWith(".delete"));
            var adminRecord=Assert.Single(await ws.UsersAsync());var full=new RoleInfo{Name="明确授权测试",Grants=PermissionCatalog.All.Where(p=>p.Code!=DeleteKinds.SpecialDeletePermission).Select(p=>new Grant(p.Code,DataScope.All)).ToList()};await ws.SaveRoleAsync(full);
            await ws.SaveUserAsync(new(){Id=id,Login="admin",Name="管理员",Version=adminRecord.Version,Roles=adminRecord.Roles.Append(full.Id).ToArray()});
            async Task<Customer> Customer(string code){var c=new Customer{Code=code,Name="测试客户 "+code,Contacts=[new(){Name="联系人"}],Addresses=[new(){Label="工厂",Line="上海路一号",Recipient="王工",DefaultShipping=true}]};await ws.SaveCustomerAsync(c);return await ws.CustomerAsync(c.Id);}
            var customer=await Customer("BUSINESS");var category=new Category{Name="测试型号"};await ws.SaveCategoryAsync(category);
            async Task<Product> Product(string code){var p=new Product{Code=code,Name="测试型号 "+code,CategoryId=category.Id};await ws.SaveProductAsync(p);await ws.SetDefaultSkuPricesAsync(p.Id,1,[new(){UnitPrice=100}]);return await ws.ProductAsync(p.Id);}
            var product=await Product("BUSINESS");
            async Task<SalesDocument> Quote(){var q=new QuoteDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=1,UnitPrice=100}]};await sales.SaveQuoteAsync(q,Guid.NewGuid());return await sales.QuoteAsync(q.Id);}
            async Task<SalesDocument> Order(){var o=new OrderDraft{CustomerId=customer.Id,Lines=[new(){ProductId=product.Id,Quantity=10,UnitPrice=100,DeliveryDate=BusinessDate.Today.AddDays(7)}]};await sales.SaveDirectOrderAsync(o,Guid.NewGuid());return await sales.OrderAsync(o.Id);}
            async Task Delete(string kind,Guid target,long version){Assert.True(Assert.Single(await ws.PreviewDeleteAsync(kind,[new(target,version)])).Allowed);Assert.Equal(1,await ws.DeleteAsync(kind,[new(target,version)]));}
            var disposable=await Customer("DELETE-ONE");await Delete("customer",disposable.Id,disposable.Version);await Assert.ThrowsAsync<RuleViolation>(()=>ws.CustomerAsync(disposable.Id));
            var unused=await Product("DELETE-ONE");await Delete("product",unused.Id,unused.Version);Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM sku_price_versions WHERE product_id=@Id",unused));
            var q=await Quote();var allocated=q.Number;await Delete("quotation",q.Id,q.Version);Assert.Equal(allocated,await sql.ExecuteScalarAsync<string>("SELECT number FROM document_number_allocations WHERE document_id=@Id",q));await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("quotation",[new(q.Id,q.Version)]));
            var draft=await Order();await Delete("order",draft.Id,draft.Version);
            var order=await Order();await sales.ConfirmAsync(new(order.Id,order.Version,Guid.NewGuid()));order=await sales.OrderAsync(order.Id);
            var ct=new ContractDraft{OrderId=order.Id,Title="测试合同",Payments=[new(){Label="全款",Amount=1000}]};await contracts.SaveAsync(ct,Guid.NewGuid());var contract=await contracts.GetAsync(ct.Id);await Delete("contract",contract.Id,contract.Version);
            var sd=new ShipmentDraft{OrderId=order.Id,Recipient=order.Recipient,Address=order.ShippingAddress,Phone=order.Phone,Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1}]};await ship.SaveAsync(sd,Guid.NewGuid());var shipment=await ship.GetAsync(sd.Id);await Delete("shipment",shipment.Id,shipment.Version);
            // Issued quotes and confirmed orders remain protected; referenced master data is deactivated.
            var issued=await Quote();await sales.ActAsync(new(issued.Id,issued.Version,Guid.NewGuid()),"issue");issued=await sales.QuoteAsync(issued.Id);
            Assert.False(Assert.Single(await ws.PreviewDeleteAsync("quotation",[new(issued.Id,issued.Version)])).Allowed);
            var blockedOrder=Assert.Single(await ws.PreviewDeleteAsync("order",[new(order.Id,order.Version)]));Assert.False(blockedOrder.Allowed);Assert.Equal(order.Number,blockedOrder.Label);Assert.Equal("已确认订单不能直接删除；请先取消订单，再重新准备删除。",blockedOrder.Reason);
            Assert.Equal("deactivate",Assert.Single(await ws.PreviewDeleteAsync("customer",[new(customer.Id,customer.Version)])).Action);
            product=await ws.ProductAsync(product.Id);Assert.Equal("deactivate",Assert.Single(await ws.PreviewDeleteAsync("product",[new(product.Id,product.Version)])).Action);
            var ok=await Quote();await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("quotation",[new(ok.Id,ok.Version),new(issued.Id,issued.Version)]));Assert.NotNull(await sales.QuoteAsync(ok.Id));
            // Recheck the actual state after preview; stale confirmations cannot delete newer data.
            Assert.True(Assert.Single(await ws.PreviewDeleteAsync("quotation",[new(ok.Id,ok.Version)])).Allowed);
            await sales.ActAsync(new(ok.Id,ok.Version,Guid.NewGuid()),"issue");await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("quotation",[new(ok.Id,ok.Version)]));
            var versioned=await Customer("VERSIONED");var old=versioned.Version;versioned.Name="更新后";await ws.SaveCustomerAsync(versioned);await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("customer",[new(versioned.Id,old)]));
            // Readable records retain their label and explain delete-scope denial; unreadable records reveal no label.
            var limitedRole=new RoleInfo{Name="仅删除本人",Grants=[new("customer.view",DataScope.All),new("customer.write",DataScope.Owner),new("customer.delete",DataScope.Owner)]};await ws.SaveRoleAsync(limitedRole);
            var person=new UserEdit{Login="limited",Name="受限用户",Password="long-test-password",Roles=[limitedRole.Id]};await ws.SaveUserAsync(person);var limited=new WorkspaceService(new User(person.Id),db);
            var denied=Assert.Single(await limited.PreviewDeleteAsync("customer",[new(customer.Id,customer.Version)]));Assert.False(denied.Allowed);Assert.Equal(customer.Code+" · "+customer.Name,denied.Label);Assert.Equal("你可以查看此记录，但没有删除权限。",denied.Reason);
            limitedRole=(await ws.RolesAsync()).Single(r=>r.Id==limitedRole.Id);limitedRole.Grants.RemoveAll(g=>g.Permission=="customer.view");limitedRole.Grants.Add(new("customer.view",DataScope.Owner));await ws.SaveRoleAsync(limitedRole);
            var hidden=Assert.Single(await limited.PreviewDeleteAsync("customer",[new(customer.Id,customer.Version)]));Assert.Equal("记录不可访问",hidden.Label);Assert.Equal("记录不存在或已无查看权限，请刷新列表。",hidden.Reason);
            limitedRole=(await ws.RolesAsync()).Single(r=>r.Id==limitedRole.Id);limitedRole.Grants.RemoveAll(g=>g.Permission=="customer.view");limitedRole.Grants.Add(new("customer.view",DataScope.All));await ws.SaveRoleAsync(limitedRole);
            var own=new Customer{Code="OWN",Name="本人客户"};await limited.SaveCustomerAsync(own);own=await limited.CustomerAsync(own.Id);
            await Assert.ThrowsAsync<RuleViolation>(()=>limited.DeleteAsync("customer",[new(own.Id,own.Version),new(customer.Id,customer.Version)]));Assert.NotNull(await limited.CustomerAsync(own.Id));
            // Revoked permissions are effective on confirmation, even when preview previously succeeded.
            Assert.True(Assert.Single(await limited.PreviewDeleteAsync("customer",[new(own.Id,own.Version)])).Allowed);limitedRole=(await ws.RolesAsync()).Single(r=>r.Id==limitedRole.Id);limitedRole.Grants.RemoveAll(g=>g.Permission=="customer.delete");await ws.SaveRoleAsync(limitedRole);await Assert.ThrowsAsync<RuleViolation>(()=>limited.DeleteAsync("customer",[new(own.Id,own.Version)]));
            var otherCompany=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO companies VALUES(@otherCompany,'其他公司')",new{otherCompany});var other=Guid.NewGuid();var otherUser=Guid.NewGuid();await sql.ExecuteAsync("INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@otherUser,@otherCompany,'foreign-user','其他用户','not-a-login-hash')",new{otherUser,otherCompany});await sql.ExecuteAsync("INSERT INTO customers(id,company_id,owner_id,code,name,created_by,updated_by) VALUES(@other,@otherCompany,@otherUser,'FOREIGN','不应泄漏',@id,@id)",new{other,otherCompany,otherUser,id});
            Assert.Equal("记录不可访问",Assert.Single(await ws.PreviewDeleteAsync("customer",[new(other,1)])).Label);
            // Owned draft attachments are cleaned; retained metadata still authorizes historical reads.
            var attached=await Quote();var files=new AttachmentService(user,db);await files.UploadAsync(new(new("quotation",attached.Id),attached.Version,Guid.NewGuid(),"其他","测试",true,true),"test.pdf",new MemoryStream(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7\ntest\n%%EOF")));attached=await sales.QuoteAsync(attached.Id);await Delete("quotation",attached.Id,attached.Version);
            Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE quotation_id=@Id",attached));
            Assert.Equal(7,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM audit_log WHERE action LIKE '%.delete'"));
            Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM quotations WHERE id=@Id",q));
            // A publication and deletion racing for the same draft cannot both commit.
            var raced=await Quote();
            var outcomes=await Task.WhenAll(new Func<Task>[] {async()=>{await ws.DeleteAsync("quotation",[new(raced.Id,raced.Version)]);},async()=>{await sales.ActAsync(new(raced.Id,raced.Version,Guid.NewGuid()),"issue");}}.Select(async action=>{try{await action();return true;}catch(RuleViolation){return false;}}));
            Assert.Single(outcomes,x=>x);
            // A normal draft keeps the ordinary flow even when the operator also holds the special permission.
            full=(await ws.RolesAsync()).Single(r=>r.Id==full.Id);full.Grants.Add(new(DeleteKinds.SpecialDeletePermission,DataScope.All));await ws.SaveRoleAsync(full);
            var normalDraft=await Quote();var normalPreview=Assert.Single(await ws.PreviewDeleteAsync("quotation",[new(normalDraft.Id,normalDraft.Version)],true));
            Assert.True(normalPreview.Allowed);Assert.Equal("delete",normalPreview.Action);await Delete("quotation",normalDraft.Id,normalDraft.Version);
            // The same button offers a special deletion for an archived contract without downstream records,
            // but the reason is mandatory and the pre-deletion state is audited.
            var archivedId=await contracts.ArchiveAsync(new(){CustomerId=customer.Id,Title="待特殊删除归档合同"},Guid.NewGuid(),"archive.pdf",new MemoryStream(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7\narchive\n%%EOF")));
            var archived=await contracts.GetAsync(archivedId);
            var normalArchived=Assert.Single(await ws.PreviewDeleteAsync("contract",[new(archived.Id,archived.Version)]));Assert.False(normalArchived.Allowed);Assert.Equal("archived",normalArchived.Status);
            var specialArchived=Assert.Single(await ws.PreviewDeleteAsync("contract",[new(archived.Id,archived.Version)],true));Assert.True(specialArchived.Allowed);Assert.Equal("admin_delete",specialArchived.Action);Assert.Equal("archived",specialArchived.Status);
            await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("contract",[new(archived.Id,archived.Version)],null,null,true));
            await ws.DeleteAsync("contract",[new(archived.Id,archived.Version)],new Dictionary<Guid,string>{{archived.Id,"admin_delete"}},"客户要求清理",true);
            Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts WHERE id=@Id",archived));
            var archivedAudit=await sql.ExecuteScalarAsync<string>("SELECT details::text FROM audit_log WHERE action='contract.delete' AND resource_id=@Id ORDER BY id DESC LIMIT 1",archived);
            using(var audit=JsonDocument.Parse(archivedAudit!))
            {
                Assert.True(audit.RootElement.GetProperty("admin").GetBoolean());Assert.Equal("客户要求清理",audit.RootElement.GetProperty("reason").GetString());Assert.Equal("archived",audit.RootElement.GetProperty("status").GetString());
            }
            // Holding only the special permission always means a special deletion and requires the reason.
            // The ordinary preview entry point stays closed, which also keeps Agent and MCP from upgrading.
            var specialRole=new RoleInfo{Name="仅特殊删除",Grants=[new(DeleteKinds.SpecialDeletePermission,DataScope.All),new("quotation.view",DataScope.All)]};await ws.SaveRoleAsync(specialRole);
            var specialUser=new UserEdit{Login="special-delete",Name="特殊删除",Password="long-test-password",Roles=[specialRole.Id]};await ws.SaveUserAsync(specialUser);
            var specialWs=new WorkspaceService(new User(specialUser.Id),db);var specialDraft=await Quote();
            await Assert.ThrowsAsync<RuleViolation>(()=>specialWs.PreviewDeleteAsync("quotation",[new(specialDraft.Id,specialDraft.Version)]));
            var onlySpecial=Assert.Single(await specialWs.PreviewDeleteAsync("quotation",[new(specialDraft.Id,specialDraft.Version)],true));Assert.True(onlySpecial.Allowed);Assert.Equal("admin_delete",onlySpecial.Action);Assert.Equal("draft",onlySpecial.Status);
            await Assert.ThrowsAsync<RuleViolation>(()=>specialWs.DeleteAsync("quotation",[new(specialDraft.Id,specialDraft.Version)],null,null,true));Assert.NotNull(await sales.QuoteAsync(specialDraft.Id));
            await specialWs.DeleteAsync("quotation",[new(specialDraft.Id,specialDraft.Version)],new Dictionary<Guid,string>{{specialDraft.Id,"admin_delete"}},"特殊权限清理草稿",true);await Assert.ThrowsAsync<RuleViolation>(()=>sales.QuoteAsync(specialDraft.Id));
            // A signed contract carries a signed-file link; special deletion clears it before removing attachments.
            var signedOrder=await Order();await sales.ConfirmAsync(new(signedOrder.Id,signedOrder.Version,Guid.NewGuid()));signedOrder=await sales.OrderAsync(signedOrder.Id);
            var signedDraft=new ContractDraft{OrderId=signedOrder.Id,Title="待特殊删除已签合同",Terms="按双方约定履行。",Payments=[new(){Label="全款",Amount=1000}]};await contracts.SaveAsync(signedDraft,Guid.NewGuid());var signedContract=await contracts.GetAsync(signedDraft.Id);
            await contracts.ActAsync(new(signedContract.Id,signedContract.Version,Guid.NewGuid()),"approve");signedContract=await contracts.GetAsync(signedContract.Id);
            var signedFiles=new AttachmentService(user,db);var signedFile=await signedFiles.UploadAsync(new(new("contract",signedContract.Id,signedContract.VersionId),signedContract.Version,Guid.NewGuid(),"签署件","",true,true),"signed.pdf",new MemoryStream(System.Text.Encoding.ASCII.GetBytes("%PDF-1.7\nsigned\n%%EOF")));
            signedContract=await contracts.GetAsync(signedContract.Id);await contracts.ActAsync(new(signedContract.Id,signedContract.Version,Guid.NewGuid(),BusinessDate.Today,signedFile),"sign");signedContract=await contracts.GetAsync(signedContract.Id);
            var signedPreview=Assert.Single(await ws.PreviewDeleteAsync("contract",[new(signedContract.Id,signedContract.Version)],true));Assert.True(signedPreview.Allowed);Assert.Equal("admin_delete",signedPreview.Action);Assert.Equal("signed",signedPreview.Status);
            await ws.DeleteAsync("contract",[new(signedContract.Id,signedContract.Version)],new Dictionary<Guid,string>{{signedContract.Id,"admin_delete"}},"清理已签历史合同",true);
            Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM contracts WHERE id=@Id",signedContract));
            Assert.Equal(0,await sql.ExecuteScalarAsync<int>("SELECT count(*) FROM document_attachments WHERE contract_id=@Id",signedContract));
            // 先取消草稿再删除来源，已取消发货单和原有查看权限仍保留。
            var guarded=await Order();await sales.ConfirmAsync(new(guarded.Id,guarded.Version,Guid.NewGuid()));guarded=await sales.OrderAsync(guarded.Id);
            var retained=await ship.SaveAsync(new(){OrderId=guarded.Id,Recipient=guarded.Recipient,Address=guarded.ShippingAddress,Phone=guarded.Phone,Lines=[new(){OrderItemId=guarded.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
            guarded=await sales.OrderAsync(guarded.Id);
            Assert.False(Assert.Single(await ws.PreviewDeleteAsync("order",[new(guarded.Id,guarded.Version)],true)).Allowed);
            await Assert.ThrowsAsync<RuleViolation>(()=>ws.DeleteAsync("order",[new(guarded.Id,guarded.Version)],new Dictionary<Guid,string>{{guarded.Id,"admin_delete"}},"重复订单",true));
            var pending=await ship.GetAsync(retained);
            await ship.ActAsync(new(pending.Id,pending.Version,Guid.NewGuid(),BusinessDate.Today,"取消草稿"),"cancel");
            guarded=await sales.OrderAsync(guarded.Id);
            var guardedPreview=Assert.Single(await ws.PreviewDeleteAsync("order",[new(guarded.Id,guarded.Version)],true));Assert.True(guardedPreview.AdminDelete);
            await ws.DeleteAsync("order",[new(guarded.Id,guarded.Version)],new Dictionary<Guid,string>{{guarded.Id,"admin_delete"}},"重复订单",true);
            await Assert.ThrowsAsync<RuleViolation>(()=>sales.OrderAsync(guarded.Id));
            Assert.Equal(guarded.Id,(await ship.GetAsync(retained)).OrderId);
            Assert.Equal("cancelled",(await ship.GetAsync(retained)).Status);
            // Leave a dedicated fixture only when explicitly requested for browser QA.
            if(Environment.GetEnvironmentVariable("MONOFLOW_KEEP_BULK_QA")=="1")
            {
                for(int i=0;i<23;i++)await Customer("BULK-"+i.ToString("D2"));
                await Quote();await Order();
                await contracts.SaveAsync(new(){OrderId=order.Id,Title="待删除合同",Payments=[new(){Label="全款",Amount=1000}]},Guid.NewGuid());
                await ship.SaveAsync(new(){OrderId=order.Id,Recipient=order.Recipient,Address=order.ShippingAddress,Phone=order.Phone,Lines=[new(){OrderItemId=order.Lines[0].Id,Quantity=1}]},Guid.NewGuid());
                await Product("UNUSED");
                await File.WriteAllTextAsync("/private/tmp/monoflow-bulk-qa-db.txt",name);
            }
            passed=true;
        }
        finally{NpgsqlConnection.ClearAllPools();if(!passed||Environment.GetEnvironmentVariable("MONOFLOW_KEEP_BULK_QA")!="1")if(!TestDatabaseRetention.Enabled)await admin.ExecuteAsync($"DROP DATABASE {name} WITH (FORCE)");}
    }
}
