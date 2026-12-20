"""Design-time SQLite tests only. No file databases or external dependencies."""
import sqlite3
import unittest
from pathlib import Path

ROOT = Path(__file__).parent
RESUME = (ROOT / "resume.sql").read_text(encoding="utf-8")
IDENTITY = dict(caller="ao", principal="user", workspace="w", project="P1",
                domain="equipment", subject="loader", build="v3", agent="A",
                permissions="r1", session="s", now=10, request="q", revision="r",
                policy="p", model="m")


class StorageContract(unittest.TestCase):
    def setUp(self):
        self.db = sqlite3.connect(":memory:")
        self.addCleanup(self.db.close)
        self.db.executescript((ROOT / "schema.sql").read_text(encoding="utf-8"))
        self.sql = self.db.execute
        for scope, project in (("a", "P1"), ("b", "P2")):
            self.sql("INSERT INTO sessions VALUES(?, 'ao','user','w',?,'equipment','loader','v3','A','r1','s',20)",
                     (scope, project))
            self.sql("INSERT INTO turns VALUES(?,1,'t1','user','reply',1)", (scope,))
            self.sql("INSERT INTO jobs(scope_id,request_id,input_revision,policy_version,model_profile,unit_count)"
                     " VALUES(?,'q','r','p','m',2)", (scope,))
            for n in (1, 2):
                self.sql("INSERT INTO units VALUES(?,'q',?,?, 'u')", (scope, n, str(n)))
            self.sql("INSERT INTO evidence VALUES(?,'q',?, 'v1')", (scope, "D1" if scope == "a" else "D2"))
        self.sql("UPDATE jobs SET state='running' WHERE scope_id='a'")
        self.db.commit()

    def step(self, number, citation="D1"):
        with self.db:
            self.sql("INSERT INTO checkpoints VALUES('a','q',?,'draft','stop',1)", (number,))
            self.sql("INSERT INTO citations VALUES('a','q',?,?)", (number, citation))

    def test_resume_only_at_first_missing_unit_in_same_scope(self):
        self.step(1)
        self.sql("UPDATE jobs SET state='paused' WHERE scope_id='a'")
        self.assertEqual(self.sql(RESUME, IDENTITY).fetchall(), [("a", "q", 2)])
        for field in IDENTITY:
            with self.subTest(field=field):
                change = {field: 20 if field == "now" else "changed"}
                self.assertFalse(self.sql(RESUME, IDENTITY | change).fetchall())
        self.sql("UPDATE jobs SET state='running' WHERE scope_id='a'")
        self.step(2)
        self.sql("UPDATE jobs SET state='paused' WHERE scope_id='a'")
        self.assertEqual(self.sql(RESUME, IDENTITY).fetchone()[-1], 3)  # final merge only

    def test_other_projects_evidence_rolls_back_entire_step(self):
        with self.assertRaises(sqlite3.IntegrityError):
            self.step(1, "D2")
        self.assertEqual(self.sql("SELECT count(*) FROM checkpoints").fetchone()[0], 0)
        self.step(1)

    def test_incomplete_and_replayed_steps_cannot_publish(self):
        with self.assertRaises(sqlite3.IntegrityError):
            self.step(2)
        self.step(1)
        with self.assertRaises(sqlite3.IntegrityError):
            self.step(1)
        with self.assertRaises(sqlite3.IntegrityError):
            self.sql("UPDATE jobs SET state='completed',final_answer='partial' WHERE scope_id='a'")
        self.step(2)
        self.sql("UPDATE jobs SET state='completed',final_answer='ok' WHERE scope_id='a'")
        with self.assertRaises(sqlite3.IntegrityError):
            self.sql("UPDATE jobs SET state='running' WHERE scope_id='a'")

    def test_cancelled_job_cannot_automatically_resume(self):
        self.step(1)
        self.sql("UPDATE jobs SET state='cancelled' WHERE scope_id='a'")
        self.db.commit()
        self.assertFalse(self.sql(RESUME, IDENTITY).fetchall())
        with self.assertRaises(sqlite3.IntegrityError):
            self.step(2)

    def test_failed_or_stale_summary_keeps_last_good_version(self):
        self.sql("INSERT INTO turns VALUES('a',2,'t2','user','reply',1)")
        self.sql("INSERT INTO turns VALUES('a',3,'t3','user','reply',0)")
        summary = "INSERT INTO summaries VALUES('a',?,?,'r','p','m','topic',?,?)"
        self.sql(summary, (1, 1, "stop", 1))
        self.db.commit()
        for invalid in [(2, 2, "length", 1), (2, 2, "stop", 0), (2, 3, "stop", 1),
                        (1, 2, "stop", 1), (2, 1, "stop", 1)]:
            with self.assertRaises(sqlite3.IntegrityError), self.db:
                self.sql(summary, invalid)
        with self.assertRaises(RuntimeError), self.db:
            self.sql(summary, (2, 2, "stop", 1))
            raise RuntimeError("simulated interruption before commit")
        self.assertEqual(self.sql("SELECT version,through_seq FROM summaries").fetchall(), [(1, 1)])

    def test_delete_one_scope_removes_only_its_rows(self):
        self.step(1)
        self.sql("INSERT INTO summaries VALUES('a',1,1,'r','p','m','topic','stop',1)")
        self.sql("DELETE FROM sessions WHERE scope_id='a'")
        for table in ("sessions", "turns", "summaries", "jobs", "units", "evidence", "checkpoints", "citations"):
            self.assertFalse(self.sql(f"SELECT 1 FROM {table} WHERE scope_id='a'").fetchall())
        self.assertEqual(self.sql("SELECT scope_id FROM turns").fetchall(), [("b",)])
        self.assertFalse(self.sql("PRAGMA foreign_key_check").fetchall())


if __name__ == "__main__":
    unittest.main()
