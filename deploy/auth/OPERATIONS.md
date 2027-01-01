# Keycloak account operations

Run `invite.py` only from an interactive terminal on the Docker host. The
normal flow creates a new account with the `meridianInviteProvisioned=v1`
attribute, `emailVerified=false`, and the required `UPDATE_PASSWORD` action.
Keep the generated temporary password private and deliver it only to the
verified recipient.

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
