"""Recovery wrapper tests use a fake dotnet; never connect to PostgreSQL or control services."""
import os
from pathlib import Path
import subprocess
import tempfile
import unittest

SCRIPT = Path(__file__).resolve().parents[1] / "restore-manual.sh"


class ManualRestoreTests(unittest.TestCase):
    def test_default_is_check_only_and_paths_with_spaces_are_preserved(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            app = root / "app with spaces"
            bundle = root / "backup with spaces"
            app.mkdir()
            bundle.mkdir()
            (app / "MonoFlow.Web.dll").touch()
            fake = root / "fake-dotnet"
            fake.write_text('#!/bin/bash\nprintf "%s\\n" "$@" "$Recovery__Bundle"\nexit "${TEST_EXIT:-0}"\n')
            fake.chmod(0o700)
            env = {**os.environ, "MONOFLOW_DOTNET": str(fake)}
            result = subprocess.run(["bash", str(SCRIPT), str(app), str(bundle)], env=env, text=True, capture_output=True)
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertEqual([str(app.resolve() / "MonoFlow.Web.dll"), "--check-recovery-bundle", str(bundle.resolve())], result.stdout.splitlines())
            env["TEST_EXIT"] = "19"
            failed = subprocess.run(["bash", str(SCRIPT), str(app), str(bundle)], env=env, capture_output=True)
            self.assertEqual(19, failed.returncode)

    def test_execute_failure_never_announces_ready(self):
        with tempfile.TemporaryDirectory() as temporary:
            root = Path(temporary)
            (root / "MonoFlow.Web.dll").touch()
            for name in ("dotnet", "pg_restore"):
                script = root / name
                script.write_text("#!/bin/bash\nexit 23\n")
                script.chmod(0o700)
            env = {**os.environ, "PATH": str(root)+os.pathsep+os.environ["PATH"], "MONOFLOW_DOTNET": str(root / "dotnet"), "Recovery__AdminConnection": "test", "ConnectionStrings__MonoFlow": "test"}
            result = subprocess.run(["bash", str(SCRIPT), str(root), str(root), str(root / "output"), "--execute"], env=env, text=True, capture_output=True)
            self.assertEqual(23, result.returncode)
            self.assertNotIn("Prepared for manual switch", result.stdout)


if __name__ == "__main__":
    unittest.main()
