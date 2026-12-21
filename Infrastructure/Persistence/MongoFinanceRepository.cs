using MongoDB.Bson;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance.Shared.Domain;
using Vyracare.Api.Finance.Features.Finance.Shared.Ports;

namespace Vyracare.Api.Finance.Infrastructure.Persistence;

public sealed class MongoFinanceRepository : IFinanceRepository, IAtomicInvoiceRepository, IAtomicFinancialEntryRepository
{
    private readonly IMongoCollection<FinancialEntryDocument> _entries;
    private readonly IMongoCollection<InvoiceDocument> _invoices;
    private readonly IMongoCollection<InvoiceBatchReceipt> _invoiceBatches;
    private readonly IMongoCollection<FinancialEntryOperationReceipt> _entryOperations;
    private readonly IMongoClient _client;
    private readonly string _tenantId;

    public MongoFinanceRepository(IMongoDatabase database, ITenantContext tenantContext)
    {
        _entries = database.GetCollection<FinancialEntryDocument>("financial_entries");
        _invoices = database.GetCollection<InvoiceDocument>("invoices");
        _invoiceBatches = database.GetCollection<InvoiceBatchReceipt>("invoice_batch_receipts");
        _entryOperations = database.GetCollection<FinancialEntryOperationReceipt>("financial_entry_operation_receipts");
        _client = database.Client;
        _tenantId = tenantContext.TenantId;
    }

    public async Task<FinancialEntry> AddEntryAsync(FinancialEntry entry, CancellationToken cancellationToken)
    {
        entry.TenantId = _tenantId;
        var document = ToDocument(entry);
        await _entries.InsertOneAsync(document, cancellationToken: cancellationToken);
        entry.Id = document.Id;
        return entry;
    }

