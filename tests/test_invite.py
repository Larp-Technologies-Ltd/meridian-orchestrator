import json
import unittest
from unittest.mock import patch

from deploy.auth import invite


def invited_user(**changes):
    user = {
        "id": "user-1",
        "enabled": True,
        "username": "person@example.com",
        "email": "person@example.com",
        "emailVerified": False,
        "requiredActions": ["UPDATE_PASSWORD"],
        "attributes": {"meridianInviteProvisioned": ["v1"]},
    }
    user.update(changes)
    return user


class ReissueTests(unittest.TestCase):
    def test_sends_action_link_after_explicit_confirmation(self):
        with patch.object(invite, "request", side_effect=[
            json.dumps([invited_user()]).encode(), b"",
        ]) as request:
            invite.reissue("person@example.com", "token", lambda _: "REISSUE")
        self.assertEqual(request.call_count, 2)
        self.assertEqual(request.call_args.args[1], ["UPDATE_PASSWORD"])
        self.assertEqual(request.call_args.kwargs["method"], "PUT")
        self.assertTrue(request.call_args.args[0].endswith("/user-1/execute-actions-email?lifespan=900"))

    def test_cancel_sends_nothing(self):
        with patch.object(invite, "request", return_value=json.dumps([invited_user()]).encode()) as request:
            with self.assertRaisesRegex(ValueError, "Cancelled"):
                invite.reissue("person@example.com", "token", lambda _: "no")
        self.assertEqual(request.call_count, 1)

    def test_refuses_accepted_or_unmarked_or_ambiguous_accounts(self):
        for users in (
            [invited_user(emailVerified=True)],
            [invited_user(enabled=False)],
            [invited_user(attributes=None)],
            [invited_user(username="other@example.com")],
            [invited_user(requiredActions=[])],
            [invited_user(attributes={})],
            [invited_user(), invited_user(id="user-2")],
        ):
            with self.subTest(users=users), patch.object(
                    invite, "request", return_value=json.dumps(users).encode()) as request:
                with self.assertRaises(ValueError):
                    invite.reissue("person@example.com", "token", lambda _: "REISSUE")
                self.assertEqual(request.call_count, 1)


if __name__ == "__main__":
    unittest.main()
