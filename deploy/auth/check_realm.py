"""Read-only configuration drift check for the Meridian realm.

Compares the live Keycloak realm with the committed ``meridian-realm.json``
on the security-relevant settings: username registration stays open, self-service
password reset stays closed, brute-force protection stays on, and every
client keeps PKCE S256 with its audience mappers. Redirect URIs and web
origins cannot be equal to the template (the server copy carries real
values), so they are only checked for scheme and wildcard safety.

Suitable for cron: exit code 0 means no drift, 1 means drift or an
unreadable configuration. The script performs GET requests only.
"""
import argparse
import json
import os
import sys
from urllib.parse import urlsplit

try:
    from deploy.auth import kcadmin
except ImportError:  # flat server layout: script and kcadmin.py side by side
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import kcadmin

TEMPLATE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "meridian-realm.json")

# Settings that must match the committed template exactly.
FLAT_KEYS = (
    "realm", "enabled", "registrationAllowed", "resetPasswordAllowed",
    "registrationEmailAsUsername", "verifyEmail",
    "loginWithEmailAllowed", "duplicateEmailsAllowed", "bruteForceProtected",
    "sslRequired", "accessTokenLifespan", "passwordPolicy",
    "internationalizationEnabled", "defaultLocale", "supportedLocales",
)
CLIENT_FLAGS = ("publicClient", "standardFlowEnabled", "implicitFlowEnabled",
                "directAccessGrantsEnabled", "enabled")


def audiences_of(client):
    return sorted(
        mapper["config"].get("included.custom.audience", "")
        for mapper in client.get("protocolMappers", [])
        if mapper.get("protocolMapper") == "oidc-audience-mapper"
        and mapper.get("config", {}).get("access.token.claim") == "true"
        and mapper.get("protocol") == "openid-connect")


def origins_safe(values, *, redirect=False):
    if not isinstance(values, list) or not values:
        return False
    for value in values:
        if (not isinstance(value, str) or any(c.isspace() or c in "*\\#" for c in value)):
            return False
        try:
            uri = urlsplit(value)
            if (uri.scheme != "https" or not uri.hostname or uri.username is not None
                    or uri.port == 0 or (not redirect and (uri.path or uri.query))):
                return False
        except ValueError:
            return False
    return True


def check(realm_expected, clients_expected, live_realm, live_clients):
    """Return a list of drift descriptions; empty means no drift."""
    drift = []
    live_by_id = {client.get("clientId"): client for client in live_clients
                  if isinstance(client, dict)}
    for key in FLAT_KEYS:
        if key not in realm_expected:
            continue
        expected, actual = realm_expected[key], live_realm.get(key)
        if key == "supportedLocales" and isinstance(expected, list) and isinstance(actual, list):
            # Locale order carries no meaning; compare as sets.
            expected, actual = sorted(expected), sorted(actual)
        if expected != actual:
            drift.append(f"realm {key}: expected {expected!r}, got {actual!r}")
    for expected in clients_expected:
        client_id = expected["clientId"]
        live = live_by_id.get(client_id)
        if live is None:
            drift.append(f"client {client_id}: missing")
            continue
        for flag in CLIENT_FLAGS:
            if live.get(flag) != expected.get(flag):
                drift.append(f"client {client_id} {flag}: expected {expected.get(flag)!r}, got {live.get(flag)!r}")
        pkce = (live.get("attributes") or {}).get("pkce.code.challenge.method")
        if bool(live.get("serviceAccountsEnabled")) != bool(expected.get("serviceAccountsEnabled")):
            drift.append(f"client {client_id} serviceAccountsEnabled mismatch")
        if expected["publicClient"] and pkce != "S256":
            drift.append(f"client {client_id} pkce.code.challenge.method: expected 'S256', got {pkce!r}")
        expected_audiences = audiences_of(expected)
        live_audiences = audiences_of(live)
        if expected_audiences != live_audiences:
            drift.append(f"client {client_id} audiences: expected {expected_audiences}, got {live_audiences}")
        if not expected["publicClient"]:
            if live.get("redirectUris") or live.get("webOrigins"):
                drift.append(f"client {client_id}: automation must have no browser URLs")
            continue
        if not origins_safe(live.get("redirectUris"), redirect=True):
            drift.append(f"client {client_id} redirectUris: only explicit https:// origins are allowed")
        if not origins_safe(live.get("webOrigins") or []):
            drift.append(f"client {client_id} webOrigins: only explicit https:// origins are allowed")
    for client_id in live_by_id:
        if client_id.startswith("meridian-") and client_id not in {c["clientId"] for c in clients_expected}:
            drift.append(f"client {client_id}: unexpected meridian client")
    return drift


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--template", default=TEMPLATE, help="committed realm JSON to compare against")
    parser.add_argument("--base-url", default=None, help="override the Keycloak loopback URL")
    args = parser.parse_args(argv)

    try:
        with open(args.template, encoding="utf-8") as handle:
            template = json.load(handle)
        token = kcadmin.admin_token(args.base_url)
        live_realm = json.loads(kcadmin.request(
            "/admin/realms/" + kcadmin.REALM, None, token, method="GET", base=args.base_url))
        live_clients = json.loads(kcadmin.request(
            "/admin/realms/" + kcadmin.REALM + "/clients", None, token, method="GET", base=args.base_url))
        if not isinstance(live_clients, list):
            raise ValueError("Unexpected client list response.")
        drift = check(template, template.get("clients", []), live_realm, live_clients)
    except ValueError as error:
        print(f"DRIFT check failed: {error}")
        return 1
    except (OSError, KeyError, json.JSONDecodeError) as error:
        print(f"DRIFT check failed: {kcadmin.http_error(error)} ({error.__class__.__name__})")
        return 1

    if drift:
        for line in drift:
            print("DRIFT " + line)
        return 1
    print("No configuration drift detected.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
