import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parents[1] / "Deployment"))
from model_ticket_trigger import find_artifact


class ModelTicketTriggerTests(unittest.TestCase):
    def find(self, artifacts, steps):
        def request(url, token):
            if "/artifacts?" in url:
                return {"artifacts": artifacts}
            return {"jobs": [{"name": "daily", "steps": steps}]}

        return find_artifact("owner/repo", "123", "token", "https://api.example", request)

    def test_success_marker_is_used(self):
        self.assertEqual("daily-success-2026-12-11", self.find(
            [{"name": "daily-success-2026-12-11", "expired": False}], []))

    def test_skipped_daily_run_is_a_noop(self):
        self.assertIsNone(self.find([], [
            {"name": "Record successful daily execution", "conclusion": "skipped"}]))

    def test_missing_marker_after_execution_is_an_error(self):
        with self.assertRaises(ValueError):
            self.find([], [{"name": "Record successful daily execution", "conclusion": "success"}])

    def test_unverifiable_job_is_an_error(self):
        with self.assertRaises(ValueError):
            self.find([], [])

    def test_invalid_marker_is_an_error(self):
        with self.assertRaises(ValueError):
            self.find([{"name": "daily-success-invalid", "expired": False}], [])
