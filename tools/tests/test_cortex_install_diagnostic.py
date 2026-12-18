"""Argument-plan and stop-on-failure tests; never invoke the real installer."""

import json
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path


REPO = Path(__file__).resolve().parents[2]
SCRIPT = REPO / "tools" / "Invoke-PegasusCortexInstallDiagnostic.ps1"
SCRATCH = REPO / "build" / "FreshInstallScriptTests"
PWSH = shutil.which("pwsh")


@unittest.skipUnless(PWSH, "PowerShell 7 is required for the script fixture")
class InstallDiagnosticTests(unittest.TestCase):
    def setUp(self):
        SCRATCH.mkdir(parents=True, exist_ok=True)
        self.assertTrue(SCRATCH.resolve().is_relative_to(REPO))
        self.temporary = tempfile.TemporaryDirectory(prefix="case-", dir=SCRATCH)
        self.root = Path(self.temporary.name).resolve()
        self.assertTrue(self.root.is_relative_to(SCRATCH.resolve()))
        self.package = self.root / "package"
        (self.package / "installer").mkdir(parents=True)
        # This cannot execute. A successful PlanOnly case proves no launch occurred.
        (self.package / "installer" / "PegasusCortex.Setup.exe").write_bytes(b"not-an-executable")
        self.report = self.root / "report.json"
        self.install = self.root / "installed"

    def tearDown(self):
        self.assertTrue(self.root.is_relative_to(SCRATCH.resolve()))
        self.temporary.cleanup()

    def invoke(self, *args):
        return subprocess.run(
            [PWSH, "-NoLogo", "-NoProfile", "-File", str(SCRIPT),
             "-PackageRoot", str(self.package), "-ReportPath", str(self.report), *args],
            cwd=self.root, capture_output=True, text=True, timeout=30,
        )

    def test_core_plan_has_no_obsolete_codex_flags_and_does_not_run(self):
        process = self.invoke("-PlanOnly")
        self.assertEqual(process.returncode, 0, process.stderr)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertTrue(report["planOnly"])
        self.assertFalse(report["complete"])
        self.assertEqual(report["steps"], [])
        self.assertEqual(report["plan"], [{"name": "core", "arguments": ["install-package", str(self.package)]}])

    def test_selected_features_are_separate_exact_native_actions(self):
        home = self.root / "client"
        process = self.invoke("-PlanOnly", "-InstallRoot", str(self.install),
                              "-CodexRegister", "-CodexGuidance", "-CodexHome", str(home))
        self.assertEqual(process.returncode, 0, process.stderr)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertEqual([step["name"] for step in report["plan"]], ["core", "registration", "guidance"])
        self.assertEqual(report["plan"][0]["arguments"],
                         ["install-package", str(self.package), "--install-root", str(self.install)])
        for step in report["plan"][1:]:
            self.assertEqual(step["arguments"], ["configure-codex-feature", str(self.package),
                "--install-root", str(self.install), "--feature", step["name"],
                "--action", "install", "--codex-home", str(home)])
        self.assertFalse(home.exists())
        self.assertFalse(self.install.exists())

    def test_feature_target_is_required_before_any_launch(self):
        process = self.invoke("-CodexRegister")
        self.assertNotEqual(process.returncode, 0)
        self.assertIn("explicit InstallRoot", process.stderr)
        self.assertFalse(self.report.exists())

    def test_existing_report_is_preserved(self):
        self.report.write_bytes(b"preserved-original-unknown")
        process = self.invoke("-PlanOnly")
        self.assertNotEqual(process.returncode, 0)
        self.assertEqual(self.report.read_bytes(), b"preserved-original-unknown")

    def test_explicit_machine_and_owner_completion_plan_does_not_execute(self):
        home = self.root / "client"
        process = self.invoke("-PlanOnly", "-InstallRoot", str(self.install),
                              "-InstallExecutionService", "-CompleteSetup", "-CodexHome", str(home))
        self.assertEqual(process.returncode, 0, process.stderr)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertEqual([step["name"] for step in report["plan"]],
                         ["core", "optional-service", "native-completion"])
        self.assertEqual(report["plan"][1]["arguments"],
                         ["install-execution-service", "--install-root", str(self.install)])
        self.assertEqual(report["plan"][2]["arguments"],
                         ["start-user-session", "--install-root", str(self.install),
                          "--complete-setup", "--package-root", str(self.package), "--codex-home", str(home)])
        self.assertEqual(report["mcpCompletion"], "inspect_native_completion")
        self.assertFalse(home.exists())
        self.assertFalse(self.install.exists())

    def test_completion_cannot_duplicate_individual_codex_features(self):
        process = self.invoke("-CompleteSetup", "-CodexRegister", "-InstallRoot", str(self.install))
        self.assertNotEqual(process.returncode, 0)
        self.assertIn("already selects", process.stderr)
        self.assertFalse(self.report.exists())

    def test_core_failure_stops_before_features_without_real_setup(self):
        # Python receives an absent filename 'install-package' and exits with 2.
        # It does not implement or execute any installation operation.
        process = self.invoke("-SetupPath", sys.executable, "-InstallRoot", str(self.install),
                              "-CodexRegister", "-CodexGuidance")
        self.assertEqual(process.returncode, 2, process.stderr)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertFalse(report["complete"])
        self.assertEqual(report["exitCode"], 2)
        self.assertEqual([step["name"] for step in report["steps"]], ["core"])
        self.assertFalse(self.install.exists())

    def test_invalid_executable_retains_launch_failure_without_child_exit(self):
        process = self.invoke("-InstallRoot", str(self.install), "-CodexRegister")
        self.assertNotEqual(process.returncode, 0)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertFalse(report["complete"])
        self.assertIsNone(report["exitCode"])
        self.assertFalse(report["exitCodeObserved"])
        self.assertFalse(report["outcomeUnknown"])
        self.assertEqual(len(report["steps"]), 1)
        step = report["steps"][0]
        self.assertFalse(step["started"])
        self.assertEqual(step["state"], "launch_failed")
        self.assertEqual(step["childOutcome"], "not_started")
        self.assertEqual(step["failurePhase"], "launch")
        self.assertEqual(step["cause"], "Win32Exception")
        self.assertIsInstance(step["win32"], int)
        self.assertIsNone(step["exitCode"])
        self.assertFalse(self.install.exists())

    def test_report_admission_failure_prevents_any_native_launch(self):
        marker = self.root / "unexpected-launch"
        (self.root / "install-package").write_text(
            "from pathlib import Path\nPath('unexpected-launch').write_text('launched')\n",
            encoding="utf-8",
        )
        blocked = self.root / "not-a-directory"
        blocked.write_bytes(b"preserve-blocking-file")
        self.report = blocked / "report.json"
        process = self.invoke("-SetupPath", sys.executable)
        self.assertNotEqual(process.returncode, 0)
        self.assertFalse(marker.exists())
        self.assertEqual(blocked.read_bytes(), b"preserve-blocking-file")
        self.assertFalse(self.report.exists())

    def test_both_output_pipes_are_drained_with_bounded_retained_prefixes(self):
        (self.root / "install-package").write_text(
            "import sys\nsys.stdout.write('O' * 100000)\n"
            "sys.stderr.write('E' * 100000)\nraise SystemExit(7)\n",
            encoding="utf-8",
        )
        process = self.invoke("-SetupPath", sys.executable, "-InstallRoot", str(self.install),
                              "-CodexRegister", "-CodexGuidance")
        self.assertEqual(process.returncode, 7, process.stderr)
        report = json.loads(self.report.read_text(encoding="utf-8"))
        self.assertFalse(report["complete"])
        self.assertTrue(report["exitCodeObserved"])
        self.assertFalse(report["outcomeUnknown"])
        self.assertEqual(report["exitCode"], 7)
        self.assertEqual(len(report["steps"]), 1)
        step = report["steps"][0]
        self.assertEqual(step["stdout"], "O" * 16384)
        self.assertEqual(step["stderr"], "E" * 16384)
        self.assertEqual(step["stdoutCharacters"], 100000)
        self.assertEqual(step["stderrCharacters"], 100000)
        self.assertTrue(step["stdoutTruncated"])
        self.assertTrue(step["stderrTruncated"])
        self.assertEqual(step["childOutcome"], "exited")
        self.assertFalse(self.install.exists())


if __name__ == "__main__":
    unittest.main()
