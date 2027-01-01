"""Shared read/admin helpers for Meridian Keycloak automation scripts.

All scripts talk to the auth stack over loopback (default
http://127.0.0.1:18083) on the Docker host. Two credential modes exist:

1. Service account (for cron): ``MERIDIAN_AUTH_CLIENT_ID`` and
   ``MERIDIAN_AUTH_CLIENT_SECRET`` environment variables of a dedicated
   confidential client with the minimum management roles documented in
   OPERATIONS.md. The secret must never be written to source control.
2. Interactive fallback (for the owner): the bootstrap account read from
   the auth stack container, or a permanent administrator username with
   password and OTP. Never automate this mode.

No token, password or OTP is ever printed or logged.
"""
import getpass
import json
import os
import subprocess
import urllib.error
import urllib.parse
import urllib.request

DEFAULT_BASE_URL = "http://127.0.0.1:18083"
REALM = "meridian"


def base_url() -> str:
    return os.environ.get("MERIDIAN_AUTH_BASE_URL", DEFAULT_BASE_URL)


def request(path, data, bearer=None, method="POST", base=None):
    headers = {"X-Forwarded-Proto": "https", "X-Forwarded-Host": "auth.samedy.xyz"}
    if bearer:
        headers["Authorization"] = "Bearer " + bearer
        headers["Content-Type"] = "application/json"
        body = None if data is None else json.dumps(data)
    else:
        headers["Content-Type"] = "application/x-www-form-urlencoded"
        body = urllib.parse.urlencode(data).encode()
    req = urllib.request.Request((base or base_url()) + path,
                                 None if body is None else body.encode() if isinstance(body, str) else body,
                                 headers, method=method)
    with urllib.request.urlopen(req, timeout=15) as response:
        return response.read()


def service_token(base=None):
    """Client-credentials token for the dedicated automation client."""
    client_id = os.environ.get("MERIDIAN_AUTH_CLIENT_ID", "")
    secret = os.environ.get("MERIDIAN_AUTH_CLIENT_SECRET", "")
    if not client_id or not secret:
        raise ValueError("Set MERIDIAN_AUTH_CLIENT_ID and MERIDIAN_AUTH_CLIENT_SECRET for non-interactive runs.")
    token = json.loads(request("/realms/" + REALM + "/protocol/openid-connect/token", dict(
        grant_type="client_credentials", client_id=client_id, client_secret=secret), base=base))["access_token"]
    return token


def interactive_token(base=None):
    """Owner-only fallback mirroring invite.py: bootstrap or permanent admin."""
    admin = input("Admin username [bootstrap]: ").strip() or "bootstrap"
    password = (subprocess.check_output(["docker", "compose", "exec", "-T", "keycloak",
                                         "printenv", "KC_BOOTSTRAP_ADMIN_PASSWORD"], text=True).strip()
                if admin == "bootstrap" else getpass.getpass("Admin password: "))
    form = dict(client_id="admin-cli", grant_type="password", username=admin, password=password)
    if admin != "bootstrap":
        form["totp"] = getpass.getpass("Admin OTP: ")
    return json.loads(request("/realms/master/protocol/openid-connect/token", form, base=base))["access_token"]


def admin_token(base=None):
    if os.environ.get("MERIDIAN_AUTH_CLIENT_ID") and os.environ.get("MERIDIAN_AUTH_CLIENT_SECRET"):
        return service_token(base)
    return interactive_token(base)


def realm_users(token, base=None):
    """All realm users, paginated. The realm is invite-only and stays small."""
    users = []
    first = 0
    while True:
        page = json.loads(request(
            "/admin/realms/" + REALM + "/users?" + urllib.parse.urlencode({"first": first, "max": 100}),
            None, token, method="GET", base=base))
        if not isinstance(page, list):
            raise ValueError("Unexpected user list response.")
        users.extend(page)
        if len(page) < 100:
            return users
        first += 100


def unaccepted_invite(user):
    """True only for a provably unaccepted invitation created by invite.py."""
    return (isinstance(user, dict) and bool(user.get("id")) and user.get("enabled") is True
            and user.get("emailVerified") is False
            and isinstance(user.get("requiredActions"), list)
            and "UPDATE_PASSWORD" in user["requiredActions"]
            and isinstance(user.get("attributes"), dict)
            and user["attributes"].get("meridianInviteProvisioned") == ["v1"])


def write_audit(path, entry):
    """Append one JSONL line with 0600 permissions; never store secrets."""
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_APPEND | os.O_NOFOLLOW, 0o600)
    with os.fdopen(fd, "a", encoding="utf-8") as audit:
        os.fchmod(fd, 0o600)
        audit.write(json.dumps(entry, sort_keys=True) + "\n")
        audit.flush()
        os.fsync(fd)


def fail(message):
    raise SystemExit(message)


def http_error(e):
    if isinstance(e, urllib.error.HTTPError):
        return f"Keycloak returned HTTP {e.code}."
    return "Request outcome unknown. Verify state in Keycloak before retrying."
