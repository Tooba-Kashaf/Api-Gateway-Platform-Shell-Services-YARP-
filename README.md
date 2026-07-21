# Platform Shell — YARP Gateway + Decentralized AuthZ + Async Audit

A reference "shell" for a multi-tenant (multi-bank) platform. The shell handles
**authentication, authorization (RBAC), logging, and auditing**; business
features run independently behind it. Two feature services (`Documents`,
`Accounts`) demonstrate that adding a service means writing business logic —
never re-implementing the cross-cutting concerns.

## Architecture

```
            ┌─────────────┐   POST /token (tenant + roles baked into the JWT)
   client ──┤  Identity   │◄──────────────────────────────────────────────┐
            └─────────────┘                                                │
                                                                           │
   client ──► ┌───────────┐  validate JWT signature, per-tenant rate-limit,│
              │  Gateway  │  correlation-id, strip+re-stamp X-Tenant-Id,   │
              │  (YARP)   │  route by path  (NO business logic, NO DB) ────┼──┐
              └───────────┘                                                │  │
                                                                           │  ▼
   ┌─────────── Feature services (Documents, Accounts) ───────────────────┘  │
   │  • validate JWT themselves (defense in depth)                           │
   │  • derive tenant from the SIGNED claim, never the header                │
   │  • RBAC via shared Platform.Authorization (PEP → PDP)                   │
   │  • business row + audit event committed in ONE transaction (outbox)     │
   │        │                                                                │
   │        ▼  OutboxRelay (publisher confirms)                             │
   │   ┌──────────┐        ┌──────────────┐        ┌────────────────────┐  │
   └──►│ RabbitMQ │───────►│ Audit Worker │───────►│ Postgres 'audit' DB │  │
       └──────────┘        └──────────────┘        │ append-only, hash-  │  │
                            GET /audit ◄────────────┤ chained, queryable  │  │
                            GET /audit/verify       └────────────────────┘  │
                                                                            │
                       each feature service has its OWN Postgres DB ◄───────┘
```

## Projects

| Project | Role |
|---|---|
| `src/Gateway` | YARP edge: JWT validation, per-tenant rate limiting, correlation id, tenant-header stamping, routing. No DB, no business logic. |
| `src/Identity` | Issues JWTs with `tenant_id` + roles baked in at token time |
| `src/Platform.Authorization` | Shared lib: tenant context + RBAC enforcement (PEP). Rules sit behind `IPolicyDecisionPoint` so you can swap in OPA/Cedar without touching call sites |
| `src/Platform.Audit.Contracts` | The `AuditEvent` wire contract (shared vocabulary) |
| `src/Platform.Audit.Outbox` | Transactional outbox recorder + relay + RabbitMQ publisher (used by feature services) |
| `src/Documents` | Feature service — create/read documents |
| `src/Accounts` | Feature service — create/read accounts + manager-only close |
| `src/AuditWorker` | Consumes audit events; persists append-only, hash-chained records to Postgres; serves `GET /audit` |

## Run it

```bash
docker compose up --build
```

Nothing to install — Postgres and RabbitMQ run as containers. First build takes a
few minutes; later runs are fast. Add `-d` to run detached.

### Ports / URLs

| Service | URL | Notes |
|---|---|---|
| Gateway (public front door) | http://localhost:8080 | routes `/documents/*`, `/accounts/*` |
| Identity | http://localhost:5001/swagger | get tokens |
| Documents (direct) | http://localhost:5002/swagger | bypasses gateway; for API exploration |
| Audit query API | http://localhost:5003/swagger | `GET /audit`, `GET /audit/verify` |
| Accounts (direct) | http://localhost:5004/swagger | bypasses gateway; for API exploration |
| RabbitMQ management | http://localhost:15672 | guest / guest |
| Postgres | localhost:5432 | `docs`, `accounts`, `audit` databases |

> Direct service ports (5002/5004) exist for convenience. In production feature
> services stay internal and are reachable **only** through the gateway.

## Seeded users (all password `pw`)

| user | tenant | roles |
|---|---|---|
| alice | bank-a | teller |
| bob | bank-a | manager |
| dave | bank-a | auditor |
| carol | bank-b | teller |

## RBAC rules (`Platform.Authorization/PolicyDecisionPoint.cs`)

| action | allowed roles |
|---|---|
| `documents:create` | teller, manager |
| `documents:read` | teller, manager, auditor |
| `accounts:create` | teller, manager |
| `accounts:read` | teller, manager, auditor |
| `accounts:close` | manager only |

## Try the flows

### curl / bash

