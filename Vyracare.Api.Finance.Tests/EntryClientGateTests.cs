using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vyracare.Api.Finance.Common.Configuration;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance;
using Xunit;

namespace Vyracare.Api.Finance.Tests;

public sealed class EntryClientGateTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("1")]
    [InlineData("2,1")]
    public async Task EnabledGateRejectsOldClientsBeforeAnyWrite(string? version)
    {
        var controller = CreateController();
        var result = await controller.CreateEntry(null!, null!, null!, "00000000-0000-4000-8000-000000000001", version,
            Options.Create(new FinanceOptions { RequireEntryClientV2 = true }), new TestTenantContext("tenant-a"), CancellationToken.None);

        Assert.Equal(StatusCodes.Status426UpgradeRequired, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public async Task TenantGateRejectsOldWriterAndLeavesOtherTenantUngated()
    {
        var controller = CreateController();
        var tenant = new TestTenantContext("tenant-pilot");
        var options = Options.Create(new FinanceOptions { RequireEntryClientV2ForTenants = ["tenant-pilot"] });

        Assert.True(controller.GetEntryCreationPolicy(tenant, options).RequiresClientV2);
        Assert.False(controller.GetEntryCreationPolicy(new TestTenantContext("tenant-other"), options).RequiresClientV2);

        var blocked = await controller.CreateEntry(null!, null!, null!, null, "1", options, tenant, CancellationToken.None);
        Assert.Equal(StatusCodes.Status426UpgradeRequired, Assert.IsType<ObjectResult>(blocked).StatusCode);

        var ungated = await controller.CreateEntry(null!, null!, null!, "invalid", "1", options,
            new TestTenantContext("tenant-other"), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(ungated);
    }

    [Fact]
    public async Task V2ContractRequiresAnIdempotencyKeyEvenWhenTheRolloutGateIsDisabled()
    {
        var result = await CreateController().CreateEntry(null!, null!, null!, null, "2",
            Options.Create(new FinanceOptions()), new TestTenantContext("tenant-a"), CancellationToken.None);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("1", null)]
    [InlineData("2", "00000000-0000-4000-8000-000000000001")]
    public async Task CreationPauseRejectsEveryWriterBeforeAnyWrite(string? version, string? key)
    {
        var controller = CreateController();
        var tenant = new TestTenantContext("tenant-paused");
        var options = Options.Create(new FinanceOptions { PauseEntryCreationForTenants = ["tenant-paused"] });

        Assert.True(controller.GetEntryCreationPolicy(tenant, options).CreationPaused);
        var result = await controller.CreateEntry(null!, null!, null!, key, version, options, tenant, CancellationToken.None);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable, Assert.IsType<ObjectResult>(result).StatusCode);
    }

    [Fact]
    public void GateIsDisabledByDefault() => Assert.False(new FinanceOptions().RequiresEntryClientV2("tenant-a"));

    private static FinanceController CreateController() => new()
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private sealed record TestTenantContext(string TenantId) : ITenantContext
    {
        public string MembershipId => "test-membership";
        public string Role => "Owner";
    }
}