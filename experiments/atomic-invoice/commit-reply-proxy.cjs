const net = require('node:net');
const fs = require('node:fs');
const path = require('node:path');
const { createRequire } = require('node:module');
const { MongoClient, BSON } = createRequire(path.join(__dirname, '../dev-transaction-probe/package.json'))('mongodb');

// Test-only proxy: it accepts only loopback traffic and never connects to an external address.
const database = process.env.SYNTHETIC_PROXY_DB;
const root = path.resolve(process.env.RUNNER_TEMP || '');
const marker = path.resolve(process.env.SYNTHETIC_PROXY_MARKER || '');
const ready = path.resolve(process.env.SYNTHETIC_PROXY_READY || '');
if (!/^atomic_proxy_[0-9a-f]{32}$/.test(database || '') || !process.env.RUNNER_TEMP ||
    path.dirname(marker) !== root || path.dirname(ready) !== root || marker === ready ||
    fs.existsSync(marker) || fs.existsSync(ready)) throw Error('Invalid isolated proxy configuration');
const observer = new MongoClient('mongodb://127.0.0.1:27019/?directConnection=true', { serverSelectionTimeoutMS: 5000 });
let dropped = false;
let dropping = false;

function command(frame) {
  if (frame.length < 26 || frame.readInt32LE(12) !== 2013 || frame[20] !== 0) return null;
  const size = frame.readInt32LE(21);
  if (size < 5 || 21 + size > frame.length) return null;
  try { return BSON.deserialize(frame.subarray(21, 21 + size)); } catch { return null; }
}

function frames(socket, onFrame) {
  let buffer = Buffer.alloc(0);
  socket.on('data', chunk => {
    buffer = Buffer.concat([buffer, chunk]);
    while (buffer.length >= 16) {
      const size = buffer.readInt32LE(0);
      if (size < 16 || size > 64 * 1024 * 1024) { socket.destroy(); return; }
      if (buffer.length < size) return;
      const frame = buffer.subarray(0, size);
      buffer = buffer.subarray(size);
      if (onFrame(frame) === false) return;
    }
  });
}

const server = net.createServer(client => {
  const upstream = net.connect(27019, '127.0.0.1');
  const commits = new Set();
  client.on('error', () => upstream.destroy());
  upstream.on('error', () => client.destroy());
  client.on('close', () => upstream.destroy());
  upstream.on('close', () => client.destroy());
  frames(client, frame => {
    if (command(frame)?.commitTransaction === 1) commits.add(frame.readInt32LE(4));
    upstream.write(frame);
  });
  frames(upstream, frame => {
    const responseTo = frame.readInt32LE(8);
    const reply = command(frame);
    if (!dropped && !dropping && commits.has(responseTo) && reply?.ok === 1 && !reply.writeConcernError) {
      dropping = true;
      client.pause(); upstream.pause();
      (async () => {
        const db = observer.db(database);
        const receipts = await db.collection('invoice_batch_receipts').countDocuments({ tenantId: 'synthetic' });
        const invoices = await db.collection('invoices').countDocuments({ tenantId: 'synthetic' });
        if (receipts !== 1 || invoices !== 3) throw Error('Commit not observed before response loss');
        fs.writeFileSync(marker, JSON.stringify({ committedBeforeDrop: true, receipts, invoices }), { flag: 'wx' });
        dropped = true;
      })().catch(error => {
        process.stderr.write(`Synthetic proxy observation failed: ${error.name}\n`);
        process.exitCode = 1;
      }).finally(() => { upstream.destroy(); client.destroy(); });
      return false;
    }
    client.write(frame);
  });
});
server.on('error', error => { process.stderr.write(`Synthetic proxy error: ${error.name}\n`); process.exitCode = 1; });
server.listen(27020, '127.0.0.1', () => fs.writeFileSync(ready, 'ready', { flag: 'wx' }));
process.on('SIGTERM', () => { server.close(); void observer.close().finally(() => process.exit(process.exitCode || 0)); });
