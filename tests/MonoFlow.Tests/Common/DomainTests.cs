using MonoFlow.Domain;
using MonoFlow.Infrastructure;
using Xunit;
namespace MonoFlow.Tests;

public sealed class DomainTests
{
    [Fact]
    public void Permissions_union_only_within_same_permission()
    {
        var company = Guid.NewGuid(); var user = Guid.NewGuid(); var other = Guid.NewGuid();
        var actor = new Actor(user, company, "sales", true, [new("order.view", DataScope.All), new("order.amount.read", DataScope.Owner), new("order.view", DataScope.Delivery)]);
        Assert.True(actor.Can("order.view", new(company, other)));
        Assert.False(actor.Can("order.amount.read", new(company, other)));
        Assert.False(actor.Can("order.view", new(Guid.NewGuid(), user)));
        Assert.False(actor.Can("unknown", new(company, user)));
        Assert.False((actor with { Active = false }).Can("order.view", new(company, user)));
    }
    [Fact]
    public void Delivery_is_not_business_membership()
    {
        var id = Guid.NewGuid(); var company = Guid.NewGuid(); var resource = new ResourceAccess(company, Guid.NewGuid(), null, new HashSet<Guid> { id });
        Assert.True(new Actor(id, company, "warehouse", true, [new("order.view", DataScope.Delivery)]).Can("order.view", resource));
        Assert.False(new Actor(id, company, "warehouse", true, [new("order.view", DataScope.Business)]).Can("order.view", resource));
    }
    [Fact]
    public void Tier_is_whole_line_not_progressive()
    {
        PriceTier[] tiers = [new() { Minimum = 1, UnitPrice = 12800 }, new() { Minimum = 5, UnitPrice = 12000 }, new() { Minimum = 10, UnitPrice = 11000 }];
        Assert.Equal(12800, TierPricing.Match(tiers, 4)); Assert.Equal(12000, TierPricing.Match(tiers, 5)); Assert.Equal(11000, TierPricing.Match(tiers, 10));
        Assert.Equal(12800, TierPricing.Match(tiers, 1.5m));
    }
    [Fact]
    public void Invalid_tier_sequences_rejected()
    {
        Assert.Throws<RuleViolation>(() => TierPricing.Validate([new() { Minimum = 0, UnitPrice = 1 }]));
        Assert.Throws<RuleViolation>(() => TierPricing.Validate([new() { Minimum = -1, UnitPrice = 1 }]));
        Assert.Throws<RuleViolation>(() => TierPricing.Validate([new() { Minimum = 1.005m, UnitPrice = 1 }]));
        Assert.Throws<RuleViolation>(() => TierPricing.Validate([new() { Minimum = 1 }, new() { Minimum = 1 }]));
        Assert.Throws<RuleViolation>(() => TierPricing.Validate([new() { Minimum = 1, UnitPrice = -1 }]));
    }
    [Fact]
    public void Customer_default_constraints_validated_before_persistence()
    {
        var c = new Customer { Code = " c-01 ", Name = "测试", Contacts = [new() { Name = "A", Primary = true }, new() { Name = "B", Primary = true }] };
        Assert.Throws<RuleViolation>(() => c.Validate()); c.Contacts[1].Primary = false; c.Validate(); Assert.Equal("C-01", c.Code);
    }
    [Fact]
    public void Salted_password_hashes_verify_without_plaintext()
    {
        const string password = "test-password-123"; var first = Passwords.Hash(password); var second = Passwords.Hash(password);
        Assert.NotEqual(first, second); Assert.True(Passwords.Verify(password, first)); Assert.False(Passwords.Verify("incorrect", first)); Assert.False(Passwords.Verify(password, "invalid"));
    }
}
