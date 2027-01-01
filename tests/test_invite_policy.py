import json
import os
import stat
import tempfile
import time
import unittest
from unittest.mock import patch

from deploy.auth import invite_policy, kcadmin


def invited_user(age_days, **changes):
    user = {
        "id": "user-" + str(age_days),
        "enabled": True,
        "username": "person@example.com",
        "email": "person@example.com",
        "emailVerified": False,
        "requiredActions": ["UPDATE_PASSWORD"],
        "attributes": {"meridianInviteProvisioned": ["v1"]},
        "createdTimestamp": int(time.time() * 1000) - age_days * 86_400_000,
    }
    user.update(changes)
    return user


class ExpireTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        self.audit = os.path.join(self.directory.name, "audit.jsonl")

    def run_policy(self, argv, users, responses=None):
        with patch.object(kcadmin, "interactive_token", return_value="token"), \
                patch.object(kcadmin, "realm_users", return_value=users), \
                patch.object(kcadmin, "request", side_effect=responses) as request:
            code = invite_policy.main(argv + ["--audit-file", self.audit])
        return code, request

    def test_dry_run_changes_nothing(self):
        users = [invited_user(10), invited_user(1), invited_user(10, emailVerified=True),
                 invited_user(10, attributes={})]
        code, request = self.run_policy([], users)
        self.assertEqual(code, 0)
        self.assertEqual(request.call_count, 0)
        self.assertFalse(os.path.exists(self.audit))

    def test_apply_disables_only_stale_unaccepted_invites(self):
        users = [invited_user(10, username="old@example.com"), invited_user(2),
                 invited_user(10, username="claimed@example.com", emailVerified=True),
                 invited_user(10, username="unmarked@example.com", attributes={})]
        code, request = self.run_policy(["--apply"], users, [json.dumps(users[0]), b""])
        self.assertEqual(code, 0)
        self.assertEqual(request.call_count, 2)
        path, data = request.call_args.args[0], request.call_args.args[1]
        self.assertTrue(path.endswith("/users/user-10"))
        self.assertEqual(data, {"enabled": False})
        self.assertEqual(request.call_args.kwargs["method"], "PUT")
        with open(self.audit, encoding="utf-8") as handle:
            pending, entry = map(json.loads, handle)
        self.assertEqual((pending["status"], entry["status"]), ("pending", "disabled"))
        self.assertEqual(entry["action"], "expire")
        self.assertEqual(entry["username"], "old@example.com")
        self.assertNotIn("token", json.dumps(entry))
        self.assertEqual(stat.S_IMODE(os.stat(self.audit).st_mode), 0o600)

    def test_boundary_age_is_stale(self):
        users = [invited_user(7)]
        code, request = self.run_policy(["--apply"], users, [json.dumps(users[0]), b""])
        self.assertEqual((code, request.call_count), (0, 2))

    def test_claimed_after_scan_is_skipped(self):
        code, request = self.run_policy(["--apply"], [invited_user(9)],
                                        [json.dumps(invited_user(9, requiredActions=[]))])
        self.assertEqual((code, request.call_count), (0, 1))
        self.assertFalse(os.path.exists(self.audit))

    def test_revoke_is_dry_run_by_default(self):
        code, request = self.run_policy(["--revoke", "person@example.com"], [],
                                        [json.dumps([invited_user(1)])])
        self.assertEqual((code, request.call_count), (0, 1))
        self.assertFalse(os.path.exists(self.audit))

    def test_revoke_refuses_non_invite_and_disables_invite(self):
        user = invited_user(1)
        with patch.object(kcadmin, "interactive_token", return_value="token"), \
                patch.object(kcadmin, "request",
                             side_effect=[json.dumps([user]).encode(), json.dumps(user), b""]) as request:
            self.assertEqual(invite_policy.main(["--apply", "--revoke", "person@example.com",
                                                 "--audit-file", self.audit]), 0)
        self.assertEqual(request.call_count, 3)
        with open(self.audit, encoding="utf-8") as handle:
            before = handle.read()
        self.assertIn('"action": "revoke"', before)
        claimed = invited_user(1, emailVerified=True)
        with patch.object(kcadmin, "interactive_token", return_value="token"), \
                patch.object(kcadmin, "request", return_value=json.dumps([claimed]).encode()):
            with self.assertRaises(SystemExit):
                invite_policy.main(["--revoke", "person@example.com", "--audit-file", self.audit])
        with open(self.audit, encoding="utf-8") as handle:
            self.assertEqual(handle.read(), before)

    def test_ambiguous_revoke_target_refuses(self):
        users = [invited_user(1), invited_user(2, id="user-2")]
        with patch.object(kcadmin, "interactive_token", return_value="token"), \
                patch.object(kcadmin, "request", return_value=json.dumps(users).encode()):
            with self.assertRaises(SystemExit):
                invite_policy.main(["--revoke", "person@example.com", "--audit-file", self.audit])

    def test_stale_sorting_is_deterministic(self):
        users = [invited_user(9, username="b@example.com"), invited_user(20, username="a@example.com")]
        with patch.object(kcadmin, "realm_users", return_value=users):
            stale = invite_policy.collect_stale("token", 7)
        self.assertEqual([user["username"] for user in stale], ["a@example.com", "b@example.com"])


if __name__ == "__main__":
    unittest.main()
