const fs = require("node:fs");
const os = require("node:os");
const path = require("node:path");
const crypto = require("node:crypto");
const { execFileSync } = require("node:child_process");
const { MongoClient, ObjectId } = require("mongodb");

if (
  process.argv.length !== 4 ||
  process.argv[2] !== "--dev-only" ||
  process.argv[3] !== "--execute"
)
  throw Error("Explicit --dev-only --execute required");
const aws = "aws";
const call = (args) =>
  JSON.parse(
    execFileSync(aws, args, {
      encoding: "utf8",
      stdio: ["ignore", "pipe", "pipe"],
    }),
  );
const write = (args) =>
  execFileSync(aws, args, { stdio: ["ignore", "pipe", "pipe"] });
const random = crypto.randomBytes(12).toString("hex");
const functionName = `vyracare-finance-gw-probe-${random}`;
const apiName = `vyracare-finance-gw-probe-${random}`;
const marker = `synthetic-gateway-probe-${random}`;
let databaseName;
const tenant = `synthetic-probe-${random}`;
const operation = crypto.randomUUID();
const jwtKey = crypto.randomBytes(48).toString("base64url");
const origin = "http://127.0.0.1:4173";
const tempRoot = path.resolve(os.tmpdir());
const dir = fs.mkdtempSync(path.join(tempRoot, "vyracare-gateway-probe-"));
if (
  path.dirname(path.resolve(dir)) !== tempRoot ||
  !path.basename(dir).startsWith("vyracare-gateway-probe-")
)
  throw Error("Unsafe temporary directory");
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const encode = (value) =>
  Buffer.from(JSON.stringify(value)).toString("base64url");
const token = (tenantId) => {
  const input = `${encode({ alg: "HS256", typ: "JWT" })}.${encode({ sub: marker, iss: "synthetic", aud: "synthetic", exp: Math.floor(Date.now() / 1000) + 600, tenant_id: tenantId, membership_id: marker, tenant_role: "Owner" })}`;
  return `${input}.${crypto.createHmac("sha256", jwtKey).update(input).digest("base64url")}`;
};
let client,
  db,
  functionCreated = false,
  functionAttempted = false,
  apiCreated = false,
  apiAttempted = false,
  apiId,
  logPreexisting = false;
let stage = "setup",
  testsPassed = false,
  dataClean = false,
  resourcesClean = false,
  cleanupFailures = 0,
  scopeVerified = false,
  expectedCodeHash;
const receiptId = crypto
  .createHash("sha256")
  .update(JSON.stringify([tenant, operation]))
  .digest("hex");
