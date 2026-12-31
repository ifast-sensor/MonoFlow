using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class CollaborationAndPagingTests
{
    [Fact]
    public void Queries_reject_invalid_bounds_and_unregistered_filters()
    {
        Assert.Throws<RuleViolation>(()=>new CustomerQuery{Page=0}.Validate());
        Assert.Throws<RuleViolation>(()=>new ProductQuery{PageSize=101}.Validate());
        Assert.Throws<RuleViolation>(()=>new CustomerQuery{Sort="name;delete"}.Validate());
        Assert.Throws<RuleViolation>(()=>new AliasQuery{Status="unknown"}.Validate());
        Assert.Throws<RuleViolation>(()=>new CustomerQuery{Relation="department"}.Validate());
    }

    [PostgreSqlFact]
    public async Task Collaboration_checks_original_scope_targets_versions_and_revokes_access()
    {
        await using var env=await Environment.Create(); var admin=env.Service; var actor=await admin.MeAsync();
        var owner=await env.User("owner",[new("customer.view",DataScope.Owner),new("customer.write",DataScope.Owner),new("document.share",DataScope.Owner)]);
        var member=await env.User("member",[new("customer.view",DataScope.Business),new("customer.write",DataScope.Owner)]);
        var target=await env.User("target",[new("customer.view",DataScope.Owner)]);
        var bare=await env.User("bare",[]);
        var c=new Customer{Code="TRANSFER",Name="待交接客户"};await admin.SaveCustomerAsync(c);
        var initial=await admin.CustomerAsync(c.Id);
        await admin.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=initial.Version,OwnerId=owner.Id,Reason="分配负责人"});
        var own=env.For(owner.Id);var related=env.For(member.Id);
        Assert.Empty((await related.CustomerPageAsync(new())).Items);
        var before=await own.CustomerAsync(c.Id);
        await own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=before.Version,OwnerId=owner.Id,Collaborators=[member.Id,bare.Id],Reason="加入业务协作"});
        Assert.Equal(1,(await related.CustomerPageAsync(new())).Total);
        Assert.Equal(c.Id,(await related.CustomerAsync(c.Id)).Id);
        await Assert.ThrowsAsync<RuleViolation>(()=>env.For(bare.Id).CustomerAsync(c.Id)); // relation alone never grants a function
        var read=await related.CustomerAsync(c.Id);
        await Assert.ThrowsAsync<RuleViolation>(()=>related.SaveCustomerAsync(read));
        await Assert.ThrowsAsync<RuleViolation>(()=>related.CollaborationCandidatesAsync(c.Id,new()));
        await Assert.ThrowsAsync<RuleViolation>(()=>related.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=read.Version,OwnerId=member.Id,Reason="自我提权"}));
        // Ordinary edits cannot smuggle new access relations.
        var editable=await own.CustomerAsync(c.Id);editable.OwnerId=member.Id;editable.BusinessUsers=new HashSet<Guid>{target.Id};await own.SaveCustomerAsync(editable);
        var actual=await own.CustomerAsync(c.Id);Assert.Equal(owner.Id,actual.OwnerId);Assert.Contains(member.Id,actual.BusinessUsers);Assert.DoesNotContain(target.Id,actual.BusinessUsers);
        await Assert.ThrowsAsync<RuleViolation>(()=>own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=before.Version,OwnerId=owner.Id,Reason="过期修改"}));
        await using var conn=await env.Db.Source.OpenConnectionAsync();var foreignCompany=Guid.NewGuid();var foreign=Guid.NewGuid();
        await conn.ExecuteAsync("INSERT INTO companies VALUES(@foreignCompany,'other'); INSERT INTO users(id,company_id,login,name,password_hash) VALUES(@foreign,@foreignCompany,'foreign','异公司','unused')",new{foreignCompany,foreign});
        await Assert.ThrowsAsync<RuleViolation>(()=>own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=actual.Version,OwnerId=owner.Id,Collaborators=[foreign],Reason="非法跨公司"}));
        var inactive=await env.User("inactive",[]);var inactiveRecord=(await admin.UsersAsync()).Single(u=>u.Id==inactive.Id);
        await admin.SaveUserAsync(new(){Id=inactive.Id,Login=inactive.Login,Name=inactive.Name,Version=inactiveRecord.Version,Roles=inactiveRecord.Roles,Active=false});
        await Assert.ThrowsAsync<RuleViolation>(()=>own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=actual.Version,OwnerId=inactive.Id,Reason="非法停用账号"}));
        var candidates=await own.CollaborationCandidatesAsync(c.Id,new());Assert.DoesNotContain(candidates.Items,p=>p.Id==foreign||p.Id==inactive.Id);
        // Share scope alone allows collaboration changes, but does not imply owner-transfer authority.
        var shareRole=new RoleInfo{Name="仅协作管理",Grants=[new("customer.view",DataScope.Business),new("document.share",DataScope.Business)]};await admin.SaveRoleAsync(shareRole);
        var memberRecord=(await admin.UsersAsync()).Single(u=>u.Id==member.Id);await admin.SaveUserAsync(new(){Id=member.Id,Login=member.Login,Name=member.Name,Version=memberRecord.Version,Roles=[shareRole.Id]});
        await Assert.ThrowsAsync<RuleViolation>(()=>related.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=actual.Version,OwnerId=member.Id,Reason="仅协作权限不能移交"}));
        await own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=actual.Version,OwnerId=owner.Id,Collaborators=[],Reason="移除协作"});
        Assert.Equal(0,(await related.CustomerPageAsync(new())).Total);
        await Assert.ThrowsAsync<RuleViolation>(()=>related.CustomerAsync(c.Id));
        var final=await own.CustomerAsync(c.Id);
        await own.SaveCollaborationAsync(new(){CustomerId=c.Id,Version=final.Version,OwnerId=target.Id,Reason="正式移交"});
        await Assert.ThrowsAsync<RuleViolation>(()=>own.CustomerAsync(c.Id));
        await Assert.ThrowsAsync<RuleViolation>(()=>own.SaveCustomerAsync(final));
        Assert.Equal(c.Id,(await env.For(target.Id).CustomerAsync(c.Id)).Id);
        Assert.Equal(actor.Id,await conn.ExecuteScalarAsync<Guid>("SELECT created_by FROM customers WHERE id=@Id",c));
        var audit=await admin.AuditAsync();Assert.Contains(audit,x=>x.Action=="customer.collaboration"&&x.Details.Contains("before")&&x.Details.Contains("after"));
    }

    [PostgreSqlFact]
    public async Task Pages_filter_before_count_and_cover_more_than_two_hundred_records()
    {
        await using var env=await Environment.Create();var service=env.Service;var actor=await service.MeAsync();
        var owner=await env.User("paged",[new("customer.view",DataScope.Owner),new("product.view",DataScope.All)]);
        var category=new Category{Name="分页分类"};await service.SaveCategoryAsync(category);
        await using var c=await env.Db.Source.OpenConnectionAsync();
        await c.ExecuteAsync("""
            INSERT INTO customers(id,company_id,owner_id,code,name,short_name,customer_type,active,created_by,updated_by,updated_at)
            SELECT gen_random_uuid(),@CompanyId,CASE WHEN i%2=0 THEN @owner ELSE @Id END,'C-'||lpad(i::text,3,'0'),'客户'||i,CASE WHEN i=240 THEN '唯一简称' ELSE '' END,CASE WHEN i%4=0 THEN '个人' ELSE '企业' END,i%3<>0,@Id,@Id,'2026-01-01'::timestamptz FROM generate_series(1,240) i;
            INSERT INTO products(id,company_id,category_id,code,name,tags,unit,active,fulfillment_blocked,created_by,updated_by,updated_at)
            SELECT gen_random_uuid(),@CompanyId,@category,'P-'||lpad(i::text,3,'0'),'分页产品'||i,ARRAY['TAG-A'],'台',i%2=0,i%5=0,@Id,@Id,'2026-01-01'::timestamptz FROM generate_series(1,240) i;
            """,new{actor.CompanyId,actor.Id,owner=owner.Id,category=category.Id});
        var scoped=env.For(owner.Id);var ids=new HashSet<Guid>();
        for(var page=1;page<=6;page++){var data=await scoped.CustomerPageAsync(new(){Page=page});Assert.Equal(120,data.Total);Assert.Equal(20,data.Items.Count);foreach(var row in data.Items)Assert.True(ids.Add(row.Id));}
        Assert.Equal(120,ids.Count);
        Assert.Equal(0,(await scoped.CustomerPageAsync(new(){Search="C-001"})).Total);
        Assert.Equal(1,(await scoped.CustomerPageAsync(new(){Search="唯一简称"})).Total);
        Assert.Equal(40,(await scoped.CustomerPageAsync(new(){Status="inactive"})).Total);
        Assert.Equal(60,(await scoped.CustomerPageAsync(new(){Type="个人"})).Total);
        Assert.Equal(0,(await scoped.CustomerPageAsync(new(){Relation="collaborator"})).Total);
        Assert.Equal(6,(await scoped.CustomerPageAsync(new(){Page=999})).Page);
        Assert.Equal(0,(await scoped.CustomerPageAsync(new(){Search="%"})).Total);
        Assert.Equal(0,(await scoped.CustomerPageAsync(new(){Search="_"})).Total);
        var products=await scoped.ProductPageAsync(new(){Page=12,Sort="code"});Assert.Equal(240,products.Total);Assert.Equal("P-221",products.Items[0].Code);Assert.All(products.Items,p=>Assert.Null(p.DefaultSkuPrices));
        Assert.Equal(24,(await scoped.ProductPageAsync(new(){Status="active",Fulfillment="blocked"})).Total);
        Assert.Equal(0,(await scoped.ProductPageAsync(new(){CategoryId=Guid.NewGuid()})).Total);
        var first=Assert.Single((await service.ProductPageAsync(new(){Search="P-001"})).Items);
        await c.ExecuteAsync("INSERT INTO product_alias_submissions(id,company_id,product_id,term,source,submitted_by,created_at) SELECT gen_random_uuid(),@CompanyId,@product,'叫法'||i,'分页来源',@Id,'2026-01-01'::timestamptz FROM generate_series(1,240) i",new{actor.CompanyId,actor.Id,product=first.Id});
        var submissions=await service.AliasPageAsync(new(){Page=12});Assert.Equal(240,submissions.Total);Assert.Equal(20,submissions.Items.Count);
        await Assert.ThrowsAsync<RuleViolation>(()=>scoped.AliasPageAsync(new()));
        var suggestion=new AliasSubmission{Term="原型专称",Source="参数筛选"};await service.SubmitAliasAsync(suggestion);
        Assert.Equal(0,(await scoped.ProductPageAsync(new(){Search="原型专称"})).Total);
        await service.ReviewAliasAsync(suggestion.Id,1,first.Id,false,"停用型号不能批准",false);
        var active=Assert.Single((await service.ProductPageAsync(new(){Search="P-002"})).Items);suggestion=new(){ProductId=active.Id,Term="原型专称",Source="参数筛选"};await service.SubmitAliasAsync(suggestion);await service.ReviewAliasAsync(suggestion.Id,1,active.Id,true,"有效型号",false);
        Assert.Equal(active.Id,Assert.Single((await scoped.ProductPageAsync(new(){Search="原型专称"})).Items).Id);
        Assert.Equal(1,(await service.AliasPageAsync(new(){Status="approved"})).Total);
    }

    private sealed class Environment : IAsyncDisposable
    {
        public required Database Db {get;init;} public required WorkspaceService Service {get;init;} public required string Name {get;init;} public required string Admin {get;init;}
        public WorkspaceService For(Guid id)=>new(new FixedUser(id),Db);
        public static async Task<Environment> Create()
        {
            var admin=System.Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")!;var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var c=new NpgsqlConnection(admin);await c.OpenAsync();await c.ExecuteAsync("CREATE DATABASE "+name);
            var db=new Database(new NpgsqlConnectionStringBuilder(admin){Database=name,Pooling=false}.ConnectionString);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-admin-password");var login=await new AuthenticationService(db).LoginAsync("admin","long-admin-password");return new(){Db=db,Service=new(new FixedUser(login!.Value.Id),db),Name=name,Admin=admin};
        }
        public async Task<UserEdit> User(string login,List<Grant> grants){var role=new RoleInfo{Name=login,Grants=grants};await Service.SaveRoleAsync(role);var user=new UserEdit{Login=login,Name=login,Password="long-user-password",Roles=[role.Id]};await Service.SaveUserAsync(user);return user;}
        public async ValueTask DisposeAsync(){await Db.DisposeAsync();await using var c=new NpgsqlConnection(Admin);await c.OpenAsync();if(!TestDatabaseRetention.Enabled)await c.ExecuteAsync("DROP DATABASE "+Name+" WITH (FORCE)");}
    }
}
