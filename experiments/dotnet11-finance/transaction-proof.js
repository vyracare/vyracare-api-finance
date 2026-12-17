// Isolated MongoDB proof only: this is not the API implementation.
const database = db.getSiblingDB('synthetic_finance_transaction_proof');
database.invoices.drop();
database.requests.drop();
database.createCollection('invoices');
database.createCollection('requests');

function assert(condition, message) {
  if (!condition) throw new Error(message);
}

function createBatch(tenant, operation, fingerprint, injectFailure = false) {
  const session = db.getMongo().startSession();
  const scoped = session.getDatabase(database.getName());
  const key = `${tenant}:${operation}`;
  try {
    let result;
    session.withTransaction(() => {
      const existing = scoped.requests.findOne({_id:key});
      if (existing) {
        if (existing.fingerprint !== fingerprint) throw new Error('payload conflict');
        result = existing.ids;
        return;
      }
      const ids = [new ObjectId(), new ObjectId(), new ObjectId()];
      scoped.invoices.insertOne({_id:ids[0], tenant, cents:3333});
      if (injectFailure) throw new Error('synthetic failure');
      scoped.invoices.insertOne({_id:ids[1], tenant, cents:3333});
      scoped.invoices.insertOne({_id:ids[2], tenant, cents:3335});
      scoped.requests.insertOne({_id:key, tenant, fingerprint, ids});
      result = ids;
    });
    return result;
  } finally {
    session.endSession();
  }
}

try {
  try { createBatch('tenant-a', 'failure', 'same', true); throw new Error('failure was not injected'); }
  catch (error) { if (error.message !== 'synthetic failure') throw error; }
  assert(database.invoices.countDocuments({tenant:'tenant-a'}) === 0, 'partial invoices survived rollback');
  assert(database.requests.countDocuments({}) === 0, 'request survived rollback');

  const first = createBatch('tenant-a', 'operation', 'same');
  const retry = createBatch('tenant-a', 'operation', 'same');
  assert(first.map(String).join(',') === retry.map(String).join(','), 'retry returned different invoices');
  assert(database.invoices.countDocuments({tenant:'tenant-a'}) === 3, 'retry duplicated invoices');
  assert(database.invoices.find({tenant:'tenant-a'}).toArray().reduce((sum, item) => sum + item.cents, 0) === 10001, 'cents mismatch');
  try { createBatch('tenant-a', 'operation', 'different'); throw new Error('conflict not detected'); }
  catch (error) { if (error.message !== 'payload conflict') throw error; }
  createBatch('tenant-b', 'operation', 'different');
  assert(database.invoices.countDocuments({tenant:'tenant-b'}) === 3, 'tenant keys are not isolated');
  print('Synthetic transaction rollback and retry proof passed');
} finally {
  database.dropDatabase();
}
