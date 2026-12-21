using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Vyracare.Api.Finance.Common.Configuration;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance;
using Vyracare.Api.Finance.Features.Finance.Shared.Domain;
using Vyracare.Api.Finance.Features.Finance.Shared.Ports;
using Xunit;

namespace Vyracare.Api.Finance.Tests;

public sealed class FinanceServiceTests
{
    [Fact]
    public async Task DashboardSummaryCalculatesAmountsAndMonthlyVariation()
    {
        var repository = new FakeFinanceRepository
        {
            Revenue = 112m,
            PreviousRevenue = 100m,
            Expenses = 94m,
            PreviousExpenses = 100m,
            PendingInvoices = (8, 9600m)
        };
        var service = new FinanceService(repository, Options.Create(new FinanceOptions { TimeZone = "America/Sao_Paulo" }));

        var result = await service.GetDashboardSummaryAsync(new DateOnly(2026, 9, 1), CancellationToken.None);

        Assert.Equal(12m, result.ConfirmedRevenue.ChangePercentage);
        Assert.Equal(-6m, result.OperatingExpenses.ChangePercentage);
        Assert.Equal(8, result.PendingInvoices.Count);
        Assert.Equal(9600m, result.PendingInvoices.Amount);
    }

    [Fact]
    public async Task CreateEntryRejectsNonPositiveAmount()
    {
        var service = new FinanceService(new FakeFinanceRepository(), Options.Create(new FinanceOptions()));
        var request = new CreateFinancialEntryRequest(FinancialEntryType.Revenue, FinancialEntryStatus.Confirmed, 0, "Receita", DateTime.UtcNow);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateEntryAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task CreateEntryRejectsCategoryThatDoesNotMatchMovementType()
    {
        var service = new FinanceService(new FakeFinanceRepository(), Options.Create(new FinanceOptions()));
        var request = new CreateFinancialEntryRequest(FinancialEntryType.Revenue, FinancialEntryStatus.Confirmed, 10, "Pro-labore", DateTime.UtcNow, FinancialEntryKind.ProLabore);
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateEntryAsync(request, CancellationToken.None));
    }

    [Fact]
    public async Task IdempotentEntryReplayReturnsOriginalEntryAndRejectsChangedPayload()
    {
        var service = new FinanceService(new FakeFinanceRepository(), Options.Create(new FinanceOptions()));
        var atomicRepository = new FakeAtomicFinancialEntryRepository();
        var operationId = Guid.NewGuid();
        var request = new CreateFinancialEntryRequest(FinancialEntryType.Revenue, FinancialEntryStatus.Confirmed,
            25m, " Pix recebido ", DateTime.SpecifyKind(new DateTime(2026, 12, 21, 12, 0, 0), DateTimeKind.Utc),
            FinancialEntryKind.ClientReceipt, PaymentMethod.Pix, " Ana ");

        var created = await service.CreateEntryAsync(request, operationId, atomicRepository, CancellationToken.None);
        var replay = await service.CreateEntryAsync(request with { Description = "Pix recebido", Counterparty = "Ana" },
            operationId, atomicRepository, CancellationToken.None);
        var reconciled = await service.FindEntryOperationAsync(operationId, atomicRepository, CancellationToken.None);

        Assert.Equal(created.Id, replay.Id);
        Assert.Equal(created.Id, reconciled?.Id);
        Assert.Single(atomicRepository.SavedEntries);
        await Assert.ThrowsAsync<FinancialEntryOperationConflictException>(() => service.CreateEntryAsync(
            request with { Amount = 26m }, operationId, atomicRepository, CancellationToken.None));
        Assert.Single(atomicRepository.SavedEntries);
    }

