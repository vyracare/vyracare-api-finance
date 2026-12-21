using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Vyracare.Api.Finance.Common.Configuration;
using Vyracare.Api.Finance.Features.Finance.Shared.Domain;
using Vyracare.Api.Finance.Common.Security;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance.Shared.Ports;

namespace Vyracare.Api.Finance.Features.Finance;

[Authorize(Policy = FinanceAccess.ReadPolicy)]
[ApiController]
[Route("api/finance")]
public sealed class FinanceController : ControllerBase
{
    [HttpGet("entries")]
    public async Task<IActionResult> ListEntries(
        [FromQuery] string? month,
        [FromQuery] FinancialEntryType? type,
        [FromQuery] FinancialEntryStatus? status,
        [FromQuery] FinancialEntryKind? kind,
        [FromQuery] string? search,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken)
    {
        if (!TryParseMonth(month, out var referenceMonth, out var error)) return BadRequest(error);
        return Ok(await service.ListEntriesAsync(referenceMonth, type, status, kind, search, cancellationToken));
    }

    [HttpPost("entries")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    public async Task<IActionResult> CreateEntry(
        [FromBody] CreateFinancialEntryRequest request,
        [FromServices] FinanceService service,
        [FromServices] IAtomicFinancialEntryRepository atomicRepository,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Finance-Entry-Client-Version")] string? clientVersion,
        [FromServices] IOptions<FinanceOptions> financeOptions,
        [FromServices] ITenantContext tenantContext,
        CancellationToken cancellationToken)
    {
        var options = financeOptions.Value;
        if (options.IsEntryCreationPaused(tenantContext.TenantId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Cadastro de lancamentos pausado temporariamente." });

        if (options.RequiresEntryClientV2(tenantContext.TenantId) && clientVersion != "2")
            return StatusCode(StatusCodes.Status426UpgradeRequired, new { message = "Atualize o aplicativo para criar lancamentos." });
        if (clientVersion == "2" && string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { message = "Chave de idempotencia obrigatoria." });

        try
        {
            FinancialEntryResponse entry;
            if (idempotencyKey is null)
            {
                entry = await service.CreateEntryAsync(request, cancellationToken);
            }
            else
            {
                if (!Guid.TryParseExact(idempotencyKey, "D", out var operationId) || operationId == Guid.Empty)
                    return BadRequest(new { message = "Chave de idempotencia invalida." });
                entry = await service.CreateEntryAsync(request, operationId, atomicRepository, cancellationToken);
            }
            return Created($"/api/finance/entries/{entry.Id}", entry);
        }
        catch (FinancialEntryOperationConflictException) { return Conflict(new { message = "Chave de idempotencia ja utilizada para outro pedido." }); }
        catch (FinancialEntryTransactionUnavailableException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Criacao segura indisponivel. Tente novamente mais tarde." }); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpGet("entries/creation-policy")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public EntryCreationPolicyResponse GetEntryCreationPolicy(
        [FromServices] ITenantContext tenantContext,
        [FromServices] IOptions<FinanceOptions> financeOptions)
    {
        Response.Headers.CacheControl = "no-store";
        return new EntryCreationPolicyResponse(
            financeOptions.Value.RequiresEntryClientV2(tenantContext.TenantId),
            financeOptions.Value.IsEntryCreationPaused(tenantContext.TenantId));
    }

    [HttpGet("entries/operations/{operationId}")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> FindEntryOperation(
        string operationId,
        [FromServices] FinanceService service,
        [FromServices] IAtomicFinancialEntryRepository atomicRepository,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty)
            return BadRequest(new { message = "Chave de idempotencia invalida." });
        var entry = await service.FindEntryOperationAsync(id, atomicRepository, cancellationToken);
        return entry is null ? NotFound() : Ok(entry);
    }

    [HttpPatch("entries/{id}/status")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    public async Task<IActionResult> UpdateEntryStatus(
        string id,
        [FromBody] UpdateFinancialEntryStatusRequest request,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var entry = await service.UpdateEntryStatusAsync(id, request, cancellationToken);
            return entry is null ? NotFound(new { message = "Lancamento nao encontrado." }) : Ok(entry);
        }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpGet("invoices")]
    public async Task<IActionResult> ListInvoices(
        [FromQuery] InvoiceStatus? status,
        [FromQuery] string? search,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken) =>
        Ok(await service.ListInvoicesAsync(status, search, cancellationToken));

    [HttpGet("invoices/creation-policy")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public InvoiceCreationPolicyResponse GetInvoiceCreationPolicy(
        [FromServices] ITenantContext tenantContext,
        [FromServices] IOptions<FinanceOptions> financeOptions) =>
        new(
            financeOptions.Value.RequiresInvoiceClientV2(tenantContext.TenantId),
            financeOptions.Value.IsInvoiceCreationPaused(tenantContext.TenantId));

    [HttpPost("invoices")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    public async Task<IActionResult> CreateInvoice(
        [FromBody] CreateInvoiceRequest request,
        [FromServices] FinanceService service,
        [FromServices] IAtomicInvoiceRepository atomicRepository,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        [FromHeader(Name = "X-Invoice-Client-Version")] string? clientVersion,
        [FromServices] IOptions<FinanceOptions> financeOptions,
        [FromServices] ITenantContext tenantContext,
        CancellationToken cancellationToken)
    {
        var options = financeOptions.Value;
        if (options.IsInvoiceCreationPaused(tenantContext.TenantId))
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Cadastro de recebimentos pausado temporariamente." });

        var requiresClientV2 = options.RequiresInvoiceClientV2(tenantContext.TenantId);
        if (requiresClientV2 && clientVersion != "2")
            return StatusCode(StatusCodes.Status426UpgradeRequired, new { message = "Atualize o aplicativo para criar recebimentos." });
        if (clientVersion == "2" && string.IsNullOrWhiteSpace(idempotencyKey))
            return BadRequest(new { message = "Chave de idempotencia obrigatoria." });
        try
        {
            Guid operationId;
            if (idempotencyKey is null)
            {
                // V1 has no stable retry key. Give this request a one-off ID so its
                // installment batch is still atomic; a retry after a lost response
                // can create a separate batch. V2 callers retain replay-safe IDs.
                operationId = Guid.NewGuid();
            }
            else if (!Guid.TryParseExact(idempotencyKey, "D", out operationId) || operationId == Guid.Empty)
            {
                return BadRequest(new { message = "Chave de idempotencia invalida." });
            }

            var invoices = await service.CreateInvoiceAsync(request, operationId, atomicRepository, cancellationToken);
            return Created("/api/finance/invoices", invoices);
        }
        catch (InvoiceOperationConflictException) { return Conflict(new { message = "Chave de idempotencia ja utilizada para outro pedido." }); }
        catch (InvoiceTransactionUnavailableException) { return StatusCode(StatusCodes.Status503ServiceUnavailable, new { message = "Criacao segura indisponivel. Tente novamente mais tarde." }); }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    // A missing receipt does not prove that an earlier request cannot still commit.
    [HttpGet("invoices/operations/{operationId}")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    public async Task<IActionResult> FindInvoiceOperation(
        string operationId,
        [FromServices] FinanceService service,
        [FromServices] IAtomicInvoiceRepository atomicRepository,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "no-store";
        if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty)
            return BadRequest(new { message = "Chave de idempotencia invalida." });
        var invoices = await service.FindInvoiceOperationAsync(id, atomicRepository, cancellationToken);
        return invoices is null ? NotFound() : Ok(invoices);
    }

    [HttpPatch("invoices/{id}/status")]
    [Authorize(Policy = FinanceAccess.ManagePolicy)]
    public async Task<IActionResult> UpdateInvoiceStatus(
        string id,
        [FromBody] UpdateInvoiceStatusRequest request,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var invoice = await service.UpdateInvoiceStatusAsync(id, request, cancellationToken);
            return invoice is null ? NotFound(new { message = "Boleto nao encontrado." }) : Ok(invoice);
        }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
    }

    [HttpGet("notifications/unread")]
    public async Task<IActionResult> UnreadNotifications(
        [FromServices] FinanceService service,
        CancellationToken cancellationToken) =>
        Ok(await service.ListUnreadNotificationsAsync(cancellationToken));

    [HttpPost("notifications/{invoiceId}/read")]
    public async Task<IActionResult> MarkNotificationRead(
        string invoiceId,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken) =>
        await service.MarkNotificationReadAsync(invoiceId, cancellationToken)
            ? NoContent()
            : NotFound(new { message = "Notificacao financeira nao encontrada." });

    [HttpGet("dashboard/summary")]
    public async Task<IActionResult> DashboardSummary(
        [FromQuery] string? month,
        [FromServices] FinanceService service,
        CancellationToken cancellationToken)
    {
        if (!TryParseMonth(month, out var referenceMonth, out var error)) return BadRequest(error);
        return Ok(await service.GetDashboardSummaryAsync(referenceMonth, cancellationToken));
    }

    private static bool TryParseMonth(string? month, out DateOnly? referenceMonth, out object? error)
    {
        referenceMonth = null;
        error = null;
        if (string.IsNullOrWhiteSpace(month)) return true;
        if (!DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
        {
            error = new { message = "O mes deve estar no formato yyyy-MM." };
            return false;
        }

        referenceMonth = parsed;
        return true;
    }
}
