using MonoFlow.Application;
using MonoFlow.Domain;
using Xunit;

namespace MonoFlow.Tests;

public sealed class SettlementRuleTests
{
    [Theory]
    [InlineData(300, 500, 500)]
    [InlineData(500, 300, 500)]
    [InlineData(500, 500, 500)]
    [InlineData(null, 0, null)]
    public void Coverage_uses_each_ledger_independently(int? received, int billed, int? total)
    {
        var s = new OrderSettlement { Received = received, Invoiced = billed };
        s.RequireCoverage(total);
    }

    [Theory]
    [InlineData(500, 300, "已回款")]
    [InlineData(0, 500, "已开票")]
    public void Coverage_rejects_unknown_total_or_one_cent_short(int received, int billed, string reason)
    {
        var s = new OrderSettlement { Received = received, Invoiced = billed };
        Assert.Contains(reason, Assert.Throws<RuleViolation>(() => s.RequireCoverage(null)).Message);
        Assert.Contains(reason, Assert.Throws<RuleViolation>(() => s.RequireCoverage(499.99m)).Message);
    }

    [Fact]
    public void Shared_views_keep_owner_revision_and_independent_verification()
    {
        var s = new OrderSettlement { OrderId = Guid.NewGuid(), ContractId = Guid.NewGuid(), Revision = 2,
            Gross = 500, Received = 500, Outstanding = 0, Remaining = null, SettlementReviewRequired = true };
        Assert.Equal(s.ContractId, s.Balance.ContractId);
        Assert.Equal(s.ContractId, s.Invoices.ContractId);
        Assert.Equal(2, s.Balance.Revision);
        Assert.Equal(2, s.Invoices.Revision);
        Assert.Equal("结清待复核", s.Balance.Status);
        Assert.Equal("待核实", s.Invoices.Status);
        s.SettlementReviewRequired = false;
        Assert.Equal("已结清", s.Balance.Status);
        Assert.Null(s.Invoices.Remaining);
    }

    [Fact]
    public void Settlement_target_only_accepts_evidence_of_its_own_document()
    {
        var c = new Contract { OrderId = Guid.NewGuid() };
        var contract = SettlementTarget.From(c);
        var order = new SettlementTarget(c.CompanyId, c.OrderId!.Value, 1, "SO", "", "",
            ResourceAuthorization.For("order", c.Access));
        var orderFile = new DocumentAttachment { OrderId = order.Id };
        var contractFile = new DocumentAttachment { ContractId = contract.Id };
        Assert.True(order.Owns(orderFile));
        Assert.True(contract.Owns(contractFile));
        Assert.False(contract.Owns(orderFile));
        Assert.False(order.Owns(contractFile));
        Assert.False(order.Owns(new() { OrderId = Guid.NewGuid() }));
    }

    [Theory]
    [InlineData("record", "write")]
    [InlineData("opening", "write")]
    [InlineData("reverse", "reverse")]
    public void Order_and_contract_grants_do_not_substitute_for_each_other(string operation, string action)
    {
        foreach (var ledger in new[] { "receipt", "invoice" })
        {
            var order = SettlementTarget.Permissions(operation, ledger);
            Assert.Equal(new[] { "order.view", "order.amount.read", $"order.{ledger}.{action}" }, order);
            var contract = ledger == "receipt" ? ContractReceiptService.Permissions(operation, true)
                : ContractInvoiceService.Permissions(operation);
            Assert.Contains($"contract.{ledger}.{action}", contract);
            Assert.Contains("contract.amount.read", contract);
            Assert.Empty(order.Intersect(contract));
            Assert.Equal(ledger == "receipt" && operation == "reverse", contract.Contains("contract.archive"));
        }
    }

    [Fact]
    public void Order_cannot_confirm_contract_archive_settlement()
    {
        Assert.Throws<RuleViolation>(() => SettlementTarget.Permissions("settle", "receipt"));
        Assert.Contains("contract.archive", ContractReceiptService.Permissions("settle", true));
    }
}
