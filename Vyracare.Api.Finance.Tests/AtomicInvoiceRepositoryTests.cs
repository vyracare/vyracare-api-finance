using MongoDB.Bson;
using MongoDB.Driver;
using MongoDB.Driver.Core.Events;
using Vyracare.Api.Finance.Common.Tenancy;
using Vyracare.Api.Finance.Features.Finance.Shared.Domain;
using Vyracare.Api.Finance.Features.Finance.Shared.Ports;
using Vyracare.Api.Finance.Infrastructure.Persistence;
using Xunit;

namespace Vyracare.Api.Finance.Tests;

public sealed class ReplicaSetFactAttribute : FactAttribute
{
    public ReplicaSetFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI")))
            Skip = "Requires a disposable MongoDB replica set via SYNTHETIC_MONGO_URI.";
    }
}

// Failpoints affect the entire server; only the dedicated loopback replica set is accepted.
public sealed class CommitFailpointFactAttribute : FactAttribute
{
    public CommitFailpointFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_FAILPOINTS") != "1" ||
            Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_FAILPOINT_URI") != "mongodb://127.0.0.1:27019/?directConnection=true")
            Skip = "Requires the dedicated disposable MongoDB failpoint server.";
    }
}
// The proxy is permitted only on the dedicated loopback test port and test database.
public sealed class CommitReplyDropFactAttribute : FactAttribute
{
    public CommitReplyDropFactAttribute()
    {
        var database = Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_DB") ?? string.Empty;
        if (Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_ENABLED") != "1" ||
            Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_URI") != "mongodb://127.0.0.1:27020/?directConnection=true" ||
            !System.Text.RegularExpressions.Regex.IsMatch(database, "^atomic_proxy_[0-9a-f]{32}$"))
            Skip = "Requires the dedicated disposable MongoDB response-loss proxy.";
    }
}
public sealed class AtomicInvoiceRepositoryTests
{
    private sealed class Tenant(string id) : ITenantContext
    {
        public string TenantId => id;
        public string MembershipId => "synthetic-member";
        public string Role => "Owner";
    }

    private static List<Invoice> Batch() => [
        new() { Description = "synthetic 1", Amount = 33.33m },
        new() { Description = "synthetic 2", Amount = 33.33m },
        new() { Description = "synthetic 3", Amount = 33.35m }];

    private static FinancialEntry Entry(string description = "synthetic entry") => new()
    {
        Type = FinancialEntryType.Expense,
        Status = FinancialEntryStatus.Confirmed,
        Kind = FinancialEntryKind.ProductPurchase,
        PaymentMethod = PaymentMethod.Pix,
        Amount = 42.50m,
        Description = description,
        OccurredAt = DateTime.UtcNow,
        CreatedAt = DateTime.UtcNow,
        UpdatedAt = DateTime.UtcNow
    };

    [ReplicaSetFact]
    public async Task EntryReplayConflictAndLookupAreAtomicAndTenantScoped()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI"));
        var name = "atomic_entry_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("financial_entries");
            await database.CreateCollectionAsync("financial_entry_operation_receipts");
            var first = new MongoFinanceRepository(database, new Tenant("a"));
            var second = new MongoFinanceRepository(database, new Tenant("b"));
            var key = Guid.NewGuid();
            var created = await first.CreateAsync(key, new string('a', 64), Entry(), CancellationToken.None);
            var replay = await first.CreateAsync(key, new string('a', 64), Entry(), CancellationToken.None);

