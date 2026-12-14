const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const crypto = require('node:crypto');
const { execFileSync, execFile } = require('node:child_process');
const { promisify } = require('node:util');
const { MongoClient, ObjectId } = require('mongodb');

if (process.argv.length !== 4 || process.argv[2] !== '--dev-only' || process.argv[3] !== '--execute') throw Error('Explicit --dev-only --execute required');
const aws = 'aws';
const call = args => JSON.parse(execFileSync(aws, args, { encoding: 'utf8', stdio: ['ignore','pipe','pipe'] }));
const callAsync = promisify(execFile);
const runId = crypto.randomBytes(12).toString('hex');
const functionName = `vyracare-finance-probe-${runId}`;
const marker = `synthetic-finance-probe-${runId}`;
const tenant = `synthetic-probe-${runId}`;
const operation = crypto.randomUUID();
const key = 'synthetic-finance-lambda-probe-never-use-real';
const tempRoot = path.resolve(os.tmpdir());
const dir = fs.mkdtempSync(path.join(tempRoot, 'vyracare-lambda-probe-'));
if (path.dirname(path.resolve(dir)) !== tempRoot || !path.basename(dir).startsWith('vyracare-lambda-probe-')) throw Error('Unsafe temporary path');
let client, db, functionCreated = false, creationAttempted = false, clean = false, testPassed = false, logPreexisting = false;
let stage = 'setup';
const pause = ms => new Promise(resolve => setTimeout(resolve, ms));
const output = value => process.stdout.write(JSON.stringify(value) + '\n');
const encode = value => Buffer.from(JSON.stringify(value)).toString('base64url');
const token = tenantId => {
  const input = `${encode({alg:'HS256',typ:'JWT'})}.${encode({sub:marker,iss:'synthetic',aud:'synthetic',exp:Math.floor(Date.now()/1000)+600,tenant_id:tenantId,membership_id:marker,tenant_role:'Owner'})}`;
  return `${input}.${crypto.createHmac('sha256',key).update(input).digest('base64url')}`;
};
const receiptId = crypto.createHash('sha256').update(JSON.stringify([tenant, operation])).digest('hex');
(async () => {
  try {
    if (call(['sts','get-caller-identity']).Account !== '510253726006') throw Error('Unexpected account');
    const source = call(['lambda','get-function','--region','us-east-1','--function-name','vyracare-api-finance-dev','--qualifier','live']);
    const config = source.Configuration;
    if (config.Runtime !== 'dotnet10' || config.Architectures?.[0] !== 'x86_64') throw Error('Unexpected runtime');
    const database = config.Environment.Variables.Mongo__Database;
    if (!database || !/(^|_)dev$/i.test(database)) throw Error('Unexpected database');
    let parameter = config.Environment.Variables.MONGO_PARAMETER_NAME;
    if (parameter.includes('/') && !parameter.startsWith('/')) parameter = '/' + parameter;
    const secret = call(['ssm','get-parameter','--region','us-east-1','--name',parameter,'--with-decryption']).Parameter.Value;
    let uri = secret; try { uri = JSON.parse(secret).ConnectionString || secret; } catch {}
    client = new MongoClient(uri, {serverSelectionTimeoutMS: 10000, connectTimeoutMS: 10000, appName:'vyracare-synthetic-lambda-test'});
    await client.connect(); db = client.db(database);
    const invoices = db.collection('invoices'), receipts = db.collection('invoice_batch_receipts');
    if (await invoices.countDocuments({tenantId:tenant}) || await receipts.countDocuments({tenantId:tenant}) || await receipts.findOne({_id:receiptId})) throw Error('Synthetic scope is not empty');
    const logGroup = `/aws/lambda/${functionName}`;
    logPreexisting = call(['logs','describe-log-groups','--region','us-east-1','--log-group-name-prefix',logGroup]).logGroups.some(group => group.logGroupName === logGroup);
    if (logPreexisting) throw Error('Synthetic log group exists');
    if (call(['lambda','list-functions','--region','us-east-1']).Functions.some(item => item.FunctionName === functionName)) throw Error('Synthetic function exists');
    stage = 'download-code';
    const download = await fetch(source.Code.Location);
    if (!download.ok) throw Error('Code download failed');
    const zip = Buffer.from(await download.arrayBuffer());
    if (crypto.createHash('sha256').update(zip).digest('base64') !== config.CodeSha256) throw Error('Code hash mismatch');
    const zipPath = path.join(dir, 'source.zip'); fs.writeFileSync(zipPath, zip);
    const envPath = path.join(dir, 'environment.json');
    fs.writeFileSync(envPath, JSON.stringify({Variables:{MONGO_PARAMETER_NAME:parameter,Mongo__Database:database,Jwt__Key:key,Jwt__Issuer:'synthetic',Jwt__Audience:'synthetic'}}));
    stage = 'create-lambda';
    creationAttempted = true;
    call(['lambda','create-function','--region','us-east-1','--function-name',functionName,'--runtime',config.Runtime,'--handler',config.Handler,'--role',config.Role,'--zip-file',`fileb://${zipPath}`,'--timeout','30','--memory-size',String(config.MemorySize),'--architectures','x86_64','--description',marker,'--environment',`file://${envPath}`]);
    functionCreated = true;
    let ready = false;
    for (let i=0;i<45;i++) { const state = call(['lambda','get-function-configuration','--region','us-east-1','--function-name',functionName]); if (state.State === 'Active') { ready = true; break; } await pause(2000); }
    if (!ready) throw Error('Synthetic lambda not ready');
    const payload = {description:marker,amount:100.01,dueAt:'2026-12-15T12:00:00Z',customerName:marker,paymentMethod:'Pix',installmentCount:3};
    function event(method, route, tenantId) { return {version:'2.0',routeKey:`${method} ${route}`,rawPath:route,rawQueryString:'',headers:{authorization:`Bearer ${token(tenantId)}`,'content-type':'application/json','idempotency-key':operation,host:'synthetic.invalid'},requestContext:{accountId:'synthetic',apiId:'synthetic',domainName:'synthetic.invalid',domainPrefix:'synthetic',http:{method,path:route,protocol:'HTTP/1.1',sourceIp:'127.0.0.1',userAgent:'synthetic'},requestId:runId,routeKey:`${method} ${route}`,stage:'$default',timeEpoch:Date.now()},body:method==='POST'?JSON.stringify(payload):null,isBase64Encoded:false}; }
    async function invoke(eventBody, index) {
      const eventFile = path.join(dir, `event-${index}.json`), responseFile = path.join(dir, `response-${index}.json`);
      fs.writeFileSync(eventFile, JSON.stringify(eventBody));
      const { stdout } = await callAsync(aws, ['lambda','invoke','--region','us-east-1','--function-name',functionName,'--cli-binary-format','raw-in-base64-out','--payload',`file://${eventFile}`,'--cli-read-timeout','90',responseFile], {encoding:'utf8',timeout:100000,maxBuffer:1048576});
      const meta=JSON.parse(stdout); if (meta.FunctionError) throw Error('Synthetic function error');
      const response=JSON.parse(fs.readFileSync(responseFile,'utf8'));
      return {status:response.statusCode,body:response.body?JSON.parse(response.body):null};
    }
    stage = 'invoke-lambda';
    const attempts = await Promise.allSettled([0,1,2].map(i => invoke(event('POST','/api/finance/invoices',tenant),i)));
    if (attempts.some(result => result.status === 'rejected')) throw Error('Synthetic invocation failed');
    const results = attempts.map(result => result.value);
    if (results.some(result => result.status !== 201 || result.body?.length !== 3)) throw Error(`Unexpected POST status: ${results.map(x=>x.status).join(',')}`);
    const ids = results[0].body.map(item=>item.id);
    if (new Set(ids).size !== 3 || results.some(result => result.body.map(item=>item.id).join(',') !== ids.join(','))) throw Error('Idempotency verification failed');
    const recovered = await invoke(event('GET',`/api/finance/invoices/operations/${operation}`,tenant),3);
    if (recovered.status !== 200 || recovered.body.map(item=>item.id).join(',') !== ids.join(',')) throw Error('Recovery failed');
    const isolated = await invoke(event('GET',`/api/finance/invoices/operations/${operation}`,`${tenant}-other`),4);
    if (isolated.status !== 404) throw Error('Tenant isolation failed');
    testPassed = true;
    output({status:'tests-passed',environment:'dev',temporaryLambda:true,concurrentRequests:3,invoiceCount:3,sameIds:true,recovery:true,tenantIsolation:true});
  } catch (error) {
    process.stderr.write(JSON.stringify({status:'failed',stage,category:error?.name || 'Error',code:typeof error?.code === 'string' || typeof error?.code === 'number' ? error.code : null}) + '\n');
    process.exitCode=1;
  } finally {
    if (db) {
      try {
        stage = 'cleanup-synthetic-documents';
        const invoices=db.collection('invoices'), receipts=db.collection('invoice_batch_receipts');
        const found=await invoices.find({tenantId:tenant}).toArray();
        const receiptDocs=await receipts.find({tenantId:tenant}).toArray();
        if (found.length === 0 && receiptDocs.length === 0) clean=true;
        else {
          if (found.length !== 3 || receiptDocs.length !== 1 || receiptDocs[0]._id !== receiptId || found.some(item => typeof item.Description !== 'string' || !item.Description.startsWith(marker))) throw Error('Synthetic scope not safe to clean');
          const ids=found.map(item=>item._id); if (ids.some(id=>!(id instanceof ObjectId)) || new Set(ids.map(id=>id.toHexString())).size!==3) throw Error('Unexpected synthetic ids');
          const session=client.startSession();
          try { await session.withTransaction(async () => {
            const a=await invoices.deleteMany({tenantId:tenant,_id:{$in:ids},Description:{$regex:`^${marker}`}}, {session});
            const b=await receipts.deleteOne({_id:receiptId,tenantId:tenant}, {session});
            if (a.deletedCount!==3 || b.deletedCount!==1) throw Error('Synthetic cleanup count mismatch');
          }, {writeConcern:{w:'majority'}}); } finally { await session.endSession(); }
          clean=(await invoices.countDocuments({tenantId:tenant}))===0 && (await receipts.countDocuments({tenantId:tenant}))===0;
          if (!clean) throw Error('Synthetic cleanup verification failed');
        }
      } catch { process.stderr.write(JSON.stringify({status:'synthetic-cleanup-unconfirmed',tenant,operation})+'\n'); process.exitCode=1; }
    }
    if (client) await client.close();
    if (creationAttempted && !functionCreated) {
      try {
        const possible = call(['lambda','list-functions','--region','us-east-1']).Functions.find(item => item.FunctionName === functionName);
        if (possible && possible.Description === marker) functionCreated = true;
        else if (possible) throw Error('Synthetic function name collision');
      } catch { process.stderr.write(JSON.stringify({status:'lambda-cleanup-unconfirmed',syntheticFunction:functionName})+'\n'); process.exitCode=1; }
    }
    if (functionCreated) {
      try {
        const current=call(['lambda','get-function-configuration','--region','us-east-1','--function-name',functionName]);
        if (current.Description!==marker || current.FunctionName!==functionName || !/^vyracare-finance-probe-[0-9a-f]{24}$/.test(functionName)) throw Error('Function identity changed');
        execFileSync(aws,['lambda','delete-function','--region','us-east-1','--function-name',functionName],{stdio:['ignore','pipe','pipe']});
        const logGroup=`/aws/lambda/${functionName}`;
        let functionRemoved = false;
        for (let attempt=0; attempt<10; attempt++) {
          if (!call(['lambda','list-functions','--region','us-east-1']).Functions.some(item => item.FunctionName === functionName)) { functionRemoved = true; break; }
          await pause(1000);
        }
        if (!functionRemoved) throw Error('Function cleanup unconfirmed');
        let absentChecks = 0;
        for (let attempt=0; attempt<12 && absentChecks<4; attempt++) {
          await pause(1000);
          const groups=call(['logs','describe-log-groups','--region','us-east-1','--log-group-name-prefix',logGroup]).logGroups.filter(group=>group.logGroupName===logGroup);
          if (groups.length) {
            if (logPreexisting || groups.length!==1) throw Error('Log group identity ambiguous');
            execFileSync(aws,['logs','delete-log-group','--region','us-east-1','--log-group-name',logGroup],{stdio:['ignore','pipe','pipe']});
            absentChecks=0;
          } else absentChecks++;
        }
        if (absentChecks<4) throw Error('Log cleanup unconfirmed');
      } catch { process.stderr.write(JSON.stringify({status:'lambda-cleanup-unconfirmed',syntheticFunction:functionName})+'\n'); process.exitCode=1; }
    }
    if (path.dirname(path.resolve(dir))===tempRoot && path.basename(dir).startsWith('vyracare-lambda-probe-')) fs.rmSync(dir,{recursive:true,force:true});
    if (testPassed && clean && process.exitCode!==1) output({status:'cleanup-verified',environment:'dev',syntheticDocumentsRemoved:true,temporaryLambdaRemoved:true,syntheticLogsRemoved:true});
  }
})();
