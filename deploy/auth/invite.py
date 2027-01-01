"""Create one invited user from an interactive SSH terminal on the Docker host."""
import getpass
import json
import secrets
import subprocess
import sys
import urllib.error
import urllib.parse
import urllib.request


def request(path, data, bearer=None):
    headers = {"X-Forwarded-Proto": "https", "X-Forwarded-Host": "auth.samedy.xyz"}
    if bearer:
        headers["Authorization"] = "Bearer " + bearer
        headers["Content-Type"] = "application/json"
        body = json.dumps(data)
    else:
        headers["Content-Type"] = "application/x-www-form-urlencoded"
        body = urllib.parse.urlencode(data)
    req = urllib.request.Request("http://127.0.0.1:18083" + path, body.encode(), headers)
    with urllib.request.urlopen(req, timeout=15) as response:
        return response.read()


if __name__ == "__main__":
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
        temporary = secrets.token_urlsafe(24)
        print("Save this temporary password privately before creating the account:", temporary)
        if input("Type CREATE after saving it: ").strip() != "CREATE":
            sys.exit("Cancelled. No account created.")
        request("/admin/realms/meridian/users", dict(
            username=email, email=email, enabled=True, emailVerified=False,
            requiredActions=["UPDATE_PASSWORD"],
            credentials=[dict(type="password", value=temporary, temporary=True)]), token)
    except urllib.error.HTTPError as e:
        sys.exit(f"Keycloak returned HTTP {e.code}. Do not deliver credentials. Verify the account in Keycloak.")
    except (OSError, ValueError, KeyError):
        sys.exit("Request outcome unknown. Verify the account in Keycloak before retrying or delivering credentials.")
    print("Account created. Deliver the saved password privately to the verified recipient.")
