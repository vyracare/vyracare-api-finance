const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const base = new URL('http://127.0.0.1:51904');
const key = 'synthetic-finance-atomic-never-use-for-real';
function token(role = 'Owner') {
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
  const input = `${encode({alg:'HS256',typ:'JWT'})}.${encode({sub:'synthetic-user',iss:'synthetic',aud:'synthetic',exp:Math.floor(Date.now()/1000)+600,tenant_id:'synthetic-gate',membership_id:'synthetic',tenant_role:role})}`;
  return `${input}.${crypto.createHmac('sha256',key).update(input).digest('base64url')}`;
}
async function call(method, path, headers = {}, body) {
  const url = new URL(path, base);
  if (url.hostname !== '127.0.0.1' || url.port !== '51904' || !url.pathname.startsWith('/api/finance/')) throw Error('Only synthetic loopback');
  const response = await fetch(url, {method,headers:{'content-type':'application/json',authorization:`Bearer ${token()}`,...headers},...(body ? {body:JSON.stringify(body)} : {}),signal:AbortSignal.timeout(10000)});
  const text = await response.text();
  return {status:response.status,body:text ? JSON.parse(text) : null};
}
(async () => {
  let ready = false;
  for (let i=0;i<40;i++) { try { if ((await fetch(new URL('/health',base))).ok) { ready=true; break; } } catch {} await new Promise(r=>setTimeout(r,500)); }
  assert.ok(ready,'API did not start');
  const path = '/api/finance/invoices';
  const body = {description:'Synthetic',amount:100.01,dueAt:'2026-12-15T12:00:00Z',customerName:'Synthetic',paymentMethod:'Pix',installmentCount:3};
  const operation = crypto.randomUUID();
  assert.equal((await call('POST',path,{},body)).status,426);
  assert.equal((await call('POST',path,{'idempotency-key':operation},body)).status,426);
  assert.equal((await call('POST',path,{'x-invoice-client-version':'1','idempotency-key':operation},body)).status,426);
  assert.equal((await call('POST',path,{'x-invoice-client-version':'2'},body)).status,400);
  const before = await call('GET',path);
  assert.equal(before.status,200);
  assert.deepEqual(before.body,[]);
  const headers = {'x-invoice-client-version':'2','idempotency-key':operation};
  const first = await call('POST',path,headers,body);
  const retry = await call('POST',path,headers,body);
  assert.equal(first.status,201);
  assert.equal(retry.status,201);
  assert.equal(first.body.length,3);
  assert.deepEqual(retry.body.map(item=>item.id),first.body.map(item=>item.id));
  const after = await call('GET',path);
  assert.equal(after.status,200);
  assert.equal(after.body.length,3);
  console.log('PASS synthetic version gate, fail-closed writes and idempotent retry');
})().catch(error=>{console.error(error.message);process.exitCode=1});
