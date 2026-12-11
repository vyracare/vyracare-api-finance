# Synthetic development transaction probe

This opt-in diagnostic uses the AWS CLI identity and the MongoDB connection configured for `vyracare-api-finance-dev`. It refuses a different AWS account or a database name that does not end in `_dev`. It is not a production, staging or Lambda-level test.

The probe creates two random, isolated development collections, writes synthetic records, verifies an aborted transaction and a majority-committed transaction, then removes only those collections if their names, recorded UUIDs and contents still match. It does not modify existing documents. If cleanup cannot be verified, it reports the synthetic collection name and exits with failure; investigate before taking any cleanup action.

With Node 24, AWS CLI credentials for the development account, network access and the required MongoDB privileges:

```sh
npm ci --ignore-scripts
node probe.cjs --dev-only --execute
```

Do not print connection strings, tokens, database contents or AWS command output. A passing probe does not establish Lambda connectivity, idempotency, cross-tenant authorization, ambiguous commit handling or production readiness.


## Temporary Lambda probe

`lambda-probe.cjs` is a separate, explicitly invoked development-only test. It copies the current dev `live` Lambda code after verifying the downloaded archive hash, creates a uniquely named temporary Lambda with the dev execution role and a synthetic JWT signing key, then invokes the copy concurrently with a synthetic tenant. It checks idempotency, receipt recovery and isolation from another synthetic tenant. It uses the configured dev database but creates only identifiable synthetic documents; after checking their tenant, IDs and descriptions, it deletes those documents in a transaction. It verifies the temporary Lambda and synthetic log group are removed. If identity or cleanup cannot be confirmed, it reports the synthetic identifiers and leaves uncertain resources for investigation.

```sh
node lambda-probe.cjs --dev-only --execute
```

This test invokes a temporary copy of the deployed code directly; it does not use the deployed Lambda alias, API Gateway, real user authentication, CORS, a browser, or Android WebView. It does not test ambiguous commit results or staging and production. CloudTrail and normal account audit records may remain. AWS credentials, connection strings and presigned URLs must not be logged.


## Temporary API Gateway probe

`gateway-probe.cjs` runs only with `--dev-only --execute`. It copies and hash-checks the dev `live` Lambda package, creates a temporary function with an independently generated synthetic signing key, and provisions a temporary HTTP API. The gateway's CORS allows only the synthetic test origin; its Lambda authorization still verifies the JWT. Three requests use the same operation key and a random synthetic tenant in the existing dev database. The probe checks CORS, idempotency, receipt recovery and tenant isolation, then removes only documents matching the verified synthetic tenant, receipt ID and description in a transaction. It deletes only the verified temporary gateway, Lambda and log group. If cleanup cannot be verified it reports synthetic identifiers and exits with failure.

```sh
node gateway-probe.cjs --dev-only --execute
```

This invokes a temporary gateway and Lambda, not the deployed gateway or alias. It uses synthetic JWTs, not real user accounts, and does not test a browser, Android WebView or failure during Mongo commit. AWS audit records may remain. Do not print JWTs, database credentials or the presigned code URL.
