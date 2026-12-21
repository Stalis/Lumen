import os
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest.mock import patch

from scripts import release_notes
from scripts.release_notes import plan


class ReleaseNotesTests(unittest.TestCase):
    def test_features_and_fixes_bump_patch_before_one(self):
        version, notes = plan(["feat: add arrays", "fix: correct overflow"], (0, 1, 2))
        self.assertEqual(version, (0, 1, 3))
        self.assertIn("## Features\n- feat: add arrays", notes)
        self.assertIn("## Fixes\n- fix: correct overflow", notes)

    def test_breaking_change_bumps_minor_before_one(self):
        version, notes = plan(["refactor!: change syntax"], (0, 1, 2))
        self.assertEqual(version, (0, 2, 0))
        self.assertIn("## Breaking changes", notes)

    def test_breaking_footer_and_one_x_policy(self):
        self.assertEqual(plan(["fix: parser\n\nBREAKING CHANGE: syntax"], (1, 4, 0))[0], (2, 0, 0))
        self.assertEqual(plan(["feat: add arrays"], (1, 4, 0))[0], (1, 5, 0))

    def test_merge_commit_uses_pr_title(self):
        version, notes = plan(["Merge pull request #42 from x/y\n\nfeat(parser): add arrays"], (0, 0, 1))
        self.assertEqual(version, (0, 0, 2))
        self.assertIn("feat(parser): add arrays (#42)", notes)

    def test_internal_changes_do_not_release(self):
        self.assertEqual(plan(["docs: update README", "chore: tidy"], (0, 0, 1)), (None, ""))

    def test_squash_commit_with_pr_number(self):
        self.assertIn("fix: handle empty input (#10)", plan(["fix: handle empty input (#10)"], (0, 0, 1))[1])

    def test_git_history_and_rerun_after_tag_creation(self):
        with tempfile.TemporaryDirectory() as directory:
            def git(*args):
                return subprocess.check_output(["git", "-C", directory, *args], text=True).strip()

            git("init", "-q")
            git("config", "user.name", "Test")
            git("config", "user.email", "test@example.invalid")
            git("commit", "--allow-empty", "-qm", "baseline")
            baseline = git("rev-parse", "HEAD")
            git("commit", "--allow-empty", "-qm", "feat: first release")
            output = Path(directory, "output")
            old_directory = os.getcwd()
            try:
                os.chdir(directory)
                with patch.object(release_notes, "BASELINE", baseline), patch.dict(os.environ, {"GITHUB_OUTPUT": str(output)}):
                    release_notes.main()
                    self.assertIn("version=0.0.2", output.read_text())
                    git("tag", "v0.0.2")
                    output.unlink()
                    release_notes.main()
                    self.assertIn("version=0.0.2", output.read_text())
                    git("commit", "--allow-empty", "-qm", "fix: next release")
                    output.unlink()
                    release_notes.main()
                    self.assertIn("version=0.0.3", output.read_text())
                    self.assertIn("base_tag=v0.0.2", output.read_text())
            finally:
                os.chdir(old_directory)


if __name__ == "__main__":
    unittest.main()