    [Fact]
    public async Task LostCreateResponseCanBeReconciledAndRetriedWithoutDuplicateEntry()
    {
        var service = new FinanceService(new FakeFinanceRepository(), Options.Create(new FinanceOptions()));
        var atomicRepository = new FakeAtomicFinancialEntryRepository();
        var controller = new FinanceController
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var operationId = Guid.NewGuid();
        var request = new CreateFinancialEntryRequest(FinancialEntryType.Expense, FinancialEntryStatus.Confirmed,
            18m, "Compra Pix", DateTime.UtcNow, FinancialEntryKind.ProductPurchase, PaymentMethod.Pix);

        // The first response is deliberately discarded to model a client-side connection loss.
        await controller.CreateEntry(request, service, atomicRepository, operationId.ToString("D"), "2",
            Options.Create(new FinanceOptions()), new TestTenantContext("synthetic-tenant"), CancellationToken.None);
        var lookup = await controller.FindEntryOperation(operationId.ToString("D"), service, atomicRepository, CancellationToken.None);
        var retry = await controller.CreateEntry(request, service, atomicRepository, operationId.ToString("D"), "2",
            Options.Create(new FinanceOptions()), new TestTenantContext("synthetic-tenant"), CancellationToken.None);

        var reconciled = Assert.IsType<FinancialEntryResponse>(Assert.IsType<OkObjectResult>(lookup).Value);
        var replayed = Assert.IsType<FinancialEntryResponse>(Assert.IsType<CreatedResult>(retry).Value);
        Assert.Equal(reconciled.Id, replayed.Id);
        Assert.Single(atomicRepository.SavedEntries);
    }

    [Fact]
    public void EntryFingerprintNormalizesWhitespaceAndUtcDateTimeKind()
    {
        var timestamp = new DateTime(2026, 12, 21, 15, 0, 0, DateTimeKind.Utc);
        var first = new CreateFinancialEntryRequest(FinancialEntryType.Revenue, FinancialEntryStatus.Confirmed,
            10m, "Receita", timestamp, FinancialEntryKind.ClientReceipt, PaymentMethod.Pix, "Ana");
        var second = first with
        {
            Description = " Receita ",
            Counterparty = " Ana ",
            OccurredAt = DateTime.SpecifyKind(timestamp, DateTimeKind.Unspecified)
        };

        Assert.Equal(FinancialEntryRequestFingerprint.Calculate(first), FinancialEntryRequestFingerprint.Calculate(second));
    }

    [Fact]
    public async Task CreateInvoiceSplitsTotalIntoMonthlyInstallmentsWithoutLosingCents()
    {
        var repository = new FakeFinanceRepository();
        var atomicRepository = new FakeAtomicInvoiceRepository();
        var service = new FinanceService(repository, Options.Create(new FinanceOptions()));
        var dueAt = new DateTime(2026, 11, 15, 12, 0, 0, DateTimeKind.Utc);

        var result = await service.CreateInvoiceAsync(
            new CreateInvoiceRequest("Tratamento", 100, dueAt, "Ana", PaymentMethod.Pix, 3),
            Guid.NewGuid(), atomicRepository, CancellationToken.None);

        Assert.Equal(3, result.Count);
        Assert.Equal(100, result.Sum(item => item.Amount));
        Assert.Equal(new[] { 33.33m, 33.33m, 33.34m }, result.Select(item => item.Amount));
        Assert.Equal(new[] { dueAt, dueAt.AddMonths(1), dueAt.AddMonths(2) }, result.Select(item => item.DueAt));
        Assert.Single(result.Select(item => item.InstallmentGroupId).Distinct());
    }

    [Fact]
    public async Task InvoiceTransactionFailureLeavesNoPersistedInstallments()
    {
        var repository = new FakeFinanceRepository();
        var atomicRepository = new FakeAtomicInvoiceRepository { FailBeforeCommit = true };
        var service = new FinanceService(repository, Options.Create(new FinanceOptions()));
        var request = new CreateInvoiceRequest("Synthetic", 100m, DateTime.UtcNow, "Synthetic", PaymentMethod.Pix, 3);

        await Assert.ThrowsAsync<InvoiceTransactionUnavailableException>(() =>
            service.CreateInvoiceAsync(request, Guid.NewGuid(), atomicRepository, CancellationToken.None));

        Assert.Empty(atomicRepository.SavedInvoices);
        Assert.Equal(0, atomicRepository.ReceiptCount);
    }