    private string EntryReceiptId(Guid operationId)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(_tenantId))
            throw new ArgumentException("An operation ID and tenant are required.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { _tenantId, operationId.ToString("D") })))).ToLowerInvariant();
    }

    public async Task<FinancialEntry?> FindEntryOperationAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var receiptId = EntryReceiptId(operationId);
        var receipt = await _entryOperations.Find(item => item.Id == receiptId && item.TenantId == _tenantId)
            .FirstOrDefaultAsync(cancellationToken);
        if (receipt is null) return null;
        var entry = await _entries.Find(item => item.Id == receipt.EntryId && item.TenantId == _tenantId)
            .FirstOrDefaultAsync(cancellationToken);
        return entry is null ? null : ToDomain(entry);
    }

    public async Task<FinancialEntry> CreateAsync(Guid operationId, string payloadHash,
        FinancialEntry entry, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(_tenantId))
            throw new ArgumentException("An operation ID and tenant are required.");
        if (payloadHash is null || !System.Text.RegularExpressions.Regex.IsMatch(payloadHash, "^[a-f0-9]{64}$"))
            throw new ArgumentException("A canonical SHA-256 payload hash is required.");

        var receiptId = EntryReceiptId(operationId);
        entry.TenantId = _tenantId;
        var document = ToDocument(entry);
        document.Id ??= ObjectId.GenerateNewId().ToString();

        try
        {
            using var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
            var result = await session.WithTransactionAsync(async (transaction, token) =>
            {
                var previous = await _entryOperations.Find(transaction, item => item.Id == receiptId)
                    .FirstOrDefaultAsync(token);
                if (previous is not null)
                {
                    if (!string.Equals(previous.PayloadHash, payloadHash, StringComparison.Ordinal))
                        throw new FinancialEntryOperationConflictException();
                    var previousEntry = await _entries.Find(transaction,
                            item => item.Id == previous.EntryId && item.TenantId == _tenantId)
                        .FirstOrDefaultAsync(token);
                    return previousEntry is null ? throw new InvalidOperationException("Operation receipt references a missing entry.") : ToDomain(previousEntry);
                }

                await _entryOperations.InsertOneAsync(transaction, new FinancialEntryOperationReceipt
                {
                    Id = receiptId,
                    TenantId = _tenantId,
                    PayloadHash = payloadHash,
                    EntryId = document.Id!
                }, cancellationToken: token);
                await _entries.InsertOneAsync(transaction, document, cancellationToken: token);
                return ToDomain(document);
            }, cancellationToken: cancellationToken);
            return result;
        }
        catch (MongoCommandException exception) when (exception.Code == 20 || exception.Code == 303)
        {
            throw new FinancialEntryTransactionUnavailableException(exception);
        }
        catch (NotSupportedException exception)
        {
            throw new FinancialEntryTransactionUnavailableException(exception);
        }
        catch (MongoWriteException exception) when (exception.WriteError?.Category == ServerErrorCategory.DuplicateKey)
        {
            var previous = await _entryOperations.Find(item => item.Id == receiptId && item.TenantId == _tenantId)
                .FirstOrDefaultAsync(cancellationToken);
            if (previous is null) throw;
            if (!string.Equals(previous.PayloadHash, payloadHash, StringComparison.Ordinal))
                throw new FinancialEntryOperationConflictException();
            var previousEntry = await _entries.Find(item => item.Id == previous.EntryId && item.TenantId == _tenantId)
                .FirstOrDefaultAsync(cancellationToken);
            return previousEntry is null ? throw new InvalidOperationException("Operation receipt references a missing entry.") : ToDomain(previousEntry);
        }
    }

    public async Task<IReadOnlyCollection<FinancialEntry>> ListEntriesAsync(
        DateTime fromUtc,
        DateTime toUtc,
        FinancialEntryType? type,
        FinancialEntryStatus? status,
        FinancialEntryKind? kind,
        string? search,
        CancellationToken cancellationToken)
    {
        var builder = Builders<FinancialEntryDocument>.Filter;
        var filter = builder.Eq(item => item.TenantId, _tenantId) &
                     builder.Gte(item => item.OccurredAt, fromUtc) &
                     builder.Lt(item => item.OccurredAt, toUtc);
        if (type.HasValue) filter &= builder.Eq(item => item.Type, type.Value);
        if (status.HasValue) filter &= builder.Eq(item => item.Status, status.Value);
        if (kind.HasValue) filter &= builder.Eq(item => item.Kind, kind.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = System.Text.RegularExpressions.Regex.Escape(search.Trim());
            var regex = new BsonRegularExpression(pattern, "i");
            filter &= builder.Or(builder.Regex(item => item.Description, regex), builder.Regex(item => item.Counterparty, regex));
        }

        var documents = await _entries.Find(filter)
            .SortByDescending(item => item.OccurredAt)
            .ToListAsync(cancellationToken);
        return documents.Select(ToDomain).ToArray();
    }

    public async Task<FinancialEntry?> GetEntryAsync(string id, CancellationToken cancellationToken)
    {
        if (!ObjectId.TryParse(id, out _)) return null;
        var document = await _entries.Find(item => item.TenantId == _tenantId && item.Id == id)
            .FirstOrDefaultAsync(cancellationToken);
        return document is null ? null : ToDomain(document);
    }

    public Task ReplaceEntryAsync(FinancialEntry entry, CancellationToken cancellationToken) =>
        _entries.ReplaceOneAsync(
            item => item.TenantId == _tenantId && item.Id == entry.Id,
            ToDocument(entry),
            cancellationToken: cancellationToken);

    private string InvoiceReceiptId(Guid operationId)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(_tenantId))
            throw new ArgumentException("An operation ID and tenant are required.");
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new[] { _tenantId, operationId.ToString("D") })))).ToLowerInvariant();
    }

    public async Task<IReadOnlyList<Invoice>?> FindAsync(Guid operationId, CancellationToken cancellationToken)
    {
        var receiptId = InvoiceReceiptId(operationId);
        var receipt = await _invoiceBatches.Find(item => item.Id == receiptId && item.TenantId == _tenantId)
            .FirstOrDefaultAsync(cancellationToken);
        return receipt?.Invoices.Select(ToDomain).ToList();
    }

    public async Task<IReadOnlyList<Invoice>> CreateAsync(Guid operationId, string payloadHash,
        IReadOnlyList<Invoice> invoices, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(_tenantId))
            throw new ArgumentException("An operation ID and tenant are required.");
        if (payloadHash is null || !System.Text.RegularExpressions.Regex.IsMatch(payloadHash, "^[a-f0-9]{64}$"))
            throw new ArgumentException("A canonical SHA-256 payload hash is required.");
        if (invoices is null || invoices.Count is < 1 or > 60)
            throw new ArgumentException("A batch must contain between 1 and 60 invoices.");

        var receiptId = InvoiceReceiptId(operationId);
        var documents = invoices.Select(invoice =>
        {
            var document = ToDocument(invoice);
            document.TenantId = _tenantId;
            document.Id ??= ObjectId.GenerateNewId().ToString();
            return document;
        }).ToList();

        try
        {
            using var session = await _client.StartSessionAsync(cancellationToken: cancellationToken);
            var result = await session.WithTransactionAsync(async (transaction, token) =>
            {
                var previous = await _invoiceBatches.Find(transaction, item => item.Id == receiptId)
                .FirstOrDefaultAsync(token);
                if (previous is not null)
                {
                    if (!string.Equals(previous.PayloadHash, payloadHash, StringComparison.Ordinal))
                        throw new InvoiceOperationConflictException();
                    return previous.Invoices.Select(ToDomain).ToList();
                }

                await _invoiceBatches.InsertOneAsync(transaction, new InvoiceBatchReceipt
                {
                    Id = receiptId, TenantId = _tenantId, PayloadHash = payloadHash, Invoices = documents
                }, cancellationToken: token);
                await _invoices.InsertManyAsync(transaction, documents, cancellationToken: token);
                return documents.Select(ToDomain).ToList();
            }, cancellationToken: cancellationToken);
            return result;
        }
        catch (MongoCommandException exception) when (exception.Code == 20 || exception.Code == 303)
        {
            throw new InvoiceTransactionUnavailableException(exception);
        }
        catch (NotSupportedException exception)
        {
            throw new InvoiceTransactionUnavailableException(exception);
        }
    }

    public async Task<IReadOnlyCollection<Invoice>> ListInvoicesAsync(
        InvoiceStatus? status,
        string? search,
        CancellationToken cancellationToken)
    {
        var builder = Builders<InvoiceDocument>.Filter;
        var filter = builder.Eq(item => item.TenantId, _tenantId);
        if (status.HasValue) filter &= builder.Eq(item => item.Status, status.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var pattern = System.Text.RegularExpressions.Regex.Escape(search.Trim());
            var regex = new BsonRegularExpression(pattern, "i");
            filter &= builder.Or(builder.Regex(item => item.Description, regex), builder.Regex(item => item.CustomerName, regex));
        }

        var documents = await _invoices.Find(filter)
            .SortBy(item => item.DueAt)
            .ToListAsync(cancellationToken);
        return documents.Select(ToDomain).ToArray();
    }

    public async Task<Invoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken)
    {
        if (!ObjectId.TryParse(id, out _)) return null;
        var document = await _invoices.Find(item => item.TenantId == _tenantId && item.Id == id)
            .FirstOrDefaultAsync(cancellationToken);
        return document is null ? null : ToDomain(document);
    }

    public Task ReplaceInvoiceAsync(Invoice invoice, CancellationToken cancellationToken) =>
        _invoices.ReplaceOneAsync(
            item => item.TenantId == _tenantId && item.Id == invoice.Id,
            ToDocument(invoice),
            cancellationToken: cancellationToken);

    public async Task<IReadOnlyCollection<Invoice>> ListUnreadInvoiceNotificationsAsync(
        DateTime dueThroughUtc,
        CancellationToken cancellationToken)
    {
        var documents = await _invoices.Find(item =>
                item.TenantId == _tenantId &&
                item.Status == InvoiceStatus.Pending &&
                item.NotificationReadAt == null &&
                item.DueAt <= dueThroughUtc)
            .SortBy(item => item.DueAt)
            .ToListAsync(cancellationToken);
        return documents.Select(ToDomain).ToArray();
    }

    public async Task<decimal> SumConfirmedEntriesAsync(
        FinancialEntryType type,
        DateTime fromUtc,
        DateTime toUtc,
        CancellationToken cancellationToken)
    {
        var amounts = await _entries.Find(item =>
                item.TenantId == _tenantId &&
                item.Type == type &&
                item.Status == FinancialEntryStatus.Confirmed &&
                item.OccurredAt >= fromUtc && item.OccurredAt < toUtc)
            .Project(item => item.Amount)
            .ToListAsync(cancellationToken);
        return amounts.Sum();
    }

    public async Task<(long Count, decimal Amount)> GetPendingInvoicesAsync(CancellationToken cancellationToken)
    {
        var amounts = await _invoices.Find(item => item.TenantId == _tenantId && item.Status == InvoiceStatus.Pending)
            .Project(item => item.Amount)
            .ToListAsync(cancellationToken);
        return (amounts.Count, amounts.Sum());
    }

    private static FinancialEntryDocument ToDocument(FinancialEntry value) => new()
    {
        Id = value.Id,
        TenantId = value.TenantId,
        Type = value.Type,
        Status = value.Status,
        Amount = value.Amount,
        Description = value.Description,
        Kind = value.Kind,
        PaymentMethod = value.PaymentMethod,
        Counterparty = value.Counterparty,
        Category = value.Category,
        Notes = value.Notes,
        InstallmentNumber = value.InstallmentNumber,
        InstallmentCount = value.InstallmentCount,
        InstallmentGroupId = value.InstallmentGroupId,
        OccurredAt = value.OccurredAt,
        CreatedAt = value.CreatedAt,
        UpdatedAt = value.UpdatedAt
    };

    private static FinancialEntry ToDomain(FinancialEntryDocument value) => new()
    {
        Id = value.Id,
        TenantId = value.TenantId,
        Type = value.Type,
        Status = value.Status,
        Amount = value.Amount,
        Description = value.Description,
        Kind = value.Kind,
        PaymentMethod = value.PaymentMethod,
        Counterparty = value.Counterparty,
        Category = value.Category,
        Notes = value.Notes,
        InstallmentNumber = value.InstallmentNumber,
        InstallmentCount = value.InstallmentCount,
        InstallmentGroupId = value.InstallmentGroupId,
        OccurredAt = value.OccurredAt,
        CreatedAt = value.CreatedAt,
        UpdatedAt = value.UpdatedAt
    };

    private static InvoiceDocument ToDocument(Invoice value) => new()
    {
        Id = value.Id,
        TenantId = value.TenantId,
        Description = value.Description,
        CustomerName = value.CustomerName,
        PaymentMethod = value.PaymentMethod,
        InstallmentNumber = value.InstallmentNumber,
        InstallmentCount = value.InstallmentCount,
        InstallmentGroupId = value.InstallmentGroupId,
        Amount = value.Amount,
        DueAt = value.DueAt,
        Status = value.Status,
        NotificationReadAt = value.NotificationReadAt,
        CreatedAt = value.CreatedAt,
        UpdatedAt = value.UpdatedAt
    };

    private static Invoice ToDomain(InvoiceDocument value) => new()
    {
        Id = value.Id,
        TenantId = value.TenantId,
        Description = value.Description,
        CustomerName = value.CustomerName,
        PaymentMethod = value.PaymentMethod,
        InstallmentNumber = value.InstallmentNumber,
        InstallmentCount = value.InstallmentCount,
        InstallmentGroupId = value.InstallmentGroupId,
        Amount = value.Amount,
        DueAt = value.DueAt,
        Status = value.Status,
        NotificationReadAt = value.NotificationReadAt,
        CreatedAt = value.CreatedAt,
        UpdatedAt = value.UpdatedAt
    };

    internal sealed class FinancialEntryDocument
    {
        [BsonId, BsonRepresentation(BsonType.ObjectId)] public string? Id { get; set; }
        [BsonElement("tenantId")] public string TenantId { get; set; } = string.Empty;
        [BsonRepresentation(BsonType.String)] public FinancialEntryType Type { get; set; }
        [BsonRepresentation(BsonType.String)] public FinancialEntryStatus Status { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Amount { get; set; }
        public string Description { get; set; } = string.Empty;
        [BsonRepresentation(BsonType.String)] public FinancialEntryKind Kind { get; set; }
        [BsonRepresentation(BsonType.String)] public PaymentMethod PaymentMethod { get; set; }
        public string? Counterparty { get; set; }
        public string? Category { get; set; }
        public string? Notes { get; set; }
        public int? InstallmentNumber { get; set; }
        public int? InstallmentCount { get; set; }
        public string? InstallmentGroupId { get; set; }
        public DateTime OccurredAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    internal sealed class InvoiceDocument
    {
        [BsonId, BsonRepresentation(BsonType.ObjectId)] public string? Id { get; set; }
        [BsonElement("tenantId")] public string TenantId { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string? CustomerName { get; set; }
        [BsonRepresentation(BsonType.String)] public PaymentMethod PaymentMethod { get; set; }
        public int InstallmentNumber { get; set; } = 1;
        public int InstallmentCount { get; set; } = 1;
        public string? InstallmentGroupId { get; set; }
        [BsonRepresentation(BsonType.Decimal128)] public decimal Amount { get; set; }
        public DateTime DueAt { get; set; }
        [BsonRepresentation(BsonType.String)] public InvoiceStatus Status { get; set; }
        public DateTime? NotificationReadAt { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime UpdatedAt { get; set; }
    }

    internal sealed class InvoiceBatchReceipt
    {
        [BsonId] public string Id { get; set; } = string.Empty;
        [BsonElement("tenantId")] public string TenantId { get; set; } = string.Empty;
        public string PayloadHash { get; set; } = string.Empty;
        public List<InvoiceDocument> Invoices { get; set; } = [];
    }

    internal sealed class FinancialEntryOperationReceipt
    {
        [BsonId] public string Id { get; set; } = string.Empty;
        [BsonElement("tenantId")] public string TenantId { get; set; } = string.Empty;
        public string PayloadHash { get; set; } = string.Empty;
        [BsonElement("entryId")] public string EntryId { get; set; } = string.Empty;
    }
}
