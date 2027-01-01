"""Create one invited user from an interactive SSH terminal on the Docker host."""
import getpass
import json
import argparse
import secrets
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request


def request(path, data, bearer=None, method="POST"):
    headers = {"X-Forwarded-Proto": "https", "X-Forwarded-Host": "auth.samedy.xyz"}
    if bearer:
        headers["Authorization"] = "Bearer " + bearer
        headers["Content-Type"] = "application/json"
        body = None if data is None else json.dumps(data)
    else:
        headers["Content-Type"] = "application/x-www-form-urlencoded"
        body = urllib.parse.urlencode(data).encode()
    req = urllib.request.Request("http://127.0.0.1:18083" + path,
                                 None if body is None else body.encode() if isinstance(body, str) else body,
                                 headers, method=method)
    with urllib.request.urlopen(req, timeout=15) as response:
        return response.read()


def reissue(email, token, confirm=input):
    """Send a fresh password-setup link, without changing the account password."""
    users = json.loads(request(
        "/admin/realms/meridian/users?" + urllib.parse.urlencode({"username": email, "exact": "true"}),
        None, token, method="GET"))
    if not isinstance(users, list) or len(users) != 1:
        raise ValueError("Could not prove that exactly one invited account exists.")
    user = users[0]
    if (not isinstance(user, dict) or not user.get("id") or user.get("enabled") is not True
            or user.get("username") != email or user.get("email") != email
            or user.get("emailVerified") is not False
            or not isinstance(user.get("requiredActions"), list) or "UPDATE_PASSWORD" not in user["requiredActions"]
            or not isinstance(user.get("attributes"), dict)
            or user["attributes"].get("meridianInviteProvisioned") != ["v1"]):
        raise ValueError("Account is not provably an unaccepted invite; refusing.")
    if confirm(f"Send a password-setup link to {email}? Type REISSUE to confirm: ").strip() != "REISSUE":
        raise ValueError("Cancelled. No changes made.")
    request("/admin/realms/meridian/users/" + urllib.parse.quote(user["id"], safe="")
            + "/execute-actions-email?lifespan=900", ["UPDATE_PASSWORD"], token, method="PUT")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--reissue", action="store_true",
                        help="send a password-setup link for a provably unaccepted invite")
    args = parser.parse_args()
    if not sys.stdout.isatty() or not sys.stdin.isatty():
        sys.exit("Use an interactive terminal.")
    email = input("Invited user's email: ").strip()
    if email.count("@") != 1 or any(c.isspace() for c in email) or not all(email.split("@")):
        sys.exit("Invalid email.")
    admin = input("Admin username [bootstrap]: ").strip() or "bootstrap"
    password = (subprocess.check_output(["docker", "compose", "exec", "-T", "keycloak",
                                        "printenv", "KC_BOOTSTRAP_ADMIN_PASSWORD"], text=True).strip()
                if admin == "bootstrap" else getpass.getpass("Admin password: "))
    form = dict(client_id="admin-cli", grant_type="password", username=admin, password=password)
    if admin != "bootstrap":
        form["totp"] = getpass.getpass("Admin OTP: ")
    try:
        token = json.loads(request("/realms/master/protocol/openid-connect/token", form))["access_token"]
        if args.reissue:
            reissue(email, token)
            print("Password-setup link requested. No password was changed.")
            sys.exit(0)
        temporary = secrets.token_urlsafe(24)
        print("Save this temporary password privately before creating the account:", temporary)
        if input("Type CREATE after saving it: ").strip() != "CREATE":
            sys.exit("Cancelled. No account created.")
        request("/admin/realms/meridian/users", dict(
            username=email, email=email, enabled=True, emailVerified=False,
            attributes={"meridianInviteProvisioned": ["v1"]},
            requiredActions=["UPDATE_PASSWORD"],
            credentials=[dict(type="password", value=temporary, temporary=True)]), token)
    except urllib.error.HTTPError as e:
        sys.exit(f"Keycloak returned HTTP {e.code}. Do not deliver credentials. Verify the account in Keycloak.")
    except (OSError, ValueError, KeyError):
        sys.exit("Request outcome unknown. Verify the account in Keycloak before retrying or delivering credentials.")
    print("Account created. Deliver the saved password privately to the verified recipient.")