            Assert.Equal(created.Id, replay.Id);
            Assert.Equal(created.Id, (await first.FindEntryOperationAsync(key, CancellationToken.None))?.Id);
            Assert.Null(await second.FindEntryOperationAsync(key, CancellationToken.None));
            await Assert.ThrowsAsync<FinancialEntryOperationConflictException>(() =>
                first.CreateAsync(key, new string('b', 64), Entry(), CancellationToken.None));
            var tenantBEntry = await second.CreateAsync(key, new string('b', 64), Entry("tenant b"), CancellationToken.None);
            Assert.NotEqual(created.Id, tenantBEntry.Id);
            Assert.Equal(2, await database.GetCollection<BsonDocument>("financial_entries")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(2, await database.GetCollection<BsonDocument>("financial_entry_operation_receipts")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            var receipt = await database.GetCollection<BsonDocument>("financial_entry_operation_receipts")
                .Find(FilterDefinition<BsonDocument>.Empty).FirstAsync();
            Assert.True(receipt.Contains("entryId"));
            Assert.False(receipt.Contains("entry"));
            Assert.False(receipt.Contains("description"));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [ReplicaSetFact]
    public async Task FailedEntryTransactionRollsBackReceiptAndCanBeRetried()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI"));
        var name = "atomic_entry_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("financial_entries");
            await database.CreateCollectionAsync("financial_entry_operation_receipts");
            var repository = new MongoFinanceRepository(database, new Tenant("a"));
            var existingId = ObjectId.GenerateNewId().ToString();
            await database.GetCollection<BsonDocument>("financial_entries").InsertOneAsync(new BsonDocument
            {
                { "_id", ObjectId.Parse(existingId) },
                { "tenantId", "a" },
                { "type", "Expense" },
                { "status", "Confirmed" },
                { "amount", new MongoDB.Bson.BsonDecimal128(10m) },
                { "description", "pre-existing" },
                { "kind", "ProductPurchase" },
                { "paymentMethod", "Pix" },
                { "occurredAt", DateTime.UtcNow },
                { "createdAt", DateTime.UtcNow },
                { "updatedAt", DateTime.UtcNow }
            });

            var key = Guid.NewGuid();
            var collision = Entry();
            collision.Id = existingId;
            await Assert.ThrowsAnyAsync<Exception>(() => repository.CreateAsync(key, new string('a', 64), collision, CancellationToken.None));
            Assert.Equal(0, await database.GetCollection<BsonDocument>("financial_entry_operation_receipts")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));

            var created = await repository.CreateAsync(key, new string('a', 64), Entry(), CancellationToken.None);
            Assert.NotNull(created.Id);
            Assert.Equal(2, await database.GetCollection<BsonDocument>("financial_entries")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(1, await database.GetCollection<BsonDocument>("financial_entry_operation_receipts")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [ReplicaSetFact]
    public async Task ReplayAndPayloadConflictAreScopedToTenant()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI"));
        var name = "atomic_invoice_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("invoices");
            await database.CreateCollectionAsync("invoice_batch_receipts");
            var first = new MongoFinanceRepository(database, new Tenant("a"));
            var second = new MongoFinanceRepository(database, new Tenant("b"));
            var key = Guid.NewGuid();
            var created = await first.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            var replay = await first.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            Assert.Equal(created.Select(x => x.Id), replay.Select(x => x.Id));
            await Assert.ThrowsAsync<InvoiceOperationConflictException>(() => first.CreateAsync(key, new string('b', 64), Batch(), CancellationToken.None));
            await second.CreateAsync(key, new string('b', 64), Batch(), CancellationToken.None);
            Assert.Equal(3, (await first.ListInvoicesAsync(null, null, CancellationToken.None)).Count);
            Assert.Equal(3, (await second.ListInvoicesAsync(null, null, CancellationToken.None)).Count);
            Assert.Equal(100.01m, created.Sum(x => x.Amount));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [ReplicaSetFact]
    public async Task FailedBatchRollsBackReceiptAndEveryInvoice()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI"));
        var name = "atomic_invoice_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        try
        {
            // Collections exist before the transaction; duplicate IDs fail its batch insert.
            await database.CreateCollectionAsync("invoices");
            await database.CreateCollectionAsync("invoice_batch_receipts");
            var repository = new MongoFinanceRepository(database, new Tenant("a"));
            var invoices = Batch();
            invoices[0].Id = invoices[1].Id = ObjectId.GenerateNewId().ToString();
            var key = Guid.NewGuid();
            await Assert.ThrowsAnyAsync<Exception>(() => repository.CreateAsync(key, new string('a', 64), invoices, CancellationToken.None));
            Assert.Equal(0, await database.GetCollection<BsonDocument>("invoices").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(0, await database.GetCollection<BsonDocument>("invoice_batch_receipts").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(3, (await repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None)).Count);
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [ReplicaSetFact]
    public async Task ConcurrentRequestsForSameOperationReturnOneBatch()
    {
        var client = new MongoClient(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_URI"));
        var name = "atomic_invoice_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("invoices");
            await database.CreateCollectionAsync("invoice_batch_receipts");
            var repository = new MongoFinanceRepository(database, new Tenant("a"));
            var key = Guid.NewGuid();
            var results = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None)));
            var expected = results[0].Select(item => item.Id).ToArray();
            Assert.All(results, result => Assert.Equal(expected, result.Select(item => item.Id)));
            Assert.Equal(3, await database.GetCollection<BsonDocument>("invoices").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(1, await database.GetCollection<BsonDocument>("invoice_batch_receipts").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [CommitFailpointFact]
    public async Task UnknownCommitResultIsRetriedWithoutDuplicatingBatch()
    {
        var settings = MongoClientSettings.FromConnectionString(Environment.GetEnvironmentVariable("SYNTHETIC_MONGO_FAILPOINT_URI"));
        var commitAttempts = 0;
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "commitTransaction") Interlocked.Increment(ref commitAttempts);
        });
        var client = new MongoClient(settings);
        var name = "atomic_failpoint_" + Guid.NewGuid().ToString("N");
        var database = client.GetDatabase(name);
        var admin = client.GetDatabase("admin");
        try
        {
            await database.CreateCollectionAsync("invoices");
            await database.CreateCollectionAsync("invoice_batch_receipts");
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument
            {
                { "configureFailPoint", "failCommand" },
                { "mode", new BsonDocument("times", 1) },
                { "data", new BsonDocument
                    {
                        { "failCommands", new BsonArray { "commitTransaction" } },
                        { "errorCode", 91 },
                        { "errorLabels", new BsonArray { "UnknownTransactionCommitResult" } }
                    }
                }
            });
            var repository = new MongoFinanceRepository(database, new Tenant("synthetic"));
            var key = Guid.NewGuid();
            var created = await repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            Assert.True(commitAttempts >= 2, "The injected commit failure must cause a retry.");
            var replay = await repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            Assert.Equal(created.Select(invoice => invoice.Id), replay.Select(invoice => invoice.Id));
            Assert.Equal(3, await database.GetCollection<BsonDocument>("invoices").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(1, await database.GetCollection<BsonDocument>("invoice_batch_receipts").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally
        {
            await admin.RunCommandAsync<BsonDocument>(new BsonDocument { { "configureFailPoint", "failCommand" }, { "mode", "off" } });
            await client.DropDatabaseAsync(name);
        }
    }

    [CommitReplyDropFact]
    public async Task CommittedBatchSurvivesLostCommitResponseWithoutDuplicates()
    {
        var settings = MongoClientSettings.FromConnectionString(Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_URI"));
        var commitAttempts = 0;
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "commitTransaction") Interlocked.Increment(ref commitAttempts);
        });
        var client = new MongoClient(settings);
        var name = Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_DB")!;
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("invoices");
            await database.CreateCollectionAsync("invoice_batch_receipts");
            var repository = new MongoFinanceRepository(database, new Tenant("synthetic"));
            var key = Guid.NewGuid();
            var created = await repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            Assert.True(commitAttempts >= 2, "The dropped commit response must cause a retry.");
            var replay = await repository.CreateAsync(key, new string('a', 64), Batch(), CancellationToken.None);
            Assert.Equal(created.Select(invoice => invoice.Id), replay.Select(invoice => invoice.Id));
            Assert.Equal(3, await database.GetCollection<BsonDocument>("invoices").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(1, await database.GetCollection<BsonDocument>("invoice_batch_receipts").CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally { await client.DropDatabaseAsync(name); }
    }

    [CommitReplyDropFact]
    public async Task CommittedEntrySurvivesLostCommitResponseWithoutDuplicates()
    {
        var settings = MongoClientSettings.FromConnectionString(Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_URI"));
        var commitAttempts = 0;
        settings.ClusterConfigurator = cluster => cluster.Subscribe<CommandStartedEvent>(command =>
        {
            if (command.CommandName == "commitTransaction") Interlocked.Increment(ref commitAttempts);
        });
        var client = new MongoClient(settings);
        var name = Environment.GetEnvironmentVariable("SYNTHETIC_PROXY_DB")!;
        var database = client.GetDatabase(name);
        try
        {
            await database.CreateCollectionAsync("financial_entries");
            await database.CreateCollectionAsync("financial_entry_operation_receipts");
            var repository = new MongoFinanceRepository(database, new Tenant("synthetic"));
            var key = Guid.NewGuid();
            var created = await repository.CreateAsync(key, new string('a', 64), Entry(), CancellationToken.None);
            Assert.True(commitAttempts >= 2, "The dropped commit response must cause a retry.");
            var replay = await repository.CreateAsync(key, new string('a', 64), Entry(), CancellationToken.None);
            Assert.Equal(created.Id, replay.Id);
            Assert.Equal(1, await database.GetCollection<BsonDocument>("financial_entries")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
            Assert.Equal(1, await database.GetCollection<BsonDocument>("financial_entry_operation_receipts")
                .CountDocumentsAsync(FilterDefinition<BsonDocument>.Empty));
        }
        finally { await client.DropDatabaseAsync(name); }
    }
}
