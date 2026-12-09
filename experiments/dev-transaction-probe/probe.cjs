const { execFileSync } = require('node:child_process');
const { randomBytes } = require('node:crypto');
const { MongoClient } = require('mongodb');

if (process.argv.length !== 4 || process.argv[2] !== '--dev-only' || process.argv[3] !== '--execute') throw new Error('Explicit --dev-only --execute is required');
const aws = 'aws';
const call = args => JSON.parse(execFileSync(aws, args, { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] }));
const runId = randomBytes(16).toString('hex');
const names = [`_vyracare_probe_${runId}_receipts`, `_vyracare_probe_${runId}_invoices`];
const created = [];
let client, db;
let completed = false;
let cleanupFailed = false;
let stage = 'setup';
const info = async name => (await db.listCollections({ name }, { nameOnly: false }).toArray())[0] || null;
(async () => {
  try {
    const identity = call(['sts','get-caller-identity']);
    if (identity.Account !== '510253726006') throw new Error('Unexpected AWS account');
    const config = call(['lambda','get-function-configuration','--region','us-east-1','--function-name','vyracare-api-finance-dev']);
    const database = config.Environment.Variables.Mongo__Database;
    if (!database || !/(^|_)dev$/i.test(database)) throw new Error('Unexpected non-development database');
    let name = config.Environment.Variables.MONGO_PARAMETER_NAME;
    if (name.includes('/') && !name.startsWith('/')) name = '/' + name;
    const secret = call(['ssm','get-parameter','--region','us-east-1','--name',name,'--with-decryption']).Parameter.Value;
    let uri = secret;
    try { uri = JSON.parse(secret).ConnectionString || secret; } catch {}
    client = new MongoClient(uri, { serverSelectionTimeoutMS: 10000, connectTimeoutMS: 10000, appName: 'vyracare-isolated-dev-transaction-test' });
    await client.connect();
    db = client.db(database);
    stage = 'create-isolated-collections';
    for (const collectionName of names) {
      if (!/^_vyracare_probe_[0-9a-f]{32}_(receipts|invoices)$/.test(collectionName) || await info(collectionName)) throw new Error('Unsafe collection name or pre-existing resource');
      await db.createCollection(collectionName);
      const entry = { name: collectionName, uuid: null };
      created.push(entry);
      const metadata = await info(collectionName);
      if (!metadata?.info?.uuid) throw new Error('Collection identity unavailable');
      entry.uuid = metadata.info.uuid.toString('hex');
    }
    const receipts = db.collection(names[0]);
    const invoices = db.collection(names[1]);
    const session = client.startSession();
    try {
      stage = 'abort-transaction';
      session.startTransaction({ readConcern: { level: 'snapshot' }, writeConcern: { w: 'majority' } });
      await receipts.insertOne({ _id: 'aborted', runId }, { session });
      await invoices.insertMany([{ _id: 'aborted-1', runId }, { _id: 'aborted-2', runId }], { session });
      await session.abortTransaction();
      if (await receipts.countDocuments({}) !== 0 || await invoices.countDocuments({}) !== 0) throw new Error('Abort verification failed');
      stage = 'commit-transaction';
      await session.withTransaction(async () => {
        await receipts.insertOne({ _id: 'confirmed', runId }, { session });
        await invoices.insertMany([{ _id: 'confirmed-1', runId }, { _id: 'confirmed-2', runId }], { session });
      }, { readConcern: { level: 'snapshot' }, writeConcern: { w: 'majority' } });
      if (await receipts.countDocuments({ runId }) !== 1 || await invoices.countDocuments({ runId }) !== 2) throw new Error('Commit verification failed');
      completed = true;
    } finally { await session.endSession(); }
  } catch (error) {
    process.stderr.write(JSON.stringify({ status: 'failed', stage, category: error?.name || 'Error', code: typeof error?.code === 'number' || typeof error?.code === 'string' ? error.code : null }) + '\n');
    process.exitCode = 1;
  } finally {
    for (const entry of created.reverse()) {
      try {
        if (!entry.uuid || !names.includes(entry.name) || !/^_vyracare_probe_[0-9a-f]{32}_(receipts|invoices)$/.test(entry.name)) throw new Error('No verified identity');
        const current = await info(entry.name);
        if (!current || current.info?.uuid?.toString('hex') !== entry.uuid) throw new Error('Resource identity changed');
        if (await db.collection(entry.name).countDocuments({ runId: { $ne: runId } }) !== 0) throw new Error('Unexpected documents');
        await db.collection(entry.name).drop();
        if (await info(entry.name)) throw new Error('Resource still exists');
      } catch {
        cleanupFailed = true;
        process.stderr.write(JSON.stringify({ status: 'cleanup-unconfirmed', syntheticCollection: entry.name }) + '\n');
        process.exitCode = 1;
      }
    }
    if (client) await client.close();
    if (completed && !cleanupFailed) process.stdout.write(JSON.stringify({ environment: 'dev', isolatedCollections: 2, rollbackVerified: true, majorityCommitVerified: true, cleanupVerified: true }) + '\n');
  }
})();
