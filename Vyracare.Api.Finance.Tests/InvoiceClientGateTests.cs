using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vyracare.Api.Finance.Common.Configuration;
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
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = true }), CancellationToken.None);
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
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = true }), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CompatibleOrDisabledGateStillValidatesInvalidIdempotencyKeys(bool enabled)
    {
        var result = await new FinanceController().CreateInvoice(null!, null!, null!, "invalid", "2",
            Options.Create(new FinanceOptions { RequireInvoiceClientV2 = enabled }), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public void GateIsDisabledByDefault() => Assert.False(new FinanceOptions().RequireInvoiceClientV2);
}
