"""Automated invitation lifecycle for the Meridian realm.

Disables provably unaccepted invitations that have outlived their window,
so access does not depend on someone remembering to revoke them. Runs from
cron on the Docker host with the dedicated service account (see
OPERATIONS.md) or interactively for the owner.

Safety rules, identical to invite.py's reissue guard:

- only accounts carrying the ``meridianInviteProvisioned=v1`` marker,
  ``emailVerified=false`` and a pending ``UPDATE_PASSWORD`` action are
  eligible; recheck immediately before PUT (Keycloak has no atomic conditional update);
- disabling is one-way and reversible only by an administrator: it revokes
  sign-in but keeps the account for audit and reissuing;
- every change is appended to ``audit.jsonl`` next to this script;
- the script never enables accounts, resets passwords or alters roles.
"""
import argparse
import datetime
import json
import os
import sys
import time
import urllib.parse

try:
    from deploy.auth import kcadmin
except ImportError:  # flat server layout: script and kcadmin.py side by side
    sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
    import kcadmin

AUDIT_FILE = os.path.join(os.path.dirname(os.path.abspath(__file__)), "audit.jsonl")


def now_ms():
    return int(time.time() * 1000)


def is_stale(user, max_age_days, now):
    created = user.get("createdTimestamp")
    return (isinstance(created, int) and created > 0
            and now - created >= max_age_days * 86_400_000)


def collect_stale(token, max_age_days, base=None):
    now = now_ms()
    stale = []
    for user in kcadmin.realm_users(token, base):
        if kcadmin.unaccepted_invite(user) and is_stale(user, max_age_days, now):
            stale.append(user)
    return sorted(stale, key=lambda user: user["createdTimestamp"])


def disable(token, user, base=None):
    kcadmin.request("/admin/realms/" + kcadmin.REALM + "/users/" + user["id"],
                    {"enabled": False}, token, method="PUT", base=base)


def find_invite_by_email(token, email, base=None):
    users = json.loads(kcadmin.request(
        "/admin/realms/" + kcadmin.REALM + "/users?"
        + urllib.parse.urlencode({"username": email, "exact": "true"}),
        None, token, method="GET", base=base))
    if not isinstance(users, list) or len(users) != 1 or users[0].get("username") != email:
        raise ValueError("Could not prove that exactly one account exists for this address.")
    return users[0]


def utc_now():
    return datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--max-age-days", type=int, default=7,
                        help="disable unaccepted invitations older than this (default 7)")
    parser.add_argument("--apply", action="store_true",
                        help="disable the stale invitations; without it the run is a dry run")
    parser.add_argument("--revoke", metavar="EMAIL",
                        help="disable one provably unaccepted invitation instead of scanning")
    parser.add_argument("--audit-file", default=AUDIT_FILE)
    parser.add_argument("--base-url", default=None, help="override the Keycloak loopback URL")
    args = parser.parse_args(argv)
    if args.max_age_days < 1:
        parser.error("--max-age-days must be at least 1")

    try:
        token = kcadmin.admin_token(args.base_url)
        if args.revoke:
            user = find_invite_by_email(token, args.revoke, args.base_url)
            if not kcadmin.unaccepted_invite(user):
                kcadmin.fail("Account is not a provably unaccepted invitation; refusing.")
            targets = [user]
        else:
            targets = collect_stale(token, args.max_age_days, args.base_url)
            if not targets:
                print("No stale unaccepted invitations.")
                return 0
            print(f"{'Stale unaccepted invitations:' if not args.apply else 'Disabling:'}")
            now = now_ms()
            for user in targets:
                age = (now - user["createdTimestamp"]) // 86_400_000
                print(f"  {user.get('username')} (created {age} days ago)")
        if not args.apply:
            print("Dry run. Re-run with --apply to disable these accounts.")
            return 0
        for user in targets:
            current = json.loads(kcadmin.request(
                f"/admin/realms/{kcadmin.REALM}/users/{user['id']}", None, token,
                method="GET", base=args.base_url))
            if (not kcadmin.unaccepted_invite(current) or current["id"] != user["id"]
                    or current.get("username") != user.get("username")
                    or (not args.revoke and not is_stale(current, args.max_age_days, now_ms()))):
                print("Skipped invitation: account state changed.")
                continue
            event = {
                "action": "revoke" if args.revoke else "expire",
                "user_id": user["id"], "username": user.get("username"),
                "reason": "manual" if args.revoke else f"unaccepted over {args.max_age_days} days",
            }
            kcadmin.write_audit(args.audit_file, dict(event, utc=utc_now(), status="pending"))
            disable(token, current, args.base_url)
            kcadmin.write_audit(args.audit_file, dict(event, utc=utc_now(), status="disabled"))
            print(f"Disabled {user.get('username')}.")
        return 0
    except ValueError as error:
        kcadmin.fail(str(error))
    except (OSError, KeyError, json.JSONDecodeError) as error:
        kcadmin.fail(kcadmin.http_error(error) + f" ({error.__class__.__name__})")


if __name__ == "__main__":
    sys.exit(main())
