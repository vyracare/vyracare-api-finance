const crypto = require('node:crypto');
const key = 'synthetic-finance-pilot-key-never-use-for-real';
function token(tenant, role, accessLevel = '') {
  const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
  const payload = {sub:'synthetic-user', iss:'synthetic', aud:'synthetic', exp:Math.floor(Date.now()/1000)+600,
    tenant_id:tenant, membership_id:'synthetic-membership', tenant_role:role, access_level:accessLevel};
  const input = `${encode({alg:'HS256',typ:'JWT'})}.${encode(payload)}`;
  return `${input}.${crypto.createHmac('sha256', key).update(input).digest('base64url')}`;
}
async function request(path, bearer, method='GET', body) {
  const headers = {};
  if (bearer) headers.authorization = `Bearer ${bearer}`;
  if (body) headers['content-type'] = 'application/json';
  const response = await fetch(`http://127.0.0.1:51903${path}`, {method,headers,body:body && JSON.stringify(body)});
  const text = await response.text();
  return {status:response.status, body:text ? JSON.parse(text) : null};
}
(async () => {
  let ready = false;
  for (let i=0; i<40; i++) { try { await request('/health'); ready=true; break; } catch { await new Promise(r=>setTimeout(r,500)); } }
  if (!ready) throw Error('API did not start');
  const assert = (condition, label) => { if (!condition) throw Error(label); };
  const a=token('synthetic-a','Owner'), b=token('synthetic-b','Owner');
  const member=token('synthetic-a','Member','Operacional'), manager=token('synthetic-a','Member','Gestor');
  const entries='/api/finance/entries', invoices='/api/finance/invoices';
  assert((await request(entries)).status===401, 'anonymous access');
  assert((await request(entries,member)).status===403, 'member read permission');
  assert((await request(entries,manager)).status===200, 'manager read permission');
  const now=new Date();
  const occurredAt=new Date(Date.UTC(now.getUTCFullYear(),now.getUTCMonth(),15,12)).toISOString();
  const month=occurredAt.slice(0,7);
  const entry={type:'Revenue',status:'Confirmed',amount:1234.56,description:'Synthetic receipt',occurredAt,kind:'ClientReceipt',paymentMethod:'Pix'};
  assert((await request(entries,manager,'POST',entry)).status===403, 'manager write permission');
  const created=await request(entries,a,'POST',entry);
  assert(created.status===201 && created.body?.id && Math.round(created.body.amount*100)===123456, `create amount: ${created.status}`);
  const own=await request(`${entries}?month=${month}`,a), other=await request(`${entries}?month=${month}`,b);
  assert(own.status===200 && own.body.some(item=>item.id===created.body.id && Math.round(item.amount*100)===123456), 'owner amount');
  assert(other.status===200 && Array.isArray(other.body) && other.body.length===0, 'cross-tenant entries');
  assert((await request(`${entries}/${created.body.id}/status`,b,'PATCH',{status:'Cancelled'})).status===404, 'cross-tenant entry update');
  const invoice={description:'Synthetic installment',amount:100.01,dueAt:occurredAt,customerName:'Synthetic',paymentMethod:'Pix',installmentCount:3};
  const result=await request(invoices,a,'POST',invoice);
  assert(result.status===201 && Array.isArray(result.body) && result.body.length===3, `create installments: ${result.status}`);
  assert(result.body.map(item=>Math.round(item.amount*100)).join(',')==='3333,3333,3335', 'installment cents');
  assert((await request(invoices,b)).body.length===0, 'cross-tenant invoices');
  assert((await request(`${invoices}/${result.body[0].id}/status`,b,'PATCH',{status:'Paid'})).status===404, 'cross-tenant invoice update');
  assert((await request(`${invoices}/${result.body[0].id}/status`,a,'PATCH',{status:'Paid'})).status===200, 'owner invoice update');
  const concurrent=await Promise.all(Array.from({length:20}, (_,index) => {
    const tenant=index<10 ? a : b;
    const amount=(index%10+1)/100;
    return request(entries,tenant,'POST',{...entry,amount,description:`Concurrent synthetic ${index}`});
  }));
  assert(concurrent.every(item=>item.status===201 && item.body?.id), 'concurrent entry creation');
  assert(new Set(concurrent.map(item=>item.body.id)).size===20, 'distinct concurrent entries');
  for (const tenant of [a,b]) {
    const listed=await request(`${entries}?month=${month}&search=Concurrent%20synthetic`,tenant);
    assert(listed.status===200 && listed.body.length===10, 'concurrent tenant entry count');
    assert(listed.body.reduce((sum,item)=>sum+Math.round(item.amount*100),0)===55, 'concurrent tenant cents');
  }
  console.log('Synthetic finance permissions, amounts and tenant isolation smoke passed');
})().catch(error=>{console.error(error.message);process.exitCode=1;});
