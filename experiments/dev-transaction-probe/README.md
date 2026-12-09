# Synthetic development transaction probe

This opt-in diagnostic uses the AWS CLI identity and the MongoDB connection configured for `vyracare-api-finance-dev`. It refuses a different AWS account or a database name that does not end in `_dev`. It is not a production, staging or Lambda-level test.

The probe creates two random, isolated development collections, writes synthetic records, verifies an aborted transaction and a majority-committed transaction, then removes only those collections if their names, recorded UUIDs and contents still match. It does not modify existing documents. If cleanup cannot be verified, it reports the synthetic collection name and exits with failure; investigate before taking any cleanup action.

With Node 24, AWS CLI credentials for the development account, network access and the required MongoDB privileges:

```sh
npm ci --ignore-scripts
node probe.cjs --dev-only --execute
```

Do not print connection strings, tokens, database contents or AWS command output. A passing probe does not establish Lambda connectivity, idempotency, cross-tenant authorization, ambiguous commit handling or production readiness.
