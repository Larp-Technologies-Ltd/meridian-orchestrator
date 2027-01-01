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
override it for a different HTTPS origin.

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
(default: classify with NIM). `language`: `en` (default), `uk`, `ru`. Optional
`country` is a two-letter code for Law. Questions contain 1–2000 characters.
Response: `{agent,result}`, where `result` is text for tech/hygiene and a Law
response object for law. 400 invalid input, 401 bad key, 403 site mismatch,
429 capacity (10/min per site, 3 concurrent overall), 502 upstream failure,
504 timeout. Never embed `X-Agent-Key` in browser code.
Each direct NVIDIA call retries HTTP 429 up to three times after 1, 2 and
4 seconds plus 0–200 ms jitter. `Retry-After` takes precedence when longer.
Once the 15-second delay budget or attempts run out, the client receives 429.
Law handles its own retries; its 429 is passed through immediately.
Run offline checks with `dotnet run --project tests/RetryChecks`.

`GET /health` checks the process. `/health/ready` and `/api/agents/status`
use a Law readiness probe every 30 seconds, including the heartbeat if enabled.
The count covers the external Law service only. Local prompts have no independent
heartbeat. Readiness does not consume NIM credits or guarantee provider availability.

## Single sign-on

Run `deploy/auth` as a separate stack with private, randomly generated
`DB_PASSWORD` and `ADMIN_PASSWORD` in its own `.env` (0600). Back up the
PostgreSQL volume. The initial realm is imported only when absent. Configure
the exact HTTPS callbacks and web origins of `meridian-law`, `meridian-tech` and
`meridian-hygiene` before sign-in. No wildcard redirects. Each client uses code
flow with PKCE S256 and has its own API audience. Registration is disabled.
Provision users through the private admin API with temporary passwords and
required password changes. For invitations by email configure SMTP first.
Create a permanent MFA-protected administrator and retire the bootstrap account.
Publish only `/realms/meridian/*` and `/resources/*` over HTTPS; keep the management
port, admin API and master realm private.

On the server, run `cd ~/meridian-auth` then `python3 invite.py` in a private
interactive terminal. This creates an account, without sending email. Verify
the recipient independently, deliver the temporary password privately and
disable unclaimed accounts. The first login requires a password change.
