using Vyracare.Api.Finance.Features.Finance.Shared.Domain;

namespace Vyracare.Api.Finance.Features.Finance.Shared.Ports;

public interface IAtomicFinancialEntryRepository
{
    Task<FinancialEntry?> FindEntryOperationAsync(Guid operationId, CancellationToken cancellationToken);

    Task<FinancialEntry> CreateAsync(Guid operationId, string payloadHash,
        FinancialEntry entry, CancellationToken cancellationToken);
}

public sealed class FinancialEntryOperationConflictException : Exception
{
    public FinancialEntryOperationConflictException() : base("Operation ID already used for different data.") { }
}

public sealed class FinancialEntryTransactionUnavailableException : Exception
{
    public FinancialEntryTransactionUnavailableException(Exception innerException)
        : base("Financial entry transactions are unavailable.", innerException) { }
}
