import json
import unittest
from unittest.mock import patch

from deploy.auth import check_realm, kcadmin


def live_realm(template, **changes):
    realm = {key: template[key] for key in check_realm.FLAT_KEYS if key in template}
    realm.update(changes)
    return realm


def live_clients(template, redirect=None, origins=None):
    clients = json.loads(json.dumps(template["clients"]))
    for client in clients:
        if not client["publicClient"]:
            continue
        client["redirectUris"] = redirect or ["https://app.example.com/callback"]
        client["webOrigins"] = origins or ["https://app.example.com"]
    return clients


class CheckRealmTests(unittest.TestCase):
    def setUp(self):
        with open(check_realm.TEMPLATE, encoding="utf-8") as handle:
            self.template = json.load(handle)

    def run_check(self, realm, clients):
        with patch.object(kcadmin, "admin_token", return_value="token"), \
                patch.object(kcadmin, "request",
                             side_effect=[json.dumps(realm).encode(), json.dumps(clients).encode()]):
            return check_realm.main([])

    def test_missing_browser_settings_and_disabled_automation_are_drift(self):
        for key in ("webOrigins", "redirectUris", "serviceAccountsEnabled"):
            clients = live_clients(self.template)
            if key == "serviceAccountsEnabled":
                next(c for c in clients if not c["publicClient"])[key] = False
            else:
                next(c for c in clients if c["publicClient"])[key] = []
            self.assertEqual(self.run_check(live_realm(self.template), clients), 1)

    def test_matching_realm_has_no_drift(self):
        self.assertEqual(self.run_check(
            live_realm(self.template),
            live_clients(self.template)), 0)

    def test_closed_registration_is_drift(self):
        self.assertEqual(self.run_check(
            live_realm(self.template, registrationAllowed=False),
            live_clients(self.template)), 1)

    def test_missing_pkce_or_client_is_drift(self):
        clients = live_clients(self.template)
        for client in clients:
            if client["clientId"] == "meridian-law":
                client["attributes"] = {}
        self.assertEqual(self.run_check(live_realm(self.template), clients), 1)
        self.assertEqual(self.run_check(
            live_realm(self.template),
            [client for client in live_clients(self.template) if client["clientId"] != "meridian-tech"]), 1)

    def test_dropped_consent_audience_is_drift(self):
        clients = live_clients(self.template)
        for client in clients:
            if client["clientId"] == "meridian-hygiene":
                client["protocolMappers"] = [
                    mapper for mapper in client["protocolMappers"]
                    if mapper["config"].get("included.custom.audience") != "meridian-consents"]
        self.assertEqual(self.run_check(live_realm(self.template), clients), 1)

    def test_insecure_origins_are_drift(self):
        for origins in (["http://app.example.com"], ["https://*.example.com"], ["https://example.com/*"]):
            with self.subTest(origins=origins):
                self.assertEqual(self.run_check(
                    live_realm(self.template),
                    live_clients(self.template, origins=origins)), 1)

    def test_template_contains_minimal_automation_client(self):
        automation = [c for c in self.template["clients"]
                      if c["clientId"] == "meridian-auth-automation"]
        self.assertEqual(len(automation), 1)
        client = automation[0]
        self.assertFalse(client["publicClient"])
        self.assertTrue(client["serviceAccountsEnabled"])
        self.assertFalse(client["standardFlowEnabled"])
        self.assertFalse(client["directAccessGrantsEnabled"])
        self.assertFalse(client["implicitFlowEnabled"])

    def test_reordered_supported_locales_is_not_drift(self):
        locales = self.template["supportedLocales"]
        realm = live_realm(self.template, supportedLocales=list(reversed(locales)))
        self.assertEqual(self.run_check(realm, live_clients(self.template)), 0)

    def test_missing_supported_locale_is_drift(self):
        locales = self.template["supportedLocales"]
        realm = live_realm(self.template, supportedLocales=locales[:-1])
        self.assertEqual(self.run_check(realm, live_clients(self.template)), 1)

    def test_unexpected_meridian_client_is_drift(self):
        clients = live_clients(self.template) + [{
            "clientId": "meridian-mystery", "enabled": True, "publicClient": True,
            "standardFlowEnabled": True, "implicitFlowEnabled": False,
            "directAccessGrantsEnabled": False, "attributes": {}, "protocolMappers": []}]
        self.assertEqual(self.run_check(live_realm(self.template), clients), 1)

    def test_unknown_realm_failure_returns_one(self):
        with patch.object(kcadmin, "admin_token", return_value="token"), \
                patch.object(kcadmin, "request", side_effect=OSError("connection refused")):
            self.assertEqual(check_realm.main([]), 1)


if __name__ == "__main__":
    unittest.main()
