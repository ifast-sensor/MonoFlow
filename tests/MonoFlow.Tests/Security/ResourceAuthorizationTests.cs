using MonoFlow.Domain;
using MonoFlow.Web;
using Xunit;

namespace MonoFlow.Tests;

public sealed class ResourceAuthorizationTests
{
    [Theory]
    [InlineData("quotation")]
    [InlineData("order")]
    [InlineData("contract")]
    public void Commercial_authorization_requires_view_and_operation_and_preserves_scope(string kind)
    {
        var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"负责人",true,[new(kind+".view",DataScope.All),new(kind+".write",DataScope.Owner)]);
        var authorization=ResourceAuthorization.For(kind,new(actor.CompanyId,actor.Id));
        Assert.True(authorization.Can(actor,kind+".write"));
        Assert.Equal("missing_permission",authorization.Check(actor,kind+".delete").Code);
        Assert.Equal("out_of_scope",authorization.Check(actor with{Id=Guid.NewGuid()},kind+".write").Code);
        Assert.Equal("company_mismatch",authorization.Check(actor with{CompanyId=Guid.NewGuid()},kind+".write").Code);
        Assert.Equal("inactive_account",authorization.Check(actor with{Active=false},kind+".write").Code);
        var withoutView=actor with{Grants=[new(kind+".write",DataScope.All)]};
        Assert.False(authorization.Can(withoutView,kind+".write"));
        Assert.Equal("access_denied",Assert.Throws<RuleViolation>(()=>authorization.Require(withoutView,kind+".write")).Code);
        Assert.Empty(DocumentSections.For(withoutView,authorization));
        // 合同有独立负责人；查看已存在合同不新增来源订单权限要求。
        Assert.True(authorization.Can(actor,kind+".view"));
    }

    [Theory]
    [InlineData("order")]
    [InlineData("loan")]
    public void Shipment_source_requirement_is_identical_for_page_and_backend(string source)
    {
        var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"仓库",true,[new("shipment.view",DataScope.All),new("shipment.print",DataScope.All),new("template.use",DataScope.All)]);
        var authorization=ResourceAuthorization.ForShipmentSource(source,new(actor.CompanyId,actor.Id));
        Assert.Equal("source_not_visible",authorization.Check(actor,"shipment.print").Code);
        Assert.Empty(DocumentSections.For(actor,authorization));
        Assert.Throws<RuleViolation>(()=>authorization.Require(actor,"shipment.print"));
        var allowed=actor with{Grants=[..actor.Grants,new(source+".view",DataScope.Owner)]};
        authorization.Require(allowed,"shipment.print");
        Assert.Contains(DocumentSections.For(allowed,authorization),tab=>tab.Path=="shipment-files");
    }

    [Fact]
    public void Shipment_requires_explicit_source_and_empty_permission_list_cannot_bypass_view()
    {
        var actor=new Actor(Guid.NewGuid(),Guid.NewGuid(),"未授权",true,[]);
        Assert.Throws<ArgumentException>(()=>ResourceAuthorization.For("shipment",new(actor.CompanyId,actor.Id)));
        Assert.Throws<ArgumentOutOfRangeException>(()=>ResourceAuthorization.ForShipmentSource("unknown",new(actor.CompanyId,actor.Id)));
        var authorization=ResourceAuthorization.For("order",new(actor.CompanyId,actor.Id));
        Assert.False(authorization.Can(actor));
        Assert.Throws<RuleViolation>(()=>authorization.Require(actor));
    }

    [Fact]
    public void Shipment_source_visibility_only_applies_to_the_actual_source()
    {
        var company=Guid.NewGuid();var user=Guid.NewGuid();
        var actor=new Actor(user,company,"交付",true,[new("shipment.view",DataScope.All),new("shipment.receive",DataScope.All)]);
        Shipment Draft()=>new(){Id=Guid.NewGuid(),CompanyId=company,OwnerId=user,Number="DN-TEST",Status="draft"};
        var direct=Draft();
        Assert.True(ResourceAuthorization.For(direct).Can(actor,"shipment.receive"));
        var fromOrder=Draft();fromOrder.OrderId=Guid.NewGuid();
        Assert.Equal("source_not_visible",ResourceAuthorization.For(fromOrder).Check(actor,"shipment.receive").Code);
        Assert.True(ResourceAuthorization.For(fromOrder).Can(actor with{Grants=[..actor.Grants,new("order.view",DataScope.All)]},"shipment.receive"));
        var fromLoan=Draft();fromLoan.LoanId=Guid.NewGuid();
        Assert.Equal("source_not_visible",ResourceAuthorization.For(fromLoan).Check(actor,"shipment.receive").Code);
        Assert.True(ResourceAuthorization.For(fromLoan).Can(actor with{Grants=[..actor.Grants,new("loan.view",DataScope.All)]},"shipment.receive"));
    }

    [Fact]
    public void Audience_helpers_apply_the_same_view_and_operation_checks()
    {
        var owner=Guid.NewGuid();var company=Guid.NewGuid();
        var authorization=ResourceAuthorization.For("order",new(company,owner));
        var editor=new Actor(owner,company,"负责人",true,[new("order.view",DataScope.All),new("order.write",DataScope.Owner)]);
        var reader=new Actor(Guid.NewGuid(),company,"同事",true,[new("order.view",DataScope.All)]);
        Assert.True(authorization.CanAll([editor,reader]));
        Assert.False(authorization.CanAll([editor,reader],"order.write"));
        authorization.RequireAll([editor,reader]);
        Assert.Throws<RuleViolation>(()=>authorization.RequireAll([editor,reader],"order.write"));
        Assert.Equal("missing_permission",authorization.Check(reader,"order.write").Code);
    }

    [Fact]
    public void Customer_and_loan_scopes_use_the_same_contract()
    {
        var company=Guid.NewGuid();var owner=Guid.NewGuid();var collaborator=Guid.NewGuid();
        var customerAccess=new ResourceAccess(company,owner,BusinessUsers:new HashSet<Guid>{collaborator});
        var customer=ResourceAuthorization.For("customer",customerAccess);
        var ownerActor=new Actor(owner,company,"负责人",true,[new("customer.view",DataScope.Owner),new("customer.write",DataScope.Owner)]);
        var collaboratorActor=new Actor(collaborator,company,"协作",true,[new("customer.view",DataScope.Business)]);
        Assert.True(customer.Can(ownerActor,"customer.write"));
        Assert.True(customer.Can(collaboratorActor,"customer.view"));
        Assert.False(customer.Can(collaboratorActor,"customer.write"));
        Assert.Equal("out_of_scope",customer.Check(new Actor(Guid.NewGuid(),company,"外部",true,[new("customer.view",DataScope.Owner)]),"customer.view").Code);
        var loan=ResourceAuthorization.For("loan",new(company,owner));
        var handler=new Actor(owner,company,"经办",true,[new("loan.view",DataScope.Owner),new("loan.return",DataScope.Owner)]);
        Assert.True(loan.Can(handler,"loan.return"));
        Assert.False(loan.Can(new Actor(Guid.NewGuid(),company,"外部",true,[new("loan.view",DataScope.All)]),"loan.return"));
    }

    [Fact]
    public void Global_permissions_share_the_same_audience_contract()
    {
        var company=Guid.NewGuid();
        var reader=new Actor(Guid.NewGuid(),company,"只读",true,[new("product.view",DataScope.All)]);
        var outsider=new Actor(Guid.NewGuid(),company,"外部",true,[]);
        var product=ResourceAuthorization.Global("product");
        Assert.True(product.Can(reader,"product.view"));
        Assert.False(product.Can(outsider,"product.view"));
        Assert.True(product.CanAll([reader],"product.view"));
        Assert.False(product.CanAll([reader,outsider],"product.view"));
        Assert.Throws<RuleViolation>(()=>product.RequireAll([reader,outsider],"product.view"));
        GlobalAccess.RequireAll([reader],"product.view");
        Assert.Throws<RuleViolation>(()=>GlobalAccess.RequireAll([reader,outsider],"product.view"));
        Assert.Throws<ArgumentException>(()=>ResourceAuthorization.For("product",new(company,reader.Id)));
        Assert.Throws<ArgumentException>(()=>ResourceAuthorization.Global("customer"));
    }
}