```bash
GW=http://localhost:8080; ID=http://localhost:5001; AUD=http://localhost:5003
tok(){ curl -s -X POST $ID/token -H "Content-Type: application/json" \
  -d "{\"username\":\"$1\",\"password\":\"pw\"}" | sed -n 's/.*"access_token":"\([^"]*\)".*/\1/p'; }

ALICE=$(tok alice); BOB=$(tok bob); CAROL=$(tok carol)

curl -i $GW/documents                                                    # no token   -> 401
curl -X POST $GW/documents -H "Authorization: Bearer $ALICE" \
  -H 'Content-Type: application/json' -d '{"title":"Loan 001"}'          # teller     -> 201
curl $GW/accounts -H "Authorization: Bearer $CAROL"                      # bank-b     -> [] (isolation)
curl -X POST $GW/accounts/<id>/close -H "Authorization: Bearer $ALICE"   # teller     -> 403
curl -X POST $GW/accounts/<id>/close -H "Authorization: Bearer $BOB"     # manager    -> 200

curl "$AUD/audit"                        # full trail, newest first
curl "$AUD/audit?action=accounts:close"  # filter (exact match: tenant, subject, action)
curl "$AUD/audit/verify"                 # {"valid":true,...} — recomputes the hash chain
```

### PowerShell (Windows)

`curl` is an alias for `Invoke-WebRequest`; use `Invoke-RestMethod` (or `curl.exe`):

```powershell
function Get-Token($u){ (Invoke-RestMethod -Method Post -Uri http://localhost:5001/token `
  -ContentType "application/json" -Body "{`"username`":`"$u`",`"password`":`"pw`"}").access_token }

$alice = Get-Token alice
Invoke-RestMethod -Method Post -Uri http://localhost:8080/documents `
  -Headers @{ Authorization = "Bearer $alice" } `
  -ContentType "application/json" -Body '{"title":"My First Document"}'
```

> A `403`/`401` surfaces in PowerShell as a red error — that is the **correct**
> result for a denied/anonymous request, not a bug. Wrap in `try/catch` to read
> the JSON reason.

### Swagger (easiest)

1. http://localhost:5001/swagger → `POST /token` → copy `access_token`.
2. http://localhost:5002/swagger (or 5004) → **Authorize** → paste the token (no
   `Bearer ` prefix) → call the endpoints.
3. http://localhost:5003/swagger → `GET /audit` to see the trail.

## Where the audit data lives

Persisted in a **separate `audit` database inside the Postgres container** (the
worker creates it on startup). It survives restarts; `docker compose down -v`
wipes it. Query it via `GET /audit`; check integrity via `GET /audit/verify`
(editing any row directly in the DB makes verify report `valid:false` at the
tampered sequence).

## Adding another microservice (the point of the shell)

Proven with `Accounts`. It takes **one new project + four config/data edits** —
the shell (gateway code, audit pipeline, auth library, Identity) never changes.

**🟢 NEW — the service** (`src/<Name>/`, ~90% copied from `src/Documents`):
1. Project referencing `Platform.Authorization`, `Platform.Audit.Outbox`,
   `Platform.Audit.Contracts`.
2. `Program.cs`: `AddJwtBearer` (same issuer/audience/key), `AddPlatformAuthorization()`,
   `app.UsePlatformTenantContext()`, register `OutboxRelay<YourDbContext>`.
3. `DbContext : IOutboxDbContext` with an `Outbox` set alongside your business tables.
4. Each handler: `await policy.EnforceAsync("<resource>:<action>", ...)`, then write
   the business change **and** `audit.Record(...)` under one `SaveChangesAsync`.

**🟡 EDITED — four touch points:**
1. `Platform.Authorization/PolicyDecisionPoint.cs` — add the new `<resource>:<action>` rules.
2. `Gateway/appsettings.json` — add a route + cluster pointing at the new service.
3. `docker-compose.yml` — add the service block (+ its DB connection string).
4. `YarpPlatform.sln` — register the project.

**🔴 UNCHANGED:** Gateway code, Audit Worker, Identity, the three shared libraries'
code, and existing feature services. The new service inherits authn, RBAC, tenant
isolation, and the audit pipeline for free.

## Before production

- Replace the shared HS256 secret with the Identity service's **asymmetric** keys +
  JWKS (`Jwt:Authority` path in the gateway is already wired for this).
- Replace `RoleBasedPolicyDecisionPoint` with a central policy engine (OPA/Cedar).
- Make the audit store **INSERT/SELECT-only at the DB level** (no UPDATE/DELETE);
  consider a WORM/ledger store and external notarization of the chain head.
- Use EF **migrations** instead of `EnsureCreated`; give each tenant its own DB/schema.
- Add a **dead-letter queue** + poison-message policy on the audit consumer.
- Lock `GET /audit` behind an auditor-only policy, scoped per tenant.
- **mTLS / network policy** so feature services are reachable ONLY via the gateway;
  gate Swagger and direct ports out of production.
- Secrets from a vault (not compose env); TLS to DB and broker; OpenTelemetry tracing.
```