    private sealed class FakeFinanceRepository : IFinanceRepository
    {
        private int _revenueCalls;
        private int _expenseCalls;
        public decimal Revenue { get; init; }
        public decimal PreviousRevenue { get; init; }
        public decimal Expenses { get; init; }
        public decimal PreviousExpenses { get; init; }
        public (long Count, decimal Amount) PendingInvoices { get; init; }
        public Task<FinancialEntry> AddEntryAsync(FinancialEntry entry, CancellationToken cancellationToken) => Task.FromResult(entry);
        public Task<IReadOnlyCollection<FinancialEntry>> ListEntriesAsync(DateTime fromUtc, DateTime toUtc, FinancialEntryType? type, FinancialEntryStatus? status, FinancialEntryKind? kind, string? search, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<FinancialEntry>>([]);
        public Task<FinancialEntry?> GetEntryAsync(string id, CancellationToken cancellationToken) => Task.FromResult<FinancialEntry?>(null);
        public Task ReplaceEntryAsync(FinancialEntry entry, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyCollection<Invoice>> ListInvoicesAsync(InvoiceStatus? status, string? search, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<Invoice>>([]);
        public Task<Invoice?> GetInvoiceAsync(string id, CancellationToken cancellationToken) => Task.FromResult<Invoice?>(null);
        public Task ReplaceInvoiceAsync(Invoice invoice, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<IReadOnlyCollection<Invoice>> ListUnreadInvoiceNotificationsAsync(DateTime dueThroughUtc, CancellationToken cancellationToken) => Task.FromResult<IReadOnlyCollection<Invoice>>([]);
        public Task<decimal> SumConfirmedEntriesAsync(FinancialEntryType type, DateTime fromUtc, DateTime toUtc, CancellationToken cancellationToken)
        {
            if (type == FinancialEntryType.Revenue) return Task.FromResult(_revenueCalls++ == 0 ? Revenue : PreviousRevenue);
            return Task.FromResult(_expenseCalls++ == 0 ? Expenses : PreviousExpenses);
        }
        public Task<(long Count, decimal Amount)> GetPendingInvoicesAsync(CancellationToken cancellationToken) => Task.FromResult(PendingInvoices);
    }

    private sealed class FakeAtomicInvoiceRepository : IAtomicInvoiceRepository
    {
        public bool FailBeforeCommit { get; init; }
        public int ReceiptCount { get; private set; }
        public List<Invoice> SavedInvoices { get; } = [];

        public Task<IReadOnlyList<Invoice>?> FindAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<Invoice>?>(null);

        public Task<IReadOnlyList<Invoice>> CreateAsync(Guid operationId, string payloadHash,
            IReadOnlyList<Invoice> invoices, CancellationToken cancellationToken)
        {
            if (FailBeforeCommit)
                throw new InvoiceTransactionUnavailableException(new InvalidOperationException("Synthetic transaction failure"));

            var created = invoices.Select(invoice =>
            {
                invoice.Id = Guid.NewGuid().ToString("N");
                return invoice;
            }).ToArray();
            SavedInvoices.AddRange(created);
            ReceiptCount++;
            return Task.FromResult<IReadOnlyList<Invoice>>(created);
        }
    }

    private sealed record TestTenantContext(string TenantId) : ITenantContext
    {
        public string MembershipId => "test-membership";
        public string Role => "Owner";
    }

    private sealed class FakeAtomicFinancialEntryRepository : IAtomicFinancialEntryRepository
    {
        private readonly Dictionary<Guid, (string Hash, FinancialEntry Entry)> _receipts = [];
        public IReadOnlyCollection<FinancialEntry> SavedEntries => _receipts.Values.Select(value => value.Entry).ToArray();

        public Task<FinancialEntry?> FindEntryOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
            Task.FromResult(_receipts.TryGetValue(operationId, out var receipt) ? receipt.Entry : null);

        public Task<FinancialEntry> CreateAsync(Guid operationId, string payloadHash,
            FinancialEntry entry, CancellationToken cancellationToken)
        {
            if (_receipts.TryGetValue(operationId, out var previous))
            {
                if (!string.Equals(previous.Hash, payloadHash, StringComparison.Ordinal))
                    throw new FinancialEntryOperationConflictException();
                return Task.FromResult(previous.Entry);
            }

            entry.Id = Guid.NewGuid().ToString("N");
            entry.TenantId = "synthetic-tenant";
            _receipts.Add(operationId, (payloadHash, entry));
            return Task.FromResult(entry);
        }
    }
}
