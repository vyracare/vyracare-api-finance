using Vyracare.Api.Finance.Features.Finance.Shared.Domain;

namespace Vyracare.Api.Finance.Features.Finance.Shared.Ports;

// Callers must supply a canonical payload hash and an operation ID. Retries can
// only be deduplicated when the client retains and reuses that ID (the V2 flow).
// Legacy V1 requests receive a request-scoped ID, so their batches are atomic but
// a retry after a lost response can create a second batch.
public interface IAtomicInvoiceRepository
{
    Task<IReadOnlyList<Invoice>?> FindAsync(Guid operationId, CancellationToken cancellationToken);

    Task<IReadOnlyList<Invoice>> CreateAsync(Guid operationId, string payloadHash,
        IReadOnlyList<Invoice> invoices, CancellationToken cancellationToken);
}

public sealed class InvoiceOperationConflictException : Exception
{
    public InvoiceOperationConflictException() : base("Operation ID already used for different data.") { }
}

public sealed class InvoiceTransactionUnavailableException : Exception
{
    public InvoiceTransactionUnavailableException(Exception innerException)
        : base("Invoice transactions are unavailable.", innerException) { }
}
