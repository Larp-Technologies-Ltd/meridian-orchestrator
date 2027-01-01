"""One-time owner setup for username-only registration, via private Keycloak."""
import json
import kcadmin


def apply(token, base=None):
    realm = "/admin/realms/meridian"
    profile = realm + "/users/profile"

    def read(path):
        return json.loads(kcadmin.request(path, None, token, method="GET", base=base))

    def update(path, data):
        kcadmin.request(path, data, token, method="PUT", base=base)

    settings = dict(registrationAllowed=True, registrationEmailAsUsername=False,
                    loginWithEmailAllowed=False, verifyEmail=False,
                    resetPasswordAllowed=False, bruteForceProtected=True)
    current = read(realm)
    if current.get("loginWithEmailAllowed"):
        # Existing invitees use their address as their actual username.
        for user in kcadmin.realm_users(token, base):
            if user.get("email") and user["email"].casefold() != user["username"].casefold():
                raise RuntimeError("Review existing email aliases before switching to username login.")
    data = read(profile)
    for attr in data["attributes"]:
        if attr["name"] in ("email", "firstName", "lastName"):
            attr.pop("required", None)
            attr["permissions"] = {"view": ["admin"], "edit": ["admin"]}
    update(profile, data)
    saved = read(profile)
    for name in ("email", "firstName", "lastName"):
        attr = next(a for a in saved["attributes"] if a["name"] == name)
        if attr.get("required") or attr["permissions"] != {"view": ["admin"], "edit": ["admin"]}:
            raise RuntimeError("Profile change did not persist")
    update(realm, settings)
    live = read(realm)
    if any(live.get(k) != v for k, v in settings.items()):
        raise RuntimeError("Realm change did not persist")


if __name__ == "__main__":
    apply(kcadmin.interactive_token())
