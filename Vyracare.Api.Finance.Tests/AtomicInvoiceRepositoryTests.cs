using MongoDB.Bson;
using MongoDB.Driver;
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
}
