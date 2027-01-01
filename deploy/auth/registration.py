"""One-time owner setup for username-only registration, via private Keycloak."""
import json
import kcadmin

TITLES = {
    "en": {
        "loginAccountTitle": "Sign in to Meridian. One account for Law, Tech and Hygiene.",
        "registerTitle": "Create one account for Law, Tech and Hygiene. Already use one of these sites? Sign in.",
    },
    "ru": {
        "loginAccountTitle": "Вход в Meridian. Один аккаунт для Law, Tech и Hygiene.",
        "registerTitle": "Один аккаунт для Law, Tech и Hygiene. Уже зарегистрированы на одном из сайтов? Просто войдите.",
    },
    "uk": {
        "loginAccountTitle": "Вхід у Meridian. Один обліковий запис для Law, Tech і Hygiene.",
        "registerTitle": "Один обліковий запис для Law, Tech і Hygiene. Уже зареєстровані на одному із сайтів? Просто увійдіть.",
    },
}


def apply_titles(token, base=None):
    for locale, titles in TITLES.items():
        path = "/admin/realms/meridian/localization/" + locale
        kcadmin.request(path, titles, token, method="POST", base=base)
        actual = json.loads(kcadmin.request(path, None, token, method="GET", base=base))
        if any(actual.get(key) != value for key, value in titles.items()):
            raise RuntimeError("Missing account message: " + locale)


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
    apply_titles(token, base)


if __name__ == "__main__":
    apply(kcadmin.interactive_token())
