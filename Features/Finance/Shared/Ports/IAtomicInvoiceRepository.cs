using Vyracare.Api.Finance.Features.Finance.Shared.Domain;

namespace Vyracare.Api.Finance.Features.Finance.Shared.Ports;

// Experimental contract: callers must supply a canonical payload hash and a
// stable operation ID. The endpoint remains experimental and is not deployed.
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
