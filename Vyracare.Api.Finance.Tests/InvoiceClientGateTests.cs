using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vyracare.Api.Finance.Common.Configuration;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance;
using Xunit;

namespace Vyracare.Api.Finance.Tests;

public sealed class InvoiceClientGateTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("2,1")]
    public async Task EnabledGateRejectsOldClientsBeforeAnyWrite(string? version)
    {
        var controller = new FinanceController();
        var result = await controller.CreateInvoice(null!, null!, null!, null, version,
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = true }), new TestTenantContext("tenant-a"), CancellationToken.None);
        Assert.Equal(426, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task EnabledGateRejectsMissingKeyBeforeAnyWrite(string? key)
    {
        var controller = new FinanceController();
        var result = await controller.CreateInvoice(null!, null!, null!, key, "2",
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = true }), new TestTenantContext("tenant-a"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task V2ContractRejectsMissingKeyEvenBeforeTenantGateIsEnabled()
    {
        var result = await new FinanceController().CreateInvoice(null!, null!, null!, null, "2",
            Options.Create(new FinanceOptions()), new TestTenantContext("tenant-a"), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompatibleOrDisabledGateStillValidatesInvalidIdempotencyKeys(bool enabled)
    {
        var result = await new FinanceController().CreateInvoice(null!, null!, null!, "invalid", "2",
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = enabled }), new TestTenantContext("tenant-a"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData("tenant-pilot", true)]
    [InlineData("tenant-other", false)]
    [InlineData("TENANT-PILOT", false)]
    public async Task TenantPilotUsesTheSamePolicyForDiscoveryAndCreation(string tenantId, bool requiresV2)
    {
        var controller = new FinanceController();
        var tenant = new TestTenantContext(tenantId);
        var options = Options.Create(new FinanceOptions { RequireInvoiceClientV2ForTenants = ["tenant-pilot"] });

        Assert.Equal(requiresV2, controller.GetInvoiceCreationPolicy(tenant, options).RequiresClientV2);

        var result = await controller.CreateInvoice(null!, null!, null!, "invalid", "1",
            options, tenant, CancellationToken.None);
        if (requiresV2)
            Assert.Equal(426, Assert.IsType<ObjectResult>(result).StatusCode);
        else
            Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("1", null)]
    [InlineData("2", "ddd139f3-5b78-4ee5-b1f0-506288c7ed7b")]
    public async Task ACreationPauseRejectsEveryWriterBeforeTouchingTheRepository(string? version, string? key)
    {
        var controller = new FinanceController();
        var tenant = new TestTenantContext("tenant-paused");
        var options = Options.Create(new FinanceOptions { PauseInvoiceCreationForTenants = ["tenant-paused"] });

        Assert.True(controller.GetInvoiceCreationPolicy(tenant, options).CreationPaused);
        var result = await controller.CreateInvoice(null!, null!, null!, key, version, options, tenant, CancellationToken.None);

        Assert.Equal(503, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task ACreationPauseDoesNotAffectAnotherTenant()
    {
        var controller = new FinanceController();
        var tenant = new TestTenantContext("tenant-other");
        var options = Options.Create(new FinanceOptions { PauseInvoiceCreationForTenants = ["tenant-paused"] });

        Assert.False(controller.GetInvoiceCreationPolicy(tenant, options).CreationPaused);
        var result = await controller.CreateInvoice(null!, null!, null!, "invalid", "2", options, tenant, CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void GateIsDisabledByDefault() => Assert.False(new FinanceOptions().RequiresInvoiceClientV2("tenant-a"));

    private sealed record TestTenantContext(string TenantId) : ITenantContext
    {
        public string MembershipId => "test-membership";
        public string Role => "Owner";
    }
}
