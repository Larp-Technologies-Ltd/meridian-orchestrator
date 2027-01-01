import json
import os
import stat
import tempfile
import unittest
import urllib.error
from unittest.mock import patch

from deploy.auth import kcadmin


def user(i):
    return {"id": f"id-{i}", "username": f"user{i}@example.com"}


class RealmUsersTests(unittest.TestCase):
    def test_paginates_until_short_page(self):
        pages = [[user(i) for i in range(100)], [user(100), user(101), user(102)]]
        with patch.object(kcadmin, "request",
                          side_effect=[json.dumps(page).encode() for page in pages]) as request:
            users = kcadmin.realm_users("token")
        self.assertEqual(len(users), 103)
        self.assertIn("first=0", request.call_args_list[0].args[0])
        self.assertIn("first=100", request.call_args_list[1].args[0])
        self.assertEqual([call.kwargs["method"] for call in request.call_args_list], ["GET", "GET"])

    def test_exact_multiple_of_page_size_stops_after_empty_page(self):
        with patch.object(kcadmin, "request",
                          side_effect=[json.dumps([user(i) for i in range(100)]).encode(), b"[]"]):
            self.assertEqual(len(kcadmin.realm_users("token")), 100)

    def test_rejects_non_list_response(self):
        with patch.object(kcadmin, "request", return_value=json.dumps({"error": 1}).encode()):
            with self.assertRaises(ValueError):
                kcadmin.realm_users("token")


class UnacceptedInviteTests(unittest.TestCase):
    @staticmethod
    def invite(**changes):
        account = {
            "id": "u1", "enabled": True, "emailVerified": False,
            "requiredActions": ["UPDATE_PASSWORD"],
            "attributes": {"meridianInviteProvisioned": ["v1"]},
        }
        account.update(changes)
        return account

    def test_guard_matrix(self):
        self.assertTrue(kcadmin.unaccepted_invite(self.invite()))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(emailVerified=True)))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(enabled=False)))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(requiredActions=["VERIFY_EMAIL"])))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(requiredActions=None)))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(attributes={})))
        self.assertFalse(kcadmin.unaccepted_invite(
            self.invite(attributes={"meridianInviteProvisioned": ["v2"]})))
        self.assertFalse(kcadmin.unaccepted_invite(self.invite(id="")))
        self.assertFalse(kcadmin.unaccepted_invite(None))
        self.assertFalse(kcadmin.unaccepted_invite("not-a-user"))


class ServiceTokenTests(unittest.TestCase):
    def test_requires_env_credentials(self):
        with patch.dict(os.environ, {}, clear=True):
            with self.assertRaises(ValueError):
                kcadmin.service_token()

    def test_uses_client_credentials_grant(self):
        env = {"MERIDIAN_AUTH_CLIENT_ID": "cid", "MERIDIAN_AUTH_CLIENT_SECRET": "s3cret"}
        with patch.dict(os.environ, env), patch.object(
                kcadmin, "request", return_value=json.dumps({"access_token": "tok"}).encode()) as request:
            self.assertEqual(kcadmin.service_token(), "tok")
        path, data = request.call_args.args
        self.assertIn("/protocol/openid-connect/token", path)
        self.assertEqual(data["grant_type"], "client_credentials")
        self.assertEqual(data["client_id"], "cid")


class AuditTests(unittest.TestCase):
    def test_appends_jsonl_with_restricted_permissions(self):
        with tempfile.TemporaryDirectory() as directory:
            path = os.path.join(directory, "audit.jsonl")
            kcadmin.write_audit(path, {"action": "one"})
            kcadmin.write_audit(path, {"action": "two"})
            self.assertEqual(stat.S_IMODE(os.stat(path).st_mode), 0o600)
            with open(path, encoding="utf-8") as handle:
                entries = [json.loads(line) for line in handle]
            self.assertEqual([entry["action"] for entry in entries], ["one", "two"])


class HttpErrorTests(unittest.TestCase):
    def test_formats_http_and_unknown_failures(self):
        with urllib.error.HTTPError("http://x", 403, "Forbidden", {}, None) as error:
            self.assertIn("HTTP 403", kcadmin.http_error(error))
        self.assertIn("unknown", kcadmin.http_error(OSError()))


if __name__ == "__main__":
    unittest.main()
