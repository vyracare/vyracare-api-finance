const crypto = require('node:crypto');
const key = 'synthetic-finance-atomic-never-use-for-real';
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
  return {status:response.status,body:text ? JSON.parse(text) : null};
}
async function lookup(tenant, operationId, role = 'Owner') {
  const response = await fetch(`http://127.0.0.1:51904/api/finance/invoices/operations/${operationId}`,
    {headers:{authorization:`Bearer ${token(tenant, role)}`}});
  const text = await response.text();
  return {status:response.status,body:text ? JSON.parse(text) : null,cache:response.headers.get('cache-control')};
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
    const response = await fetch('http://127.0.0.1:51904/api/finance/invoices', {headers:{authorization:`Bearer ${token('synthetic-a')}`}});
    const existing = await response.json();
    assert(response.status===200 && Array.isArray(existing) && existing.length===0, 'unsupported transaction persisted invoices');
    console.log('Unsupported transaction failed closed without invoices');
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
  const legacy = await request('synthetic-a',null,body);
  assert(legacy.status===201 && legacy.body.length===3, 'legacy compatibility');
  console.log('Synthetic atomic invoice HTTP smoke passed');
})().catch(error=>{console.error(error.message);process.exitCode=1;});
