# Keycloak account operations

Run `python3 registration.py` on the host after import with owner credentials.
Self-registration uses username and password. Email and names are admin-only.
The invitation tools below are optional. Public usernames do not prove identity.

Run `invite.py` only from an interactive terminal on the Docker host. The
normal flow creates a new account with the `meridianInviteProvisioned=v1`
attribute, `emailVerified=false`, and the required `UPDATE_PASSWORD` action.
Keep the generated temporary password private and deliver it only to the
verified recipient.

## Automated invitation lifecycle

`invite_policy.py` disables provably unaccepted invitations once they outlive
their window, so access expiry does not depend on manual remembering. It
touches only accounts with the `meridianInviteProvisioned=v1` marker,
`emailVerified=false` and a pending `UPDATE_PASSWORD` action; claimed accounts
are never modified. Disabling is one-way from the script's perspective: it
revokes sign-in, keeps the account for audit, and reactivation stays a manual,
identity-verified administrator action (`invite.py --reissue` intentionally
refuses disabled accounts).

One-time setup by the owner (never automated by the script itself):

1. In the private Keycloak administration console, create the confidential
   client `meridian-auth-automation` in the `meridian` realm with
   *Service accounts enabled* and assign exactly these `realm-management`
   roles to its service account: `view-realm`, `view-clients`, `view-users`,
   `query-users`, `manage-users`. Do not assign `realm-admin` or any
   master-realm role. `view-clients` is read-only; the drift check needs it
   to list clients.
   Since Keycloak 26.8.2 (CVE-2026-19688) the Admin REST API also requires the
   built-in `kc-admin-api` client scope on the client: without it every service
   token is rejected with `401` even when the roles are correct. Assign it as a
   default scope (console: the client's *Client scopes* tab → *Add client
   scope* → `kc-admin-api` → *Default*; or
   `PUT /admin/realms/{realm}/clients/{client-uuid}/default-client-scopes/{scope-uuid}`).
   The client is part of `meridian-realm.json`, so hosts that imported the
   realm already have it and the drift check covers it; a fresh import still
   needs the secret generated once (console or `client-secret` endpoint).
2. Store the client credentials in `/etc/meridian-auth/automation.env`
   (root-owned, mode 0600), never in a repository, image or log:

   ```dotenv
   MERIDIAN_AUTH_CLIENT_ID=meridian-auth-automation
   MERIDIAN_AUTH_CLIENT_SECRET=<client secret>
   ```

3. Add cron entries on the auth host (example, adjust user and paths):

   ```cron
   17 3 * * * root . /etc/meridian-auth/automation.env && cd /home/meridian-auth && /usr/bin/python3 invite_policy.py --apply >> /var/log/meridian-invites.log 2>&1
   45 4 * * * root . /etc/meridian-auth/automation.env && cd /home/meridian-auth && /usr/bin/python3 check_realm.py >> /var/log/meridian-realm-check.log 2>&1
   ```

On systems without cron (for example NixOS with cron disabled), use systemd
timers instead: two oneshot services that read the same env file via
`EnvironmentFile`, enabled with `systemctl enable --now
meridian-invite-expire.timer meridian-realm-check.timer`.

Without the environment variables the scripts require an interactive terminal
and fall back to the bootstrap or permanent-administrator login, the same
path as `invite.py`. Run a dry run first (`invite_policy.py` without
`--apply`) to review candidates. A single `--revoke EMAIL` also requires
`--apply` to make changes. The script rechecks the account immediately before
disabling it. Keycloak offers no conditional PUT: a concurrent acceptance
between GET and PUT can still require manual recovery. Check any `pending`
entry without a corresponding `disabled` result against Keycloak before retrying.
Both entries are appended to `audit.jsonl`
next to the script (mode 0600) with UTC time, user id, username and reason;
review it periodically. Residual risk: the `manage-users` role could in
principle change other realm accounts' passwords, so rotate the automation
secret on a fixed schedule (for example every 90 days), keep the client
realm-scoped and alert on audit entries you did not cause.

## Configuration drift check

`check_realm.py` is read-only and compares the live realm with the committed
`meridian-realm.json`: registration stays open, email reset stays off,
brute-force protection stays on, every browser client keeps PKCE S256, its
audience mappers and the flow flags, and redirect/web origins stay explicit
`https://` without wildcards. Exit code 0 means no drift; 1 means drift or an
unreadable realm, which cron can turn into an alert. A newly added legitimate
`meridian-*` client is reported until it is added to the template.

## Disaster recovery

- Back up the auth database regularly:
  `docker compose exec db pg_dump -U keycloak -Fc keycloak > keycloak-<date>.dump`,
  copy it off-host encrypted, and rehearse a restore into a disposable stack
  (the SSO acceptance test in `tests/sso.cjs` shows the disposable pattern).
- The realm definition itself lives in `meridian-realm.json` and is imported
  only when absent, so a restore keeps the live realm; re-verify it with
  `check_realm.py`.
- Losing all administrative access: restore the database, then start Keycloak
  with `ADMIN_PASSWORD` set. The bootstrap account is created when missing;
  use it to re-create a permanent MFA-protected administrator, verify that
  account, and disable the bootstrap again. This verified recovery path is a
  precondition for retiring the bootstrap deployment credentials.
- Automation never manages MFA and never touches the `master` realm. The
  owner's permanent administrator keeps its human-bound MFA; the automation
  service account is a separate, minimal, rotating credential.

Email recovery requires working realm SMTP and an admin-only user profile
attribute named `meridianInviteProvisioned` (single string, admin read/write,
no user write access). Verify that Keycloak persists it. Without SMTP or a
marker, verify identity and use the private admin console's manual procedure.
To recover an unaccepted invitation from the auth stack directory, use:

```sh
python3 invite.py --reissue
```

The script requires an exact, unique username/email match, the creation marker,
`emailVerified=false`, and `UPDATE_PASSWORD` still present. It refuses on any
missing or ambiguous evidence. After the operator types `REISSUE`, Keycloak
sends a 15-minute `UPDATE_PASSWORD` action link to the account email. No password
is reset or disclosed by this operation, avoiding the race where an invite is
accepted between inspection and password replacement. If the user was already
verified or the state is uncertain, do not alter the account; verify identity
and resolve it manually in the Keycloak administration console.

## Permanent MFA for an administrator

Set `ADMIN_PASSWORD` only for initial provisioning. Removing it from Compose
does not delete an existing Keycloak user. Once the bootstrap account is
disabled and the recovery procedure tested, remove the variable and recreate
the Keycloak container. Specify the permanent admin username when inviting.

From the private `master` realm console create a named, permanent administrator.
Assign only the required management roles, require `Configure OTP` on first
login, and test the new account's access to both realm administration and
invitation provisioning. After independently confirming recovery access,
disable the bootstrap account, revoke its sessions and retire its deployment
credentials. Never expose the master console through the public reverse proxy.

Enroll the administrator's own account from a trusted device using the
Keycloak account security page and a locally held authenticator. Confirm the
new factor works in a separate session before ending the current admin session.
Keep a separately controlled, tested recovery administrator available so MFA
enrollment cannot lock out all administrative access. Do not copy, send, log,
or paste the OTP seed, QR code, recovery codes, or passwords into tickets,
chat, environment files, or this script. Store any recovery material only in
the organization's approved secret manager and verify the recovery procedure
without removing the working admin session.
