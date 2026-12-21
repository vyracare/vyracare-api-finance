# Production CORS refresh — 2026-12-21

## Purpose

Trigger the existing production publish workflow after the shared Terraform CORS resolver stopped emitting the unsupported `capacitor://localhost` origin.

## Promotion evidence

- Current Finance source SHA is `583f8af515a769514a1f485f54307057059270c5`, identical in Dev, HML release `release/v2026.12.21.28`, and production `main`.
- Finance Dev deployment passed in run [50877042910](https://github.com/vyracare/vyracare-infra-pipes-dot-net/actions/runs/50877042910); its allowed-origin preflight returned 204.
- Finance HML deployment passed in run [50878092463](https://github.com/vyracare/vyracare-infra-pipes-dot-net/actions/runs/50878092463); its allowed-origin preflight returned 204 and an external-origin preflight did not return `Access-Control-Allow-Origin`.
- Merge of this documentation-only commit to `main` invokes the repository's existing `PUBLISH` workflow. That workflow will deploy the same Finance source to production and apply the corrected CORS resolver.
- No customer data or credentials are included.
