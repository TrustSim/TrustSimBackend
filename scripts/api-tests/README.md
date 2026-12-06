# Isolated backend API tests

Requires .NET 8 SDK, Docker, PowerShell and Python 3. Run from the backend repository:

```powershell
./scripts/api-tests/run.ps1 -Suite All
./scripts/api-tests/run.ps1 -Suite Security
./scripts/api-tests/run.ps1 -Suite Workflow
./scripts/api-tests/run.ps1 -Suite Smoke
```

The runner creates explicitly named test containers/databases, binds only loopback random ports, uses the real API pipeline/login/JWT/validators/repositories and cleans up its own containers. API host refuses non-loopback/unmarked databases and does not load the workspace `.env`, application seeder or hosted workers. Outbound HTTP providers are blocked; email/SMS/storage/OCR/telco are isolated adapters. Crypto uses real P-256 signatures with disposable test keys; AI uses the supported offline engine. Existing worker suites invoke services explicitly; document/AI request-triggered background jobs still execute. Database fixtures use current model schema; **they are not evidence that migration upgrades work**.

Reports are in `artifacts/api-tests/<runId>/`: TRX, runtime inventory, security and invalid request results, per-assertion `business-cases/`, coverage matrix, coverage gate, findings, Markdown/HTML summary. Exit 1 means assertion failures, missing full-run coverage or runner error. Do not convert known security failures to skips/expected-success tests. `-KeepOnFailure` retains only the isolated containers; remove those named containers when investigation is finished.

No production config, API keys, phone numbers or personal identity images should be used. Do not provide arbitrary external base URLs. Tests sign in seeded synthetic accounts and call private host TestServer; real user contracts are never signed.

Coverage is separated into authored valid scenarios, invalid business/state, invalid contract/binding, auth and ownership. `coverage_gate.py` uses only assertions actually executed, not test-name/source mapping. A failed scenario counts as exercised but remains a functional FAIL. Full runs require each runtime operation to have valid evidence, a negative assertion or reviewed N/A, auth checks and the explicit ownership obligations in `endpoint-obligations.json`. New routes missing review fail the gate. `coverage-policy.json` explains scope; the per-endpoint file is authoritative.

Suites cover all controllers, real multipart/download/export files, escrow/payment/signing/proof/dispute workflows, SSE, SignalR LongPolling, cross-instance delivery, HTTP races and injected storage/HSM failures. This measures reviewed endpoint scenarios, **not every possible valid/invalid value or branch**. Native SoftHSM, live provider approvals, WebSocket-specific revocation, every file format/size, production deployment and full crash-recovery matrices still need separate sandbox/deployment checks. `COVERAGE.md` lists exactly what ran, including N/A and FAIL.

Migration source policy is a separate gate: a migration present only as a local ignored file cannot reproduce on a clean checkout. Preserve workspace deletions and resolve the intended baseline with the repository owner.
