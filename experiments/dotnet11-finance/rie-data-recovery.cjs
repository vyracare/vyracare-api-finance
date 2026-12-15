// Synthetic compatibility check only; this is not an AWS deployment rollback.
const assert = require('node:assert/strict');
const crypto = require('node:crypto');
const fs = require('node:fs');
const secret='synthetic-finance-pilot-key-never-use-for-real', phase=process.argv[2];
function token(tenant) {
  const encode=value=>Buffer.from(JSON.stringify(value)).toString('base64url');
  const msg=`${encode({alg:'HS256',typ:'JWT'})}.${encode({sub:'synthetic-user',iss:'synthetic',aud:'synthetic',exp:Math.floor(Date.now()/1000)+600,tenant_id:tenant,membership_id:'synthetic-membership',tenant_role:'Owner'})}`;
  return `${msg}.${crypto.createHmac('sha256',secret).update(msg).digest('base64url')}`;
}
async function invoke(host,method,path,tenant,body,query='') {
  if (!['rie-old','rie-candidate'].includes(host) || !(path==='/health' || path==='/api/finance/entries')) throw Error('Only synthetic services');
  const headers={host:'localhost','content-type':'application/json'};
  if (tenant) headers.authorization=`Bearer ${token(tenant)}`;
  const event={version:'2.0',routeKey:`${method} ${path}`,rawPath:path,rawQueryString:query,headers,
    queryStringParameters:Object.fromEntries(new URLSearchParams(query)),
    requestContext:{http:{method,path,protocol:'HTTP/1.1',sourceIp:'127.0.0.1'}},isBase64Encoded:false};
  if(body) event.body=JSON.stringify(body);
  const response=await fetch(`http://${host}:8080/2015-03-31/functions/function/invocations`,{method:'POST',headers:{'content-type':'application/json'},body:JSON.stringify(event),signal:AbortSignal.timeout(30000)});
  assert.equal(response.status,200);
  const value=await response.json();
  return {status:value.statusCode,body:value.body ? JSON.parse(value.body) : null};
}
(async()=>{
  if (phase==='prepare') {
    for (const host of ['rie-old','rie-candidate']) {
      let ready=false;
      for (let i=0;i<30;i++) { try { if ((await invoke(host,'GET','/health')).status===200) { ready=true; break; } } catch { await new Promise(resolve=>setTimeout(resolve,1000)); } }
      assert.ok(ready,`${host} did not start`);
    }
    const run=crypto.randomBytes(12).toString('hex'), tenant=`finance-a-${run}`, other=`finance-b-${run}`;
    const occurredAt=new Date().toISOString(), month=occurredAt.slice(0,7);
    const entry={type:'Revenue',status:'Confirmed',amount:12.34,description:`Synthetic ${run}`,occurredAt,kind:'ClientReceipt',paymentMethod:'Pix'};
    const old=await invoke('rie-old','POST','/api/finance/entries',tenant,entry);
    assert.equal(old.status,201); assert.ok(old.body.id);
    const newView=await invoke('rie-candidate','GET','/api/finance/entries',tenant,null,`month=${month}`);
    assert.equal(newView.status,200); assert.ok(newView.body.some(x=>x.id===old.body.id));
    const newer=await invoke('rie-candidate','POST','/api/finance/entries',tenant,{...entry,amount:56.78});
    assert.equal(newer.status,201); assert.ok(newer.body.id);
    fs.writeFileSync('/evidence/finance-rie-recovery.json',JSON.stringify({tenant,other,month,oldId:old.body.id,newId:newer.body.id}));
    console.log('Old and candidate emulators wrote and read synthetic finance data.');
  } else if (phase==='verify') {
    const s=JSON.parse(fs.readFileSync('/evidence/finance-rie-recovery.json','utf8'));
    const oldView=await invoke('rie-old','GET','/api/finance/entries',s.tenant,null,`month=${s.month}`);
    assert.equal(oldView.status,200);
    for (const [id,cents] of [[s.oldId,1234],[s.newId,5678]]) {
      const found=oldView.body.find(x=>x.id===id); assert.ok(found); assert.equal(Math.round(found.amount*100),cents);
    }
    const isolated=await invoke('rie-old','GET','/api/finance/entries',s.other,null,`month=${s.month}`);
    assert.equal(isolated.status,200); assert.equal(isolated.body.length,0);
    console.log('Baseline emulator recovered both synthetic records after candidate stopped; other tenant sees none.');
  } else throw Error('Expected prepare or verify');
})().catch(error=>{console.error(error.message);process.exitCode=1;});