(async () => {
  try {
    if (call(["sts", "get-caller-identity"]).Account !== "510253726006")
      throw Error("Unexpected account");
    const source = call([
      "lambda",
      "get-function",
      "--region",
      "us-east-1",
      "--function-name",
      "vyracare-api-finance-dev",
      "--qualifier",
      "live",
    ]);
    const cfg = source.Configuration;
    expectedCodeHash = cfg.CodeSha256;
    if (
      cfg.Runtime !== "dotnet10" ||
      cfg.Architectures?.[0] !== "x86_64" ||
      !/(^|_)dev$/i.test(cfg.Environment.Variables.Mongo__Database)
    )
      throw Error("Unexpected source environment");
    let parameter = cfg.Environment.Variables.MONGO_PARAMETER_NAME;
    if (parameter.includes("/") && !parameter.startsWith("/"))
      parameter = "/" + parameter;
    const secret = call([
      "ssm",
      "get-parameter",
      "--region",
      "us-east-1",
      "--name",
      parameter,
      "--with-decryption",
    ]).Parameter.Value;
    let uri = secret;
    try {
      uri = JSON.parse(secret).ConnectionString || secret;
    } catch {}
    client = new MongoClient(uri, {
      serverSelectionTimeoutMS: 10000,
      connectTimeoutMS: 10000,
      appName: "vyracare-synthetic-gateway-test",
    });
    await client.connect();
    databaseName = cfg.Environment.Variables.Mongo__Database;
    if (!databaseName || !/(^|_)dev$/i.test(databaseName))
      throw Error("Unexpected non-development database");
    db = client.db(databaseName);
    stage = "verify-synthetic-scope";
    if (
      (await db.collection("invoices").countDocuments({ tenantId: tenant })) ||
      (await db
        .collection("invoice_batch_receipts")
        .countDocuments({ tenantId: tenant })) ||
      (await db
        .collection("invoice_batch_receipts")
        .findOne({ _id: receiptId }))
    )
      throw Error("Synthetic scope not empty");
    scopeVerified = true;
    const existingFunctions = call([
      "lambda",
      "list-functions",
      "--region",
      "us-east-1",
    ]).Functions;
    if (existingFunctions.some((item) => item.FunctionName === functionName))
      throw Error("Synthetic function exists");
    const existingApis = call([
      "apigatewayv2",
      "get-apis",
      "--region",
      "us-east-1",
    ]).Items;
    if (existingApis.some((item) => item.Name === apiName))
      throw Error("Synthetic gateway exists");
    const logName = `/aws/lambda/${functionName}`;
    logPreexisting = call([
      "logs",
      "describe-log-groups",
      "--region",
      "us-east-1",
      "--log-group-name-prefix",
      logName,
    ]).logGroups.some((group) => group.logGroupName === logName);
    if (logPreexisting) throw Error("Synthetic logs exist");
    stage = "copy-lambda";
    const download = await fetch(source.Code.Location);
    if (!download.ok) throw Error("Code download failed");
    const zip = Buffer.from(await download.arrayBuffer());
    if (
      crypto.createHash("sha256").update(zip).digest("base64") !==
      cfg.CodeSha256
    )
      throw Error("Code hash mismatch");
    const zipFile = path.join(dir, "source.zip");
    fs.writeFileSync(zipFile, zip);
    const envFile = path.join(dir, "environment.json");
    fs.writeFileSync(
      envFile,
      JSON.stringify({
        Variables: {
          MONGO_PARAMETER_NAME: parameter,
          Mongo__Database: databaseName,
          Jwt__Key: jwtKey,
          Jwt__Issuer: "synthetic",
          Jwt__Audience: "synthetic",
        },
      }),
    );
    functionAttempted = true;
    const func = call([
      "lambda",
      "create-function",
      "--region",
      "us-east-1",
      "--function-name",
      functionName,
      "--runtime",
      cfg.Runtime,
      "--handler",
      cfg.Handler,
      "--role",
      cfg.Role,
      "--zip-file",
      `fileb://${zipFile}`,
      "--timeout",
      "30",
      "--memory-size",
      String(cfg.MemorySize),
      "--architectures",
      "x86_64",
      "--description",
      marker,
      "--environment",
      `file://${envFile}`,
    ]);
    functionCreated = true;
    let ready = false;
    for (let i = 0; i < 45; i++) {
      const state = call([
        "lambda",
        "get-function-configuration",
        "--region",
        "us-east-1",
        "--function-name",
        functionName,
      ]);
      if (state.State === "Active") {
        ready = true;
        break;
      }
      await pause(2000);
    }
    if (!ready) throw Error("Synthetic lambda not ready");
    stage = "create-gateway";
    const cors = JSON.stringify({
      AllowOrigins: [origin],
      AllowMethods: ["GET", "POST", "OPTIONS"],
      AllowHeaders: ["authorization", "content-type", "idempotency-key"],
      MaxAge: 60,
    });
    apiAttempted = true;
    const api = call([
      "apigatewayv2",
      "create-api",
      "--region",
      "us-east-1",
      "--name",
      apiName,
      "--protocol-type",
      "HTTP",
      "--description",
      marker,
      "--cors-configuration",
      cors,
    ]);
    apiId = api.ApiId;
    apiCreated = true;
    if (!/^[a-z0-9]{10}$/.test(apiId)) throw Error("Unexpected API identifier");
    const integration = call([
      "apigatewayv2",
      "create-integration",
      "--region",
      "us-east-1",
      "--api-id",
      apiId,
      "--integration-type",
      "AWS_PROXY",
      "--integration-uri",
      func.FunctionArn,
      "--payload-format-version",
      "2.0",
    ]);
    call([
      "apigatewayv2",
      "create-route",
      "--region",
      "us-east-1",
      "--api-id",
      apiId,
      "--route-key",
      "ANY /{proxy+}",
      "--target",
      `integrations/${integration.IntegrationId}`,
    ]);
    call([
      "apigatewayv2",
      "create-stage",
      "--region",
      "us-east-1",
      "--api-id",
      apiId,
      "--stage-name",
      "$default",
      "--auto-deploy",
    ]);
    call([
      "lambda",
      "add-permission",
      "--region",
      "us-east-1",
      "--function-name",
      functionName,
      "--statement-id",
      `synthetic-${random}`,
      "--action",
      "lambda:InvokeFunction",
      "--principal",
      "apigateway.amazonaws.com",
      "--source-arn",
      `arn:aws:execute-api:us-east-1:510253726006:${apiId}/*/*`,
    ]);
    const base = `https://${apiId}.execute-api.us-east-1.amazonaws.com`;
    stage = "gateway-preflight";
    let preflight;
    for (let i = 0; i < 30; i++) {
      try {
        preflight = await fetch(`${base}/api/finance/invoices`, {
          method: "OPTIONS",
          signal: AbortSignal.timeout(15000),
          headers: {
            origin,
            "access-control-request-method": "POST",
            "access-control-request-headers":
              "authorization,content-type,idempotency-key",
          },
        });
        if (preflight.status === 204) break;
      } catch {}
      await pause(2000);
    }
    if (
      preflight?.status !== 204 ||
      !(preflight.headers.get("access-control-allow-headers") || "")
        .toLowerCase()
        .includes("idempotency-key") ||
      preflight.headers.get("access-control-allow-origin") !== origin
    )
      throw Error("Preflight failed");
    stage = "gateway-post";
    const body = JSON.stringify({
      description: marker,
      amount: 100.01,
      dueAt: "2026-12-15T12:00:00Z",
      customerName: marker,
      paymentMethod: "Pix",
      installmentCount: 3,
    });
    const headers = {
      authorization: `Bearer ${token(tenant)}`,
      "content-type": "application/json",
      "idempotency-key": operation,
      origin,
    };
    const replies = await Promise.allSettled(
      [0, 1, 2].map(async () => {
        const response = await fetch(`${base}/api/finance/invoices`, {
          method: "POST",
          headers,
          body,
          signal: AbortSignal.timeout(60000),
        });
        return {
          status: response.status,
          body: await response.json(),
          origin: response.headers.get("access-control-allow-origin"),
        };
      }),
    );
    if (replies.some((item) => item.status === "rejected"))
      throw Error("Gateway request failed");
    const results = replies.map((item) => item.value);
    if (
      results.some(
        (item) =>
          item.status !== 201 ||
          item.body?.length !== 3 ||
          item.origin !== origin,
      )
    ) {
      process.stderr.write(
        JSON.stringify({
          status: "unexpected-http",
          statuses: results.map((item) => item.status),
        }) + "\n",
      );
      throw Error("Unexpected gateway response");
    }
    const ids = results[0].body.map((item) => item.id);
    if (
      new Set(ids).size !== 3 ||
      results.some(
        (item) => item.body.map((x) => x.id).join(",") !== ids.join(","),
      )
    )
      throw Error("Idempotency mismatch");
    stage = "gateway-recovery";
    const lookup = await fetch(
      `${base}/api/finance/invoices/operations/${operation}`,
      {
        headers: { authorization: `Bearer ${token(tenant)}`, origin },
        signal: AbortSignal.timeout(60000),
      },
    );
    const recovered = await lookup.json();
    if (
      lookup.status !== 200 ||
      recovered.map((item) => item.id).join(",") !== ids.join(",") ||
      lookup.headers.get("access-control-allow-origin") !== origin
    )
      throw Error("Recovery failed");
    const isolated = await fetch(
      `${base}/api/finance/invoices/operations/${operation}`,
      {
        headers: {
          authorization: `Bearer ${token(tenant + "-other")}`,
          origin,
        },
        signal: AbortSignal.timeout(60000),
      },
    );
    if (isolated.status !== 404) throw Error("Tenant isolation failed");
    const invoices = await db
      .collection("invoices")
      .find({ tenantId: tenant })
      .toArray();
    const receipts = await db
      .collection("invoice_batch_receipts")
      .find({ tenantId: tenant })
      .toArray();
    if (
      invoices.length !== 3 ||
      receipts.length !== 1 ||
      invoices.some((item) => !item.Description.startsWith(marker))
    )
      throw Error("Unexpected synthetic data");
    testsPassed = true;
    console.log(
      JSON.stringify({
        status: "tests-passed",
        environment: "dev",
        temporaryGateway: true,
        concurrentRequests: 3,
        invoiceCount: 3,
        sameIds: true,
        recovery: true,
        tenantIsolation: true,
        cors: true,
      }),
    );
  } catch (error) {
    console.error(
      JSON.stringify({
        status: "failed",
        stage,
        category: error?.name || "Error",
        code:
          typeof error?.code === "string" || typeof error?.code === "number"
            ? error.code
            : null,
      }),
    );
    process.exitCode = 1;
  } finally {
    if (apiAttempted && !apiCreated) {
      try {
        let found = [];
        for (let attempt = 0; attempt < 5 && found.length === 0; attempt++) {
          found = call([
            "apigatewayv2",
            "get-apis",
            "--region",
            "us-east-1",
          ]).Items.filter(
            (item) => item.Name === apiName && item.Description === marker,
          );
          if (!found.length) await pause(1000);
        }
        if (found.length !== 1)
          throw Error("Gateway creation outcome unconfirmed");
        apiId = found[0].ApiId;
        apiCreated = true;
      } catch {
        console.error(
          JSON.stringify({
            status: "gateway-cleanup-unconfirmed",
            syntheticGateway: apiName,
          }),
        );
        cleanupFailures++;
        process.exitCode = 1;
      }
    }
    if (apiCreated) {
      try {
        const current = call([
          "apigatewayv2",
          "get-api",
          "--region",
          "us-east-1",
          "--api-id",
          apiId,
        ]);
        if (
          current.Name !== apiName ||
          current.Description !== marker ||
          !/^[a-z0-9]{10}$/.test(apiId)
        )
          throw Error("Gateway identity mismatch");
        write([
          "apigatewayv2",
          "delete-api",
          "--region",
          "us-east-1",
          "--api-id",
          apiId,
        ]);
        let gone = false;
        for (let i = 0; i < 10; i++) {
          if (
            !call([
              "apigatewayv2",
              "get-apis",
              "--region",
              "us-east-1",
            ]).Items.some((x) => x.ApiId === apiId)
          ) {
            gone = true;
            break;
          }
          await pause(1000);
        }
        if (!gone) throw Error("Gateway remains");
      } catch {
        console.error(
          JSON.stringify({
            status: "gateway-cleanup-unconfirmed",
            syntheticGateway: apiName,
          }),
        );
        cleanupFailures++;
        process.exitCode = 1;
      }
    }
    if (functionAttempted && !functionCreated) {
      try {
        let found;
        for (let attempt = 0; attempt < 5 && !found; attempt++) {
          found = call([
            "lambda",
            "list-functions",
            "--region",
            "us-east-1",
          ]).Functions.find((item) => item.FunctionName === functionName);
          if (!found) await pause(1000);
        }
        if (!found || found.Description !== marker)
          throw Error("Function creation outcome unconfirmed");
        functionCreated = true;
      } catch {
        console.error(
          JSON.stringify({
            status: "lambda-cleanup-unconfirmed",
            syntheticFunction: functionName,
          }),
        );
        cleanupFailures++;
        process.exitCode = 1;
      }
    }
    if (functionCreated) {
      try {
        const current = call([
          "lambda",
          "get-function-configuration",
          "--region",
          "us-east-1",
          "--function-name",
          functionName,
        ]);
        if (
          current.Description !== marker ||
          current.FunctionName !== functionName ||
          current.CodeSha256 !== expectedCodeHash ||
          !/^vyracare-finance-gw-probe-[0-9a-f]{24}$/.test(functionName)
        )
          throw Error("Function identity mismatch");
        write([
          "lambda",
          "delete-function",
          "--region",
          "us-east-1",
          "--function-name",
          functionName,
        ]);
        let gone = false;
        for (let i = 0; i < 10; i++) {
          if (
            !call([
              "lambda",
              "list-functions",
              "--region",
              "us-east-1",
            ]).Functions.some((x) => x.FunctionName === functionName)
          ) {
            gone = true;
            break;
          }
          await pause(1000);
        }
        if (!gone) throw Error("Function remains");
        const logName = `/aws/lambda/${functionName}`;
        let absent = 0;
        for (let i = 0; i < 12 && absent < 4; i++) {
          await pause(1000);
          const groups = call([
            "logs",
            "describe-log-groups",
            "--region",
            "us-east-1",
            "--log-group-name-prefix",
            logName,
          ]).logGroups.filter((x) => x.logGroupName === logName);
          if (groups.length) {
            if (logPreexisting || groups.length !== 1)
              throw Error("Log identity mismatch");
            write([
              "logs",
              "delete-log-group",
              "--region",
              "us-east-1",
              "--log-group-name",
              logName,
            ]);
            absent = 0;
          } else absent++;
        }
        if (absent < 4) throw Error("Log cleanup unconfirmed");
      } catch {
        console.error(
          JSON.stringify({
            status: "lambda-cleanup-unconfirmed",
            syntheticFunction: functionName,
          }),
        );
        cleanupFailures++;
        process.exitCode = 1;
      }
    }
    if (db && scopeVerified) {
      try {
        if (!databaseName || !/(^|_)dev$/i.test(databaseName))
          throw Error("Unexpected non-development database");
        const invoices = db.collection("invoices"),
          receipts = db.collection("invoice_batch_receipts");
        const found = await invoices.find({ tenantId: tenant }).toArray();
        const records = await receipts.find({ tenantId: tenant }).toArray();
        if (found.length === 0 && records.length === 0) dataClean = true;
        else {
          if (
            found.length !== 3 ||
            records.length !== 1 ||
            records[0]._id !== receiptId ||
            found.some(
              (x) =>
                typeof x.Description !== "string" ||
                !x.Description.startsWith(marker),
            )
          )
            throw Error("Synthetic scope not safe to clean");
          const ids = found.map((x) => x._id);
          if (
            ids.some((x) => !(x instanceof ObjectId)) ||
            new Set(ids.map((x) => x.toHexString())).size !== 3
          )
            throw Error("Unexpected synthetic IDs");
          const session = client.startSession();
          try {
            await session.withTransaction(
              async () => {
                const a = await invoices.deleteMany(
                  {
                    tenantId: tenant,
                    _id: { $in: ids },
                    Description: { $regex: `^${marker}` },
                  },
                  { session },
                );
                const b = await receipts.deleteOne(
                  { _id: receiptId, tenantId: tenant },
                  { session },
                );
                if (a.deletedCount !== 3 || b.deletedCount !== 1)
                  throw Error("Cleanup count mismatch");
              },
              { writeConcern: { w: "majority" } },
            );
          } finally {
            await session.endSession();
          }
          dataClean =
            (await invoices.countDocuments({ tenantId: tenant })) === 0 &&
            (await receipts.countDocuments({ tenantId: tenant })) === 0;
          if (!dataClean) throw Error("Synthetic data remains");
        }
      } catch {
        console.error(
          JSON.stringify({
            status: "database-cleanup-unconfirmed",
            syntheticTenant: tenant,
            operation,
          }),
        );
        cleanupFailures++;
        process.exitCode = 1;
      }
    }
    if (client) await client.close();
    if (
      path.dirname(path.resolve(dir)) === tempRoot &&
      path.basename(dir).startsWith("vyracare-gateway-probe-")
    )
      fs.rmSync(dir, { recursive: true, force: true });
    resourcesClean = cleanupFailures === 0;
    if (scopeVerified && dataClean && resourcesClean)
      console.log(
        JSON.stringify({
          status: "cleanup-verified",
          environment: "dev",
          syntheticDocumentsRemoved: true,
          temporaryGatewayRemoved: true,
          temporaryLambdaRemoved: true,
          syntheticLogsRemoved: true,
        }),
      );
  }
})();
