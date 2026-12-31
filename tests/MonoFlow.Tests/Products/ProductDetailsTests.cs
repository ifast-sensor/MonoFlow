using Dapper;
using Npgsql;
using MonoFlow.Application;
using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class ProductDetailsTests
{
    [Fact] public void Parameters_are_typed_and_false_is_a_valid_required_value()
    {
        var number=new ParameterDefinition{Label="量程",Kind="Number",Required=true};var text=new ParameterDefinition{Label="材料",Kind="Text"};var boolean=new ParameterDefinition{Label="防水",Kind="Boolean",Required=true};
        ParameterDefinition[] definitions=[number,text,boolean];
        ParameterValue[] values=[new(){DefinitionId=number.Id,NumberValue=0.0000000001m},new(){DefinitionId=text.Id,TextValue="钢"},new(){DefinitionId=boolean.Id,BoolValue=false}];
        ProductParameters.Validate(definitions,values);
        values[0].TextValue="100";Assert.Throws<RuleViolation>(()=>ProductParameters.Validate(definitions,values));values[0].TextValue=null;
        values[0].NumberValue=null;Assert.Throws<RuleViolation>(()=>ProductParameters.Validate(definitions,values));values[0].NumberValue=10;
        values[2].BoolValue=null;Assert.Throws<RuleViolation>(()=>ProductParameters.Validate(definitions,values));
        Assert.Throws<RuleViolation>(()=>ProductParameters.Validate(definitions,[new(){DefinitionId=Guid.NewGuid(),TextValue="未知"}]));
        Assert.Throws<RuleViolation>(()=>ProductParameters.Validate(definitions,[values[0],values[0]]));
    }
    [Fact] public void Definition_validation_and_alias_normalization_preserve_identifiers()
    {
        Assert.Throws<RuleViolation>(()=>new ParameterDefinition{CategoryId=Guid.NewGuid(),Key="FLAG",Label="标识",Kind="Boolean",Unit="mm"}.Validate());
        Assert.NotEqual(AliasSubmission.Normalize("A-5"),AliasSubmission.Normalize("A5"));
        Assert.NotEqual(AliasSubmission.Normalize("100A"),AliasSubmission.Normalize("100"));
        Assert.Equal("USP 100",AliasSubmission.Normalize(" usp 100 "));
    }
    [Theory][InlineData("product.png","image/png")][InlineData("product.jpg","image/jpeg")]
    public void Valid_images_have_server_detected_media_types(string name,string type)
    { Assert.Equal(type,ImageContent.Validate(File.ReadAllBytes(Fixture(name)))); }
    [Fact] public void Spoofed_corrupt_and_truncated_images_are_rejected()
    {
        Assert.Throws<RuleViolation>(()=>ImageContent.Validate(System.Text.Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'><script>alert(1)</script></svg>")));
        var png=File.ReadAllBytes(Fixture("product.png"));png[20]^=0xff;Assert.Throws<RuleViolation>(()=>ImageContent.Validate(png));
        var jpeg=File.ReadAllBytes(Fixture("product.jpg"));Assert.Throws<RuleViolation>(()=>ImageContent.Validate(jpeg[..^2]));
        Assert.Throws<RuleViolation>(()=>ImageContent.Validate(new byte[ImageContent.ProductMaximumBytes+1]));
    }
    [PostgreSqlFact] public async Task Definitions_values_images_review_and_permissions_are_transactional()
    {
        await using var env=await TestEnvironment.Create();var service=env.Service;
        var category=new Category{Name="技术参数"};await service.SaveCategoryAsync(category);
        var p=new Product{CategoryId=category.Id,Code="P-100",Name="同名设备"};await service.SaveProductAsync(p);
        var p2=new Product{CategoryId=category.Id,Code="P-200",Name="同名设备"};await service.SaveProductAsync(p2);
        var d=new ParameterDefinition{CategoryId=category.Id,Key="RANGE",Label="量程",Kind="Number",Unit="mm",Required=true};await service.SaveParameterDefinitionAsync(d);
        var flag=new ParameterDefinition{CategoryId=category.Id,Key="WATERPROOF",Label="防水",Kind="Boolean",Required=true};await service.SaveParameterDefinitionAsync(flag);
        var product=await service.ProductAsync(p.Id);var staleVersion=product.Version;
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveParameterValuesAsync(p.Id,product.Version,[]));
        await service.SaveParameterValuesAsync(p.Id,product.Version,[new(){DefinitionId=d.Id,NumberValue=0.754321m},new(){DefinitionId=flag.Id,BoolValue=false}]);
        Assert.Equal(0.754321m,(await service.ParameterValuesAsync(p.Id)).Single(v=>v.DefinitionId==d.Id).NumberValue);
        Assert.False((await service.ParameterValuesAsync(p.Id)).Single(v=>v.DefinitionId==flag.Id).BoolValue);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveParameterValuesAsync(p.Id,staleVersion,[]));
        d=(await service.ParameterDefinitionsAsync(category.Id)).Single(x=>x.Id==d.Id);d.Unit="cm";
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveParameterDefinitionAsync(d));
        var otherCategory=new Category{Name="另一分类"};await service.SaveCategoryAsync(otherCategory);var foreign=new ParameterDefinition{CategoryId=otherCategory.Id,Key="X",Label="其他"};await service.SaveParameterDefinitionAsync(foreign);
        product=await service.ProductAsync(p.Id);await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveParameterValuesAsync(p.Id,product.Version,[new(){DefinitionId=foreign.Id,NumberValue=1}]));
        var term=new AliasSubmission{ProductId=p.Id,Term="测厚仪",Source="客户询价"};await service.SubmitAliasAsync(term);Assert.Empty(await service.ResolveAsync("测厚仪"));
        await service.ReviewAliasAsync(term.Id,1,p.Id,true,"对应此型号",false);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ReviewAliasAsync(term.Id,1,p.Id,true,"重复审核",false));
        var conflict=new AliasSubmission{ProductId=p2.Id,Term="测厚仪",Source="同名规格"};await service.SubmitAliasAsync(conflict);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.ReviewAliasAsync(conflict.Id,1,p2.Id,true,"批准",false));
        Assert.Equal("pending",(await service.AliasPageAsync(new())).Items.Single(x=>x.Id==conflict.Id).Status);
        await service.ReviewAliasAsync(conflict.Id,1,p2.Id,true,"保留两个候选",true);Assert.Equal(2,(await service.ResolveAsync("测厚仪")).Count);
        var unknown=new AliasSubmission{Term="未知叫法",Source="未确定型号"};await service.SubmitAliasAsync(unknown);await service.ReviewAliasAsync(unknown.Id,1,null,false,"信息不足",false);Assert.Empty(await service.ResolveAsync("未知叫法"));
        product=await service.ProductAsync(p.Id);await service.DisableAliasAsync(p.Id,product.Version,"测厚仪","停止使用");Assert.Single(await service.ResolveAsync("测厚仪"));
        await Upload(service,p.Id,"product.png");await Upload(service,p.Id,"product.jpg");var images=await service.ImagesAsync(p.Id);Assert.Equal(2,images.Count);Assert.Single(images,x=>x.IsCover);
        foreach(var img in images){await using var stream=await env.Images.OpenReadAsync(img.FileKey);Assert.True(stream.Length>0);Assert.Equal(img.Size,stream.Length);}
        var second=images.Single(x=>!x.IsCover);product=await service.ProductAsync(p.Id);await service.ChangeImageAsync(p.Id,second.Id,product.Version,"cover","背面",2);Assert.Equal(second.Id,(await service.ImagesAsync(p.Id)).Single(x=>x.IsCover).Id);
        product=await service.ProductAsync(p.Id);await service.ChangeImageAsync(p.Id,second.Id,product.Version,"remove","",2);await Assert.ThrowsAsync<RuleViolation>(()=>service.ImageAsync(second.Id));Assert.Single((await service.ImagesAsync(p.Id)),x=>x.IsCover);Assert.True(File.Exists(env.Images.PathFor(second.FileKey)));
        for(var i=0;i<7;i++)await Upload(service,p.Id,"product.png");Assert.Equal(8,(await service.ImagesAsync(p.Id)).Count);
        await Assert.ThrowsAsync<RuleViolation>(()=>Upload(service,p.Id,"product.png"));Assert.Equal(8,(await service.ImagesAsync(p.Id)).Count);
        var readerRole=new RoleInfo{Name="只读产品",Grants=[new("product.view",DataScope.All)]};await service.SaveRoleAsync(readerRole);
        var u=new UserEdit{Login="reader",Name="只读",Password="long-reader-password",Roles=[readerRole.Id]};await service.SaveUserAsync(u);
        var reader=new WorkspaceService(new FixedUser(u.Id),env.Database);
        Assert.NotEmpty(await reader.ImagesAsync(p.Id));await Assert.ThrowsAsync<RuleViolation>(()=>Upload(reader,p.Id,"product.png"));
        await Assert.ThrowsAsync<RuleViolation>(()=>reader.SaveParameterDefinitionAsync(new(){CategoryId=category.Id,Key="DENIED",Label="禁止"}));
        await Assert.ThrowsAsync<RuleViolation>(()=>reader.SubmitAliasAsync(new(){ProductId=p.Id,Term="恶意",Source="test"}));
        Assert.Null((await reader.ProductAsync(p.Id)).DefaultSkuPrices);
        var noReadRole=new RoleInfo{Name="无产品权限",Grants=[]};await service.SaveRoleAsync(noReadRole);var user=(await service.UsersAsync()).Single(x=>x.Id==u.Id);await service.SaveUserAsync(new(){Id=u.Id,Login=u.Login,Name=u.Name,Version=user.Version,Roles=[noReadRole.Id]});
        await Assert.ThrowsAsync<RuleViolation>(()=>reader.ImageAsync(images[0].Id));
        // A parameter-definition revision invalidates forms that were opened before the revision.
        product=await service.ProductAsync(p2.Id);flag=(await service.ParameterDefinitionsAsync(category.Id)).Single(x=>x.Id==flag.Id);flag.Label="防水能力";await service.SaveParameterDefinitionAsync(flag);
        await Assert.ThrowsAsync<RuleViolation>(()=>service.SaveParameterValuesAsync(p2.Id,product.Version,[new(){DefinitionId=d.Id,NumberValue=1},new(){DefinitionId=flag.Id,BoolValue=true}]));
    }
    private static async Task Upload(WorkspaceService service,Guid id,string fixture)
    { var p=await service.ProductAsync(id);await using var stream=File.OpenRead(Fixture(fixture));await service.UploadImageAsync(id,p.Version,stream,"测试图片"); }
    private static string Fixture(string name)=>Path.Combine(AppContext.BaseDirectory,"Fixtures",name);
    private sealed class TestEnvironment: IAsyncDisposable
    {
        public required Database Database{get;init;}public required LocalFileStorage Images{get;init;}public required WorkspaceService Service{get;init;}public required string Name{get;init;}public required string Admin{get;init;}
        public static async Task<TestEnvironment> Create()
        {
            var admin=Environment.GetEnvironmentVariable("MONOFLOW_TEST_ADMIN")!;var name="monoflow_test_"+Guid.NewGuid().ToString("N");await using var c=new NpgsqlConnection(admin);await c.OpenAsync();await c.ExecuteAsync("CREATE DATABASE "+name);
            var db=new Database(new NpgsqlConnectionStringBuilder(admin){Database=name,Pooling=false}.ConnectionString);await db.MigrateAsync();await db.BootstrapAsync("admin","管理员","long-admin-password");var login=await new AuthenticationService(db).LoginAsync("admin","long-admin-password");
            var images=db.Files;return new(){Database=db,Images=images,Service=new(new FixedUser(login!.Value.Id),db),Name=name,Admin=admin};
        }
        public async ValueTask DisposeAsync(){await Database.DisposeAsync();await using var c=new NpgsqlConnection(Admin);await c.OpenAsync();if(!TestDatabaseRetention.Enabled)await c.ExecuteAsync("DROP DATABASE "+Name+" WITH (FORCE)");if(!TestDatabaseRetention.Enabled&&Directory.Exists(Images.Root))Directory.Delete(Images.Root,true);}
    }
}
