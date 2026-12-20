const crypto = require('node:crypto');
const { execFileSync } = require('node:child_process');
const key = 'synthetic-finance-atomic-never-use-for-real';
const mongoContainer = 'synthetic-finance-atomic';
const mongoDatabase = 'synthetic_atomic_http';
function token(tenant, role = 'Owner') {
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
  const input = `${encode({alg:'HS256',typ:'JWT'})}.${encode({sub:'synthetic-user',iss:'synthetic',aud:'synthetic',exp:Math.floor(Date.now()/1000)+600,tenant_id:tenant,membership_id:'synthetic',tenant_role:role})}`;
  return `${input}.${crypto.createHmac('sha256',key).update(input).digest('base64url')}`;
}
async function request(tenant, operationId, body) {
  const headers = {'content-type':'application/json',authorization:`Bearer ${token(tenant)}`};
  if (operationId !== null) headers['idempotency-key'] = operationId;
  const response = await fetch('http://127.0.0.1:51904/api/finance/invoices', {method:'POST',headers,body:JSON.stringify(body)});
  const text = await response.text();
  return {status:response.status,body:parseBody(text)};
}
function parseBody(text) {
  if (!text) return null;
  try { return JSON.parse(text); } catch { return text; }
}
async function lookup(tenant, operationId, role = 'Owner') {
  const response = await fetch(`http://127.0.0.1:51904/api/finance/invoices/operations/${operationId}`,
    {headers:{authorization:`Bearer ${token(tenant, role)}`}});
  const text = await response.text();
  return {status:response.status,body:parseBody(text),cache:response.headers.get('cache-control')};
}
function mongoEval(script) {
  return execFileSync('docker', [
    'exec', mongoContainer, 'mongosh', '--quiet', '--eval', script
  ], {encoding:'utf8'}).trim();
}
function legacyMongoCounts(tenant) {
  return JSON.parse(mongoEval(`
    const financeDb = db.getSiblingDB('${mongoDatabase}');
    print(JSON.stringify({
      invoices: financeDb.invoices.countDocuments({tenantId:'${tenant}'}),
      receipts: financeDb.invoice_batch_receipts.countDocuments({tenantId:'${tenant}'})
    }));
  `));
}
(async () => {
  let ready = false;
  for (let i=0;i<40;i++) { try { await fetch('http://127.0.0.1:51904/health'); ready=true; break; } catch { await new Promise(r=>setTimeout(r,500)); } }
  if (!ready) throw Error('API did not start');
  const assert = (condition,label) => { if (!condition) throw Error(label); };
  const operationId = crypto.randomUUID();
  const body = {description:'Synthetic',amount:100.01,dueAt:'2026-12-15T12:00:00Z',customerName:'Synthetic',paymentMethod:'Pix',installmentCount:3};
  if (process.env.ATOMIC_EXPECT_UNAVAILABLE === '1') {
    const failed = await request('synthetic-a',operationId,body);
    assert(failed.status===503, `unsupported transactions: ${failed.status}`);
    const legacyFailed = await request('synthetic-v1',null,body);
    assert(legacyFailed.status===503, `legacy request without transactions: ${legacyFailed.status}`);
    for (const tenant of ['synthetic-a','synthetic-v1']) {
      const response = await fetch('http://127.0.0.1:51904/api/finance/invoices', {headers:{authorization:`Bearer ${token(tenant)}`}});
      const existing = await response.json();
      assert(response.status===200 && Array.isArray(existing) && existing.length===0,
        `unsupported transaction persisted invoices for ${tenant}`);
    }
    console.log('V1 and V2 requests fail closed without transactions and leave no invoices');
    return;
  }
  assert((await lookup('synthetic-a',operationId)).status===404, 'unknown operation');
  assert((await lookup('synthetic-a','invalid')).status===400, 'invalid operation lookup');
  const anonymous = await fetch(`http://127.0.0.1:51904/api/finance/invoices/operations/${operationId}`);
  assert(anonymous.status===401, 'anonymous lookup');
  assert((await lookup('synthetic-a',operationId,'Member')).status===403, 'member lookup');
  const concurrent = await Promise.all(Array.from({length:8},()=>request('synthetic-a',operationId,body)));
  assert(concurrent.every(item=>item.status===201 && item.body?.length===3), `concurrent status: ${concurrent.map(x=>x.status)}`);
  const ids = concurrent[0].body.map(item=>item.id).join(',');
  assert(concurrent.every(item=>item.body.map(invoice=>invoice.id).join(',')===ids), 'retry returned different invoices');
  const recovered = await lookup('synthetic-a',operationId);
  assert(recovered.status===200 && recovered.body.map(item=>item.id).join(',')===ids, 'committed operation lookup');
  assert(recovered.cache==='no-store', 'lookup cache policy');
  assert((await lookup('synthetic-b',operationId)).status===404, 'lookup tenant isolation');
  assert(concurrent[0].body.map(item=>Math.round(item.amount*100)).join(',')==='3333,3333,3335', 'installment cents');
  assert((await request('synthetic-a',operationId,{...body,amount:100.02})).status===409, 'different payload conflict');
  assert((await request('synthetic-a','invalid-key',body)).status===400, 'invalid key');
  const other = await request('synthetic-b',operationId,body);
  assert(other.status===201 && other.body.map(item=>item.id).join(',')!==ids, 'tenant key isolation');
  const legacyTenant = `synthetic-v1-${crypto.randomUUID()}`;
  mongoEval(`
    const result = db.getSiblingDB('${mongoDatabase}').runCommand({
      collMod:'invoices',
      validator:{$nor:[{tenantId:'${legacyTenant}',Description:'Synthetic (2/3)'}]}
    });
    if (result.ok !== 1) throw new Error('Could not install the synthetic installment validator');
    print(JSON.stringify({ok:result.ok}));
  `);
  let failedLegacy;
  try {
    failedLegacy = await request(legacyTenant,null,body);
    assert(failedLegacy.status===500, `legacy injected installment failure: ${failedLegacy.status}`);
    const afterFailure = legacyMongoCounts(legacyTenant);
    assert(afterFailure.invoices===0 && afterFailure.receipts===0,
      `V1 transaction must roll back invoices and receipt: ${JSON.stringify(afterFailure)}`);
  } finally {
    mongoEval(`
      const result = db.getSiblingDB('${mongoDatabase}').runCommand({collMod:'invoices',validator:{}});
      if (result.ok !== 1) throw new Error('Could not remove the synthetic installment validator');
      print(JSON.stringify({ok:result.ok}));
    `);
  }
  const legacy = await request(legacyTenant,null,body);
  assert(legacy.status===201 && legacy.body.length===3, 'V1 compatibility after transaction recovery');
  const afterLegacy = legacyMongoCounts(legacyTenant);
  assert(afterLegacy.invoices===3 && afterLegacy.receipts===1, 'V1 request commits one complete batch');
  const legacyRepeat = await request(legacyTenant,null,body);
  assert(legacyRepeat.status===201 && legacyRepeat.body.length===3, 'V1 retry remains accepted');
  const afterLegacyRepeat = legacyMongoCounts(legacyTenant);
  assert(afterLegacyRepeat.invoices===6 && afterLegacyRepeat.receipts===2, 'V1 has no stable retry key and creates a separate atomic batch');
  console.log('Synthetic invoice HTTP smoke passed; V1 transactions are atomic, while V1 retries without a stable key create a new batch');
})().catch(error=>{console.error(error.message);process.exitCode=1;});
