# Meridian Orchestrator

ASP.NET Core 11 routing service for three server-side clients. No database or
conversation storage. Technical and digital hygiene answers use distinct NVIDIA
NIM prompts. Legal answers come from Law API, preserving its sources and claims.
Only send questions authorized for external processing. This API performs no
writes or autonomous actions. Keep all keys on trusted servers.

## Structure

- `src/Meridian.Api`: ASP.NET Core endpoints, authentication and composition.
- `src/Meridian.Application`: routing rules and contracts.
- `src/Meridian.Infrastructure`: Law and NVIDIA adapters.
- `tests/smoke.py`: deployed HTTP checks.
- `deploy/auth/`: separate Keycloak stack and initial realm.

## Run

Provide a mode-0600 `.env` in the stack directory with `Sites__law`, `Sites__tech`,
`Sites__hygiene` (three different random hex secrets, 32 random bytes each),
`AI__Nvidia__ApiKey`, `AI__DefaultModel` and `Law__AccessKey`. Use the same
NIM credential as Law. Set `Law__BridgeKey` only after enabling the Law bridge
and provisioning its separate orchestrator credential. Rotate both deployments
together when changing NIM credentials. Docker Compose sets `Law__BaseUrl`;
override it with `Law__BaseUrl` for a different HTTPS origin (no path, query,
fragment or user info). All service and site keys must be distinct. The default
NIM model is `nvidia/nemotron-3.5-lightning-30b-a3b`.

```sh
docker compose up -d --build
python3 tests/smoke.py
# Optional: paid requests with synthetic questions
python3 tests/smoke.py --live
```

Bind the HTTPS reverse proxy to `127.0.0.1:18082`. Keep the container port private.
The Dockge stack directory must contain the source files, Dockerfile, compose.yaml,
.dockerignore and server-only .env. Rebuild after changing code.

## HTTP

`POST /api/orchestrator/ask` requires the calling site's `X-Agent-Key` and JSON:

```json
{"site":"tech","question":"What is a CPU?","target":"auto","language":"en"}
```

`site` is `law`, `tech` or `hygiene`. `target` accepts these names or `auto`
(default: classify with NIM). `language`: `en`, `uk`, `ru`. If absent, use
`Accept-Language` by preference, then English. Optional
`country` is a two-letter code for Law. Questions contain 1–2000 characters.
Response: `{agent,result}`, where `result` is text for tech/hygiene and a Law
response object for law. 400 invalid input, 401 bad key, 403 site mismatch,
429 capacity (10/min per site, 3 concurrent overall), 502 upstream failure,
504 timeout. Law 400 and 503 retain their status; Law 404 returns
`404 {"error":"no_sources"}`. An incomplete answer or a claim referencing
an unknown citation results in 502. A valid insufficient-evidence answer
can have empty `sources` and `claims`. The entire request has a 150-second
budget, classification at most 25 seconds and each HTTP call at most 125
seconds. Never embed `X-Agent-Key` in browser code.
One site can use all three slots when idle. Each authenticated site can queue
three more requests for up to five seconds within the 150-second budget.
On release, the site with the fewest active requests goes first, with FIFO
for ties. Overflow and queue timeout return 429 without calling an upstream.
The per-site minute limit counts requests before queue admission.
Each direct NVIDIA call retries HTTP 429 up to three times after 1, 2 and
4 seconds plus 0–200 ms jitter. `Retry-After` takes precedence when longer.
Once the 15-second delay budget or attempts run out, the client receives 429.
Law handles its own retries; its 429 is passed through immediately.
Law and this service share one NIM credential and quota. Their limits stay
per-service (Law: 10/min and 2 concurrent per instance; here: 10/min per
site and 3 concurrent overall); there is no cross-process limiter, and a
shared store is deliberately not introduced. Provider-side HTTP 429 with
bounded retries is the last-resort coordination. If quota pressure appears,
watch NVIDIA usage and lower the per-service limits instead of adding
infrastructure. Rotate both deployments together when changing NIM
credentials so neither service keeps exhausting the shared budget.
Run HTTP tests with `dotnet test Meridian.slnx -c Release` and adapter checks
with `dotnet run --project tests/RetryChecks`. Both use synthetic responses.
Set `NVIDIA_TEST_API_KEY` to enable paid routing and answering of one technical question through the
local API. CI uses this optional repository secret only on pushes to `main`.
A failed live check blocks deployment. Pull requests use simulated responses.

`GET /health` checks the process. `/health/ready` and `/api/agents/status`
use a Law readiness probe every 30 seconds, including the heartbeat if enabled.
Only a complete probe counts; a failure clears readiness immediately and a
stale success expires after 90 seconds.
The count covers the external Law service only. Local prompts have no independent
heartbeat. Readiness does not consume NIM credits or guarantee provider availability.

The .NET meter `Meridian.Routing` records completed router calls and latency
(`meridian.requests`, `meridian.duration` in seconds, by agent and status)
and `meridian.nvidia.retries`. These exclude requests rejected by middleware
and client cancellations. Collect them with a .NET metrics listener. No question
text, account identifiers or tokens are included in metric labels.

## Single sign-on

Run `deploy/auth` as a separate stack with private, randomly generated
`DB_PASSWORD` and, for initial provisioning, `ADMIN_PASSWORD` in its own `.env` (0600). Back up the
PostgreSQL volume. The initial realm is imported only when absent. Configure
the exact HTTPS callbacks and web origins of `meridian-law`, `meridian-tech` and
`meridian-hygiene` before sign-in. No wildcard redirects. Each client uses code
flow with PKCE S256 and has its own API audience. Run `python3 registration.py`
in the auth stack after realm import to configure the user profile. Users can
register at https://auth.samedy.xyz/realms/meridian/account/ with a username
and a password (minimum 14 characters). No email recovery is available.
Create a permanent MFA-protected administrator and retire the bootstrap account.
Publish only `/realms/meridian/*` and `/resources/*` over HTTPS; keep the management
port, admin API and master realm private.

For optional legacy invitations, run `cd ~/meridian-auth` then `python3 invite.py` in a private
interactive terminal. This creates an account, without sending email. Verify
the recipient independently, deliver the temporary password privately and
disable unclaimed accounts. The first login requires a password change.
Save the temporary password privately before typing `CREATE`. If the connection
breaks, inspect the account in the private admin console before retrying. If
there is any doubt about its identity or the outcome, withhold the password.
For a verified, unclaimed invitation, reset the password as temporary in
Keycloak and deliver only the replacement. Never reset a claimed account as
part of an invitation retry.

See [account recovery and MFA](deploy/auth/OPERATIONS.md), [release automation](deploy/RELEASE.md)
and [metrics collection](deploy/METRICS.md). The initial realm adds `meridian-consents`
to tech and hygiene access tokens. Existing realms need the same audience mapper
on both clients; set Law `Bridge__ConsentAudience=meridian-consents` to enable it.
This audience grants no chat access.

Only the read-only realm check is scheduled. Automatic invitation expiry is
disabled. See [account operations](deploy/auth/OPERATIONS.md).

### Local SSO acceptance

With Docker, Node 22 and Chromium installed, run from the repository root:

```sh
npm install --no-save --package-lock=false --ignore-scripts playwright-core@1.56.1
CHROMIUM=/usr/bin/chromium node tests/sso.cjs
```

This imports a temporary copy of the realm into a disposable Keycloak 26.8.4
container with HTTP on loopback, synthetic credentials and local callbacks.
It registers once and uses `prompt=none` for the other two clients. The test
checks the authorization code exchange with PKCE, account continuity and
access token audiences. It does not configure real web origins, test the
production proxy or change an existing realm.
