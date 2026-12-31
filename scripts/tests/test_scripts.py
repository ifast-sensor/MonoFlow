"""Run with python3 scripts/tests/test_scripts.py; never installs or stops services."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]


class PackageVerificationTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.package = Path(self.temp.name) / "package with spaces"
        (self.package / "app").mkdir(parents=True)
        (self.package / "models").mkdir()
        (self.package / "scripts").mkdir()
        for name in ("deploy-linux.sh", "manage-linux.sh", "README.md", "maintenance.html"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"test application bytes")
        (self.package / "app/MonoFlow.Web.runtimeconfig.json").write_text('{"runtimeOptions":{"tfm":"net8.0"}}')
        self.metadata = dict(schema=1, version="20261008000000", targetFramework="net8.0", runtime="linux-x64", selfContained=False, models=0)
        self.manifest()

    def tearDown(self):
        self.temp.cleanup()

    def manifest(self):
        (self.package / "release.json").write_text(json.dumps(self.metadata, separators=(",", ":")))
        names = sorted(f.relative_to(self.package) for f in self.package.rglob("*") if f.is_file() and f.name != "files.sha256")
        (self.package / "files.sha256").write_text("".join(f"{hashlib.sha256((self.package / name).read_bytes()).hexdigest()}  {name}\n" for name in names))

    def verify(self, *arguments):
        # Run from outside the package, with no --package argument: location must resolve itself.
        return subprocess.run(["bash", str(self.package / "scripts/deploy-linux.sh"), "--verify-package", *arguments], cwd=self.temp.name, text=True, capture_output=True)
    def test_package_verification_skip_still_rejects_missing_files(self):
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"swapped application bytes")
        skipped = self.verify("--skip-package-verification")
        self.assertEqual(0, skipped.returncode, skipped.stderr)
        self.assertIn("跳过文件内容哈希比对", skipped.stderr)
        (self.package / "app/MonoFlow.Web.runtimeconfig.json").unlink()
        missing = self.verify("--skip-package-verification")
        self.assertNotEqual(0, missing.returncode)
        self.assertIn("缺失文件：app/MonoFlow.Web.runtimeconfig.json", missing.stderr)

    def test_drift_accumulators_are_initialised_for_strict_bash(self):
        # bash 4.4 起，`local x` 不带赋值算未绑定，配合 set -u 读它就是"unbound variable"中断；
        # 本机 bash 3.2 当空串处理，所以这个版本差只能靠源码断言钉住，不能靠"本机跑过"证明。
        declaration = next(line for line in (SCRIPTS / "deploy-linux.sh").read_text().splitlines()
                           if line.strip().startswith("local entry other"))
        for name in ("other", "failed", "unexpected"):
            self.assertRegex(declaration, rf'\b{name}=""', declaration)


    def test_package_drift_requires_naming_each_changed_file(self):
        self.assertEqual(0, self.verify().returncode, self.verify().stderr)
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"swapped application bytes")
        refused = self.verify()
        self.assertNotEqual(0, refused.returncode)
        self.assertIn("未放行的不一致文件：app/MonoFlow.Web.dll", refused.stderr)
        self.assertIn("重新生成一份发布包", refused.stderr)
        named = self.verify("--allow-package-drift", "app/MonoFlow.Web.dll")
        self.assertEqual(0, named.returncode, named.stderr)
        self.assertIn("已按点名放行包内改动：app/MonoFlow.Web.dll", named.stderr)

    def test_package_drift_cannot_cover_missing_or_unlisted_files(self):
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"swapped application bytes")
        unlisted = self.verify("--allow-package-drift", "scripts/manage-linux.sh")
        self.assertNotEqual(0, unlisted.returncode)
        self.assertIn("未放行的不一致文件：app/MonoFlow.Web.dll", unlisted.stderr)
        ghost = self.verify("--allow-package-drift", "app/not-in-manifest.dll")
        self.assertIn("不在哈希清单里", ghost.stderr)
        absolute = self.verify("--allow-package-drift", "/etc/passwd")
        self.assertIn("只接受包内相对路径", absolute.stderr)
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"test application bytes")
        (self.package / "app/MonoFlow.Web.runtimeconfig.json").unlink()
        missing = self.verify("--allow-package-drift", "app/MonoFlow.Web.runtimeconfig.json")
        self.assertNotEqual(0, missing.returncode)
        self.assertIn("缺失文件：app/MonoFlow.Web.runtimeconfig.json", missing.stderr)

    def test_complete_recovery_package_includes_all_hashed_assets(self):
        self.metadata["schema"] = 5
        for name in ("model-files.sh", "backup-linux.sh", "uninstall-linux.sh", "restore-linux.sh", "restore-manual.sh", "restore-windows.ps1", "RECOVERY.md"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        self.manifest()
        result = self.verify()
        self.assertEqual(0, result.returncode, result.stderr)
        (self.package / "scripts/maintenance.html").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_location_and_spaces(self):
        result = self.verify()
        self.assertEqual(0, result.returncode, result.stderr)

    def test_scheduled_backup_is_required_and_hashed_in_schema_three(self):
        self.metadata["schema"] = 3
        for name in ("model-files.sh", "backup-linux.sh"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        self.manifest()
        self.assertEqual(0, self.verify().returncode)
        (self.package / "scripts/backup-linux.sh").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_schema_five_requires_and_hashes_the_restore_script(self):
        self.metadata["schema"] = 5
        for name in ("model-files.sh", "backup-linux.sh", "uninstall-linux.sh", "restore-linux.sh"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        self.manifest()
        self.assertEqual(0, self.verify().returncode)
        (self.package / "scripts/restore-linux.sh").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_schema_four_requires_and_hashes_the_uninstall_script(self):
        self.metadata["schema"] = 4
        for name in ("model-files.sh", "backup-linux.sh", "uninstall-linux.sh"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        self.manifest()
        self.assertEqual(0, self.verify().returncode)
        (self.package / "scripts/uninstall-linux.sh").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_schema_six_requires_the_server_config_repair_script(self):
        self.metadata["schema"] = 6
        for name in ("model-files.sh", "backup-linux.sh", "uninstall-linux.sh", "restore-linux.sh",
                     "restore-manual.sh", "restore-windows.ps1", "RECOVERY.md",
                     "install-layout.sh", "LAYOUT.md", "repair-production-json.sh"):
            shutil.copy2(SCRIPTS / name, self.package / "scripts" / name)
        self.manifest()
        result = self.verify()
        self.assertEqual(0, result.returncode, result.stderr)
        (self.package / "scripts/repair-production-json.sh").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_modified_binary_is_rejected(self):
        (self.package / "app/MonoFlow.Web.dll").write_bytes(b"corrupted")
        self.assertNotEqual(0, self.verify().returncode)

    def test_backup_retention_preserves_incomplete_recent_and_unmanaged_directories(self):
        archive = Path(self.temp.name) / "scheduled backups"
        archive.mkdir()
        names = ["monoflow-20260101T030000-aaaaaaaa", "monoflow-20260102T030000-bbbbbbbb", "monoflow-20260103T030000-cccccccc", "monoflow-manual"]
        for i, name in enumerate(names):
            folder = archive / name
            folder.mkdir()
            if i != 1:
                (folder / ".complete").touch()
            if i != 2:
                old = time.time() - 45 * 86400
                os.utime(folder, (old, old))
        outside = Path(self.temp.name) / "outside"
        outside.mkdir()
        link = archive / "monoflow-20260104T030000-dddddddd"
        link.symlink_to(outside, target_is_directory=True)
        subprocess.run(["bash", "-c", 'source "$1"; prune_backups "$2" 14', "backup-test", str(SCRIPTS / "backup-linux.sh"), str(archive)], check=True)
        self.assertFalse((archive / names[0]).exists())
        for name in names[1:]:
            self.assertTrue((archive / name).exists())
        self.assertTrue(link.is_symlink())
        self.assertTrue(outside.exists())

    def test_scheduled_pruning_keeps_queued_or_unknown_recovery_sources(self):
        archive = Path(self.temp.name) / "protected-archive"
        archive.mkdir()
        recovery = Path(self.temp.name) / "recovery-state"
        recovery.mkdir()
        tools = Path(self.temp.name) / "lock-stub"
        tools.mkdir()
        (tools / "flock").write_text("#!/bin/bash\nexit 0\n")
        (tools / "flock").chmod(0o755)
        bundle = archive / "monoflow-20260101T030000-abcdef12"
        bundle.mkdir()
        (bundle / ".complete").touch()
        old = time.time() - 45 * 86400
        os.utime(bundle, (old, old))
        env = dict(os.environ, PATH=str(tools) + os.pathsep + os.environ["PATH"])
        command = ["bash", "-c", 'source "$1"; prune_backups "$2" 14 "$3"', "backup-test", str(SCRIPTS / "backup-linux.sh"), str(archive), str(recovery)]
        for state in ["queued", "running", "unknown"]:
            (recovery / "current.json").write_text(json.dumps({"state": state}))
            subprocess.run(command, check=True, env=env)
            self.assertTrue(bundle.exists())
        (recovery / "current.json").write_text(json.dumps({"state": "succeeded"}))
        subprocess.run(command, check=True, env=env)
        self.assertFalse(bundle.exists())

    def test_missing_binary_is_rejected(self):
        (self.package / "app/MonoFlow.Web.dll").unlink()
        self.assertNotEqual(0, self.verify().returncode)

    def test_unlisted_config_is_rejected(self):
        (self.package / "app/appsettings.Production.json").write_text("{}")
        self.assertNotEqual(0, self.verify().returncode)

    def test_package_cannot_ship_the_server_production_config(self):
        (self.package / "app/appsettings.Production.json").write_text("{}")
        self.manifest()
        result = self.verify()
        self.assertNotEqual(0, result.returncode)
        self.assertIn("不能包含 appsettings.Production.json", result.stderr)

    def test_external_symlink_is_rejected(self):
        (self.package / "models/external").symlink_to(SCRIPTS / "README.md")
        self.assertNotEqual(0, self.verify().returncode)

    def test_other_runtime_and_framework_are_rejected(self):
        for field, value in (("runtime", "linux-arm64"), ("targetFramework", "net10.0"), ("selfContained", True)):
            with self.subTest(field=field):
                old = self.metadata[field]
                self.metadata[field] = value
                self.manifest()
                self.assertNotEqual(0, self.verify().returncode)
                self.metadata[field] = old

    def test_runtimeconfig_mismatch_is_rejected(self):
        (self.package / "app/MonoFlow.Web.runtimeconfig.json").write_text('{"runtimeOptions":{"tfm":"net10.0"}}')
        self.manifest()
        self.assertNotEqual(0, self.verify().returncode)

    def test_help_and_shell_syntax(self):
        for name in ("publish.sh", "publish-linux-x64.command", "publish-windows-x64.command", "deploy-linux.sh", "manage-linux.sh", "backup-linux.sh", "uninstall-linux.sh", "restore-linux.sh", "repair-production-json.sh", "install-layout.sh"):
            with self.subTest(script=name):
                path = SCRIPTS / name
                subprocess.run(["bash", "-n", str(path)], check=True)
                result = subprocess.run(["bash", str(path), "--help"], cwd=self.temp.name, capture_output=True)
                self.assertEqual(0, result.returncode)

    def test_deploy_migrates_new_installs_to_the_server_json(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        install_loop = next(line for line in source.splitlines() if line.strip().startswith("for script in deploy-linux.sh"))
        self.assertIn("repair-production-json.sh", install_loop)
        migration = source.split('if [[ "$NEW_INSTALL" = 1 ]]', 1)[1].split("if systemctl is-active", 1)[0]
        self.assertIn('monoflow_export_production_json "$RUNTIME" "$RELEASE/app"', migration)
        self.assertIn('monoflow_apply_production_json "$JSON_STAGE" "$RELEASE/app"', migration)
        self.assertIn("--no-restart-hint", migration)
        self.assertIn('install -o root -g "$APP_USER" -m 640 "$OLD_SERVER_JSON" "$RELEASE/app/appsettings.Production.json"', source)
        library = (SCRIPTS / "install-layout.sh").read_text()
        self.assertIn("monoflow_export_production_json()", library)
        self.assertIn("monoflow_apply_production_json()", library)
        self.assertIn('json="$app/appsettings.Production.json"', library)
        self.assertIn('--export-production-json "$env_dir" "$source" "$stage"', library)
        repair = (SCRIPTS / "repair-production-json.sh").read_text()
        self.assertIn('claim_json_dir "$CONFIG"', repair)
        self.assertIn('env_has_connection "$CONFIG/monoflow.env"', repair)
        self.assertIn("grep -Eiq '^[[:space:]]*ConnectionStrings__MonoFlow=.'", repair)
        self.assertIn('"$source_json" "$prefer" "$env_dir"', repair)
        self.assertIn('monoflow_apply_production_json "$stage" "$APP" "$mode"', repair)
        apply = library[library.index("monoflow_apply_production_json()"):]
        # JSON must be readable by the app group before the matching environment file wins.
        self.assertLess(apply.index('mv -f -- "$stage/appsettings.Production.json"'), apply.index('mv -f -- "$stage/monoflow.env"'))
        self.assertIn('"$APP/appsettings.Production.json"', (SCRIPTS / "backup-linux.sh").read_text())
        # Default uninstall parks the server JSON with the retained config for reinstall.
        self.assertIn('"$CONFIG/appsettings.Production.json"', (SCRIPTS / "uninstall-linux.sh").read_text())
        self.assertIn("repair-production-json.sh", (SCRIPTS / "publish.sh").read_text())

    def test_repair_reads_relative_and_standard_linux_sources_before_rebuilding(self):
        repair = (SCRIPTS / "repair-production-json.sh").read_text()
        # The invocation/script directories are searched together with the fixed Linux layouts,
        # so a copied script or a half-migrated host still finds its previous configuration.
        for marker in ('path_of "$PWD"', 'path_of "$PWD/.."', "path_of /opt/monoflow",
                       "/etc/monoflow", "/var/lib/monoflow", "/var/lib/monoflow/scheduled-backups",
                       "/var/lib/monoflow-recovery", '"/proc/$pid/environ"', "before-production-json-*",
                       "keys-before-*", ".previous-*", "appsettings.Production.json.before"):
            self.assertIn(marker, repair)
        # Live state first, then backups, then a verified local rebuild.
        process = repair.index('claim_env_file "$work/process.env"')
        migration = repair.index('for directory in ${before_dirs[@]+"${before_dirs[@]}"}')
        scheduled = repair.index("collect_dirs \"$archive\" 'monoflow-*'")
        rebuild = repair.index("本机 PostgreSQL socket 重建")
        self.assertLess(process, migration)
        self.assertLess(migration, scheduled)
        self.assertLess(scheduled, rebuild)
        # A restored database may sit beside the original; rebuilding must not guess.
        self.assertIn('[[ "$databases" = monoflow ]]', repair)
        # A pre-upgrade program still needs the environment copy until the new build is deployed.
        self.assertIn("--keep-env", repair)
        self.assertIn('cp -p -- "$env_dir/monoflow.env" "$stage/monoflow.env"', repair)
        self.assertIn('monoflow_apply_production_json "$stage" "$APP" "$mode"', repair)















    def deploy_helpers(self, commands, *arguments):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        helpers = source[source.index("verify_running_deployment()"):source.index('if [[ "$VERIFY" = 1 ]]')]
        prefix = "set -euo pipefail\nlog() { :; }\nfail() { printf '%s\\n' \"$*\" >&2; exit 1; }\n"
        return subprocess.run(["bash", "-c", prefix + helpers + commands, "test", *map(str, arguments)],
                              cwd=self.temp.name, text=True, capture_output=True)

    def test_deploy_failure_stops_new_service_preserves_code_and_does_not_roll_back(self):
        log = Path(self.temp.name) / "deploy.log"
        commands = r'''
LOG="$1"; MIGRATED=1; STOPPED=1; PREVIOUS=/old
systemctl() { printf '%s\n' "$*" >> "$LOG"; }
trap failed_deploy EXIT
systemctl start monoflow
exit 23
'''
        result = self.deploy_helpers(commands, log)
        self.assertEqual(23, result.returncode)
        self.assertEqual(["start monoflow", "stop monoflow"], log.read_text().splitlines())
        self.assertIn("应用已停止", result.stderr)
        failed_stop = self.deploy_helpers(commands.replace('>> "$LOG";', '>> "$LOG"; return 5;').replace('systemctl start monoflow\n', ''), log)
        self.assertEqual(23, failed_stop.returncode)
        self.assertIn("无法停止应用", failed_stop.stderr)

    def test_deploy_failure_before_migration_can_restart_previous_service(self):
        result = self.deploy_helpers(r'''
MIGRATED=0; STOPPED=1; PREVIOUS=/old
systemctl() { printf '%s\n' "$*"; }
trap failed_deploy EXIT
exit 17
''')
        self.assertEqual(17, result.returncode)
        self.assertEqual("start monoflow", result.stdout.strip())

    def test_same_release_checks_health_and_https_and_fails_closed(self):
        release = Path(self.temp.name) / "installed"
        release.mkdir()
        shutil.copy2(self.package / "release.json", release / "release.json")
        commands = r'''
PACKAGE="$1"; RELEASE="$2"; APP_PORT=5188; SERVER_NAME=example.test; CERT=/fake/cert
monoflow_verify_backup_directory() { printf "backup probe\n"; }
systemctl() { printf 'service %s\n' "$*"; }
curl() { printf 'probe %s\n' "$*"; }
verify_current_release
'''
        good = self.deploy_helpers(commands, self.package, release)
        self.assertEqual(0, good.returncode, good.stderr)
        self.assertIn("backup probe", good.stdout)
        self.assertIn("http://127.0.0.1:5188/health/ready", good.stdout)
        self.assertIn("https://example.test/health/ready", good.stdout)
        self.assertNotIn("stop monoflow", good.stdout)
        for failure in ('return 22;', '[[ "${@: -1}" != https:* ]] || return 22;'):
            with self.subTest(failure=failure):
                bad = self.deploy_helpers(commands.replace("curl() {", "curl() { " + failure), self.package, release)
                self.assertNotEqual(0, bad.returncode)
                self.assertIn("service stop monoflow", bad.stdout)
        bad_backup = self.deploy_helpers(commands.replace('printf "backup probe\\n";', 'return 1;'), self.package, release)
        self.assertNotEqual(0, bad_backup.returncode)
        self.assertIn("备份目录检查失败", bad_backup.stderr)
        (release / "release.json").write_text("different release")
        mismatch = self.deploy_helpers(commands, self.package, release)
        self.assertNotEqual(0, mismatch.returncode)
        self.assertNotIn("probe", mismatch.stdout)

    def mirror_helpers(self, commands, *arguments):
        return subprocess.run(["bash", "-c", 'set -euo pipefail\nsource "$1"\nshift\n' + commands,
                               "test", str(SCRIPTS / "backup-linux.sh"), *map(str, arguments)], text=True, capture_output=True)

    def test_mirror_requires_expected_mount_separate_from_data(self):
        root = Path(self.temp.name) / "mirror"
        (root / "nested").mkdir(parents=True)
        data = Path(self.temp.name) / "data"
        data.mkdir()
        commands = r'''
MIRROR="$1"; DATA="$2"
mountpoint() { return 0; }
findmnt() { if [[ "${@: -1}" = "$DATA" ]]; then printf '8:1\n'; else printf '8:2\n'; fi; }
verify_mirror "$MIRROR/nested" "$MIRROR" "$DATA"
'''
        good = self.mirror_helpers(commands, root, data)
        self.assertEqual(0, good.returncode, good.stderr)
        for altered in (commands.replace('return 0', 'return 1'), commands.replace('8:2', '8:1'),
                        commands.replace('verify_mirror "$MIRROR/nested" "$MIRROR"', 'verify_mirror "$DATA" "$MIRROR"')):
            with self.subTest(altered=altered):
                bad = self.mirror_helpers(altered, root, data)
                self.assertNotEqual(0, bad.returncode)

    def test_mount_loss_during_mirror_copy_prevents_publish_and_pruning(self):
        root = Path(self.temp.name) / "mirror"
        data = Path(self.temp.name) / "data"
        root.mkdir(); data.mkdir()
        bundle = data / "monoflow-test"
        bundle.mkdir()
        (bundle / "key").write_text("secret fixture")
        (bundle / "keys.sha256").write_text(hashlib.sha256(b"secret fixture").hexdigest() + "  key\n")
        result = self.mirror_helpers(r'''
BUNDLE="$1"; MIRROR="$2"; DATA="$3"
mountpoint() { [[ ! -f "$MIRROR/lost" ]]; }
findmnt() { if [[ "${@: -1}" = "$DATA" ]]; then printf '8:1\n'; else printf '8:2\n'; fi; }
cp() { command cp "$@"; touch "$MIRROR/lost"; }
copy_mirror "$BUNDLE" "$MIRROR" "$MIRROR" "$DATA"
touch "$DATA/pruning-reached"
''', bundle, root, data)
        self.assertNotEqual(0, result.returncode)
        self.assertFalse((root / bundle.name).exists())
        self.assertFalse((data / "pruning-reached").exists())
        self.assertTrue(bundle.exists())

    def test_uninstall_needs_separate_confirmation_for_data(self):
        script = str(SCRIPTS / "uninstall-linux.sh")
        for arguments in (["--with-data"], ["--confirm-data"], ["--check", "--yes"], ["--with-data", "--confirm-data"]):
            with self.subTest(arguments=arguments):
                result = subprocess.run(["bash", script, *arguments], cwd=self.temp.name, text=True, capture_output=True)
                self.assertNotEqual(0, result.returncode)
                self.assertIn("--yes", result.stdout + result.stderr)

    def test_uninstall_plan_is_read_only_and_keeps_data_by_default(self):
        script = str(SCRIPTS / "uninstall-linux.sh")
        for arguments in ([], ["--check"]):
            with self.subTest(arguments=arguments):
                result = subprocess.run(["bash", script, *arguments], cwd=self.temp.name, text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn("以上为计划，未做任何修改", result.stdout)
                self.assertIn("服务账号", result.stdout)
        source = (SCRIPTS / "uninstall-linux.sh").read_text()
        self.assertIn("install-layout.sh", source)
        # The only recursive removal sits behind the data flag and its symlink guard.
        self.assertEqual(1, source.count("rm -rf"))
        guard = source.split("rm -rf", 1)[0].rsplit("for directory", 1)[1]
        self.assertIn('-L "$directory"', guard)

    def test_certificate_expiry_thresholds_report_before_two_weeks(self):
        openssl = shutil.which("openssl")
        if openssl is None:
            self.skipTest("主机没有 openssl")
        folder = Path(self.temp.name) / "tls"
        folder.mkdir()
        subprocess.run([openssl, "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "5", "-subj", "/CN=erp.example.com",
                        "-keyout", str(folder / "k.pem"), "-out", str(folder / "c.pem")], check=True, capture_output=True)
        self.assertEqual(0, subprocess.run([openssl, "x509", "-in", str(folder / "c.pem"), "-noout", "-checkend", "0"], capture_output=True).returncode)
        self.assertNotEqual(0, subprocess.run([openssl, "x509", "-in", str(folder / "c.pem"), "-noout", "-checkend", "1209600"], capture_output=True).returncode)

    def test_management_status_reports_certificate_without_service_writes(self):
        mock_bin = Path(self.temp.name) / "manage-bin"
        mock_bin.mkdir()
        trace = Path(self.temp.name) / "manage-commands.log"
        for name, body in (("uname", "printf 'Linux\\n'"), ("systemctl", 'printf "systemctl %s\\n" "$*" >> "$SCRIPT_TEST_TRACE"; true'), ("journalctl", "true"), ("curl", "printf '{\"status\":\"ok\"}'"), ("fc-list", "printf 'test font\\n'")):
            path = mock_bin / name
            path.write_text("#!/bin/bash\n" + body + "\n")
            path.chmod(0o755)
        env = dict(os.environ, PATH=str(mock_bin) + os.pathsep + os.environ["PATH"], SCRIPT_TEST_TRACE=str(trace))
        result = subprocess.run(["bash", str(SCRIPTS / "manage-linux.sh"), "status"], cwd=self.temp.name, env=env, text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("HTTPS 证书", result.stdout)
        result = subprocess.run(["bash", str(SCRIPTS / "manage-linux.sh"), "logs", "nginx"], cwd=self.temp.name, env=env, text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)
        for arguments in (["status", "db"], ["diagnose", "app"], ["stop", "app", "--with-db"]):
            with self.subTest(arguments=arguments):
                self.assertNotEqual(0, subprocess.run(["bash", str(SCRIPTS / "manage-linux.sh"), *arguments], cwd=self.temp.name, env=env).returncode)
        self.assertNotIn("systemctl start", trace.read_text())

    def test_deploy_selects_package_manager_from_os_release(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        block = re.search(r'PKG=""\ncase[^\n]*\n.*?\nesac\n', source, re.S)
        self.assertIsNotNone(block, "部署脚本缺少按 os-release 选择包管理器的分支")
        for identifier, manager in (("ubuntu:24.04", "apt"), ("alinux:3", "dnf"), ("rocky:9", "dnf"), ("rocky:9.8", "dnf"), ("alinux:4", ""), ("ubuntu:22.04", ""), ("debian:12", ""), ("almalinux:9", "")):
            with self.subTest(os=identifier):
                identity = identifier.split(":")
                result = subprocess.run(["bash", "-c", block.group(0) + "printf '%s' \"$PKG\"\n"], env=dict(os.environ, ID=identity[0], VERSION_ID=identity[1]), text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(manager, result.stdout)
        self.assertNotIn("ubuntu:20", block.group(0))

    def test_incomplete_model_directory_fails_before_build(self):
        project = Path(self.temp.name) / "fake project"
        (project / "src/MonoFlow.Web").mkdir(parents=True)
        (project / "src/MonoFlow.Web/MonoFlow.Web.csproj").write_text("<Project/>")
        (project / ".runtime/models/ppocrv5-mobile").mkdir(parents=True)
        result = subprocess.run(["bash", str(SCRIPTS / "publish-linux-x64.command"), "--project", str(project), "--no-open", "--no-pause"], cwd=self.temp.name, text=True, capture_output=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("det.onnx", result.stderr)
        self.assertFalse((project / "artifacts/publish").exists())

    def test_diagnostics_and_logs_only_use_read_operations(self):
        mock_bin = Path(self.temp.name) / "mock-bin"
        mock_bin.mkdir()
        trace = Path(self.temp.name) / "commands.log"
        scripts = {
            "uname": "printf 'Linux\\n'",
            "systemctl": 'printf "systemctl %s\\n" "$*" >> "$SCRIPT_TEST_TRACE"',
            "journalctl": 'printf "journalctl %s\\n" "$*" >> "$SCRIPT_TEST_TRACE"',
            "fc-list": "printf 'test font\\n'",
            "curl": "printf '{\"status\":\"ok\"}'",
        }
        for name, body in scripts.items():
            path = mock_bin / name
            path.write_text("#!/bin/bash\n" + body + "\n")
            path.chmod(0o755)
        env = dict(os.environ, PATH=str(mock_bin) + os.pathsep + os.environ["PATH"], SCRIPT_TEST_TRACE=str(trace))
        for args in [("status",), ("diagnose",), ("logs", "--with-db")]:
            result = subprocess.run(["bash", str(SCRIPTS / "manage-linux.sh"), *args], cwd=self.temp.name, env=env, text=True, capture_output=True)
            self.assertEqual(0, result.returncode, result.stderr)
        commands = trace.read_text()
        self.assertIn("status monoflow", commands)
        self.assertIn("journalctl -u monoflow -u monoflow-postgresql", commands)
        for operation in ("start", "stop", "restart", "enable", "reload"):
            self.assertNotIn("systemctl " + operation, commands)

    def test_heredoc_templates_preserve_service_and_nginx_variables(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        values = dict(ROOT="/opt/monoflow", CONFIG="/etc/monoflow", DATA="/var/lib/monoflow", RUNTIME="/opt/monoflow/dotnet8/dotnet", APP_USER="monoflow", PG_USER="monoflowpg", PG_PREFIX="/opt/monoflow/postgresql-18", PG_DATA="/var/lib/monoflow/postgresql-18", SERVER_NAME="erp.example.com", CERT="/etc/monoflow/tls/fullchain.pem", KEY="/etc/monoflow/tls/private.key", APP_PORT="5188")
        values.update(APP="/opt/monoflow/current/app", BACKUPS="/var/lib/monoflow/backups", RECOVERY="/var/lib/monoflow-recovery", ARCHIVE="/var/lib/monoflow/scheduled-backups")
        values["maintenance_html"] = (SCRIPTS / "maintenance.html").read_text().replace("\n", "")
        def render(path):
            body = source.split("cat > " + path + " <<EOF\n", 1)[1].split("\nEOF", 1)[0]
            result = subprocess.run(["bash", "-eu", "-c", "cat <<EOF\n" + body + "\nEOF\n"], env=dict(os.environ, **values), text=True, capture_output=True)
            self.assertEqual(0, result.returncode, result.stderr)
            return result.stdout
        pg = render("/etc/systemd/system/monoflow-postgresql.service")
        self.assertIn("ExecReload=/bin/kill -HUP $MAINPID", pg)
        app = render("/etc/systemd/system/monoflow.service")
        self.assertIn("ExecStart=/opt/monoflow/dotnet8/dotnet /opt/monoflow/current/app/MonoFlow.Web.dll", app)
        self.assertIn("NoNewPrivileges=true", app)
        self.assertNotIn("ExecStartPre=", app)
        self.assertIn("ReadWritePaths=/var/lib/monoflow /var/lib/monoflow/backups /var/lib/monoflow-recovery", app)
        socket = render("/etc/systemd/system/monoflow-recovery.socket")
        self.assertIn("SocketMode=0660", socket)
        self.assertIn("SocketGroup=monoflow", socket)
        controller = render("/etc/systemd/system/monoflow-recovery@.service")
        self.assertIn("StandardInput=socket", controller)
        self.assertIn("ProtectSystem=strict", controller)
        self.assertIn("ReadWritePaths=/var/lib/monoflow-recovery /var/lib/monoflow/scheduled-backups /run/lock/monoflow-backup.lock", controller)
        self.assertNotIn("/var/lib/monoflow/scheduled-backups", app)
        rule = render("/etc/tmpfiles.d/monoflow-backup.conf")
        self.assertIn("f /run/lock/monoflow-backup.lock 0600 root root -", rule)
        self.assertNotIn("f+ ", rule)  # never replace/truncate a lock held by the backup worker
        self.assertLess(source.index("systemd-tmpfiles --create /etc/tmpfiles.d/monoflow-backup.conf"), source.index("cat > /etc/systemd/system/monoflow-recovery@.service"))
        worker = render("/etc/systemd/system/monoflow-recovery.service")
        self.assertIn("ExecStopPost=/opt/monoflow/dotnet8/dotnet /opt/monoflow/current/app/MonoFlow.Web.dll --server-recovery --interrupted", worker)
        self.assertIn("Environment=PATH=/usr/sbin:/usr/bin:/sbin:/bin", worker)
        self.assertNotIn("PartOf=monoflow", worker)
        self.assertNotIn("Restart=", worker)
        nginx = render("/etc/nginx/conf.d/monoflow.conf")
        for directive in ("map $http_upgrade $monoflow_connection_upgrade", "https://$host$request_uri", "proxy_set_header Host $host;", "proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;", "proxy_set_header X-Forwarded-Proto $scheme;", "limit_req zone=monoflow_login_ip burst=20 nodelay;"):
            self.assertIn(directive, nginx)
        self.assertIn("error_page 502 503 504 =503 @monoflow_unavailable;", nginx)
        self.assertNotIn("if (-f /var/www/monoflow-maintenance/enabled)", nginx)
        self.assertIn('add_header Cache-Control "no-store, max-age=0" always;', nginx)
        self.assertIn('add_header Retry-After 60 always;', nginx)
        response = nginx.split("location @monoflow_unavailable {", 1)[1].split("location = /auth/login", 1)[0]
        self.assertIn("系统暂不可用", response)
        self.assertNotIn("postgres", response.lower())
        self.assertNotIn("/var/", response)





    def test_login_throttle_is_declared_in_http_context(self):
        # limit_req_zone belongs to the http context: inside the server block nginx -t refuses the file. The per-IP
        # rate stays above the app's own 20/min so a mistyped password still gets the friendly 429 from the login page.
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        body = source.split("cat > /etc/nginx/conf.d/monoflow.conf <<EOF\n", 1)[1].split("\nEOF\n", 1)[0]
        zones = [line.strip() for line in body.splitlines() if line.strip().startswith("limit_req_zone ")]
        self.assertEqual(2, len(zones))
        first_server = body.index("server {")
        for zone in zones:
            self.assertLess(body.index(zone), first_server, zone)
        self.assertIn("$binary_remote_addr", zones[0])
        self.assertIn("$server_name", zones[1])
        self.assertIn("rate=30r/m", zones[0])
        location = body.index("location = /auth/login")
        self.assertLess(first_server, location)
        for directive in ("limit_req zone=monoflow_login_ip burst=20 nodelay;", "limit_req zone=monoflow_login_all burst=15 nodelay;", "proxy_pass http://127.0.0.1:$APP_PORT;"):
            self.assertIn(directive, body[location:location + 700])
        self.assertIn("limit_req_status 429;", body)

    def test_sql_dollar_quotes_are_not_expanded_by_bash(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        body = source.split("psql_admin <<'SQL'\n", 1)[1].split("\nSQL", 1)[0]
        result = subprocess.run(["bash", "-eu", "-c", "cat <<'SQL'\n" + body + "\nSQL\n"], text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(body + "\n", result.stdout)
        self.assertIn("DO $$ BEGIN", result.stdout)

    def test_ports_reject_octal_and_shell_expressions_cleanly(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        checks = "\n".join(line for line in source.splitlines() if line.startswith(('[[ "$PG_PORT"', '[[ "$APP_PORT"')))
        for port, accepted in (("5432", True), ("65535", True), ("05432", False), ("99999999999999999999", False), ("$(false)", False), ("5432+1", False), ("80", False)):
            with self.subTest(port=port):
                result = subprocess.run(["bash", "-eu", "-c", "fail() { exit 7; }\n" + checks], env=dict(os.environ, PG_PORT=port, APP_PORT="5188"), text=True, capture_output=True)
                self.assertEqual(0 if accepted else 7, result.returncode)
                self.assertEqual("", result.stderr)

    def install_state_block(self, name):
        source = (SCRIPTS / name).read_text()
        return re.search(r'# BEGIN install-state.*?# END install-state', source, re.S).group(0)

    def test_install_state_block_is_shared_by_management_scripts(self):
        blocks = {self.install_state_block(name) for name in ('uninstall-linux.sh', 'manage-linux.sh', 'backup-linux.sh')}
        self.assertEqual(1, len(blocks), '安装痕迹检测段在三个脚本之间已经不一致。')
        block = blocks.pop()
        for fingerprint in ('"$CONFIG/monoflow.env"', '"$ROOT/current"', '"$ROOT/postgresql-18"', '"$NGINX_CONF"', '"$MAINTENANCE_DIR"', '"$UNIT_DIR/$unit"', 'monoflowpg'):
            self.assertIn(fingerprint, block)
        self.assertNotIn('/etc/systemd/system/$unit', block)

    def test_uninstall_no_longer_requires_env_and_current_to_start(self):
        source = (SCRIPTS / 'uninstall-linux.sh').read_text()
        self.assertIn('[[ "$INSTALL_STATE" != none ]] || fail', source)
        self.assertIn('本机是未完成的部署', source)
        self.assertNotIn('[[ -r "$CONFIG/monoflow.env" || -e "$ROOT/current" ]] || fail', source)
        # The lock must stay reachable when /etc/monoflow was never created, and the one recursive removal keeps its symlink guard.
        self.assertIn('[[ -d "$CONFIG" ]] || LOCK_DIR=/run/lock', source)
        self.assertEqual(1, source.count('rm -rf'))
        self.assertIn('rmdir -- "$MAINTENANCE_DIR"', source)

    def test_install_state_recognises_a_half_finished_install(self):
        block = self.install_state_block('uninstall-linux.sh')
        with tempfile.TemporaryDirectory() as directory:
            host = Path(directory)
            root, data, config, units, maintenance, nginx = (host / 'opt', host / 'var', host / 'etc', host / 'units', host / 'www', host / 'nginx.conf')
            preamble = (f'ROOT="{root}" DATA="{data}" CONFIG="{config}" UNIT_DIR="{units}" '
                        f'MAINTENANCE_DIR="{maintenance}" NGINX_CONF="{nginx}" UNITS=(monoflow.service monoflow-postgresql.service)\nset -euo pipefail\n')
            probe = preamble + block + '\nprintf "%s %s" "$INSTALL_STATE" "${#INSTALL_FOUND[@]}"\n'
            def state():
                result = subprocess.run(['bash', '-c', probe], text=True, capture_output=True)
                self.assertEqual('', result.stderr, result.stdout)
                value, count = result.stdout.split()
                return value, int(count)
            self.assertEqual(('none', 0), state())
            (root / 'releases').mkdir(parents=True)
            units.mkdir(); (units / 'monoflow.service').write_text('[Unit]\n')
            maintenance.mkdir()
            self.assertEqual('partial', state()[0])
            config.mkdir(); (config / 'monoflow.env').write_text('ASPNETCORE_ENVIRONMENT=Production\n')
            self.assertEqual('installed', state()[0])




    def test_app_port_comes_from_the_package_appsettings_only(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        derivation = [line for line in source.splitlines() if line.strip().startswith(('APP_URL="$(', 'APP_PORT="${APP_URL', 'APP_PORT="${APP_PORT'))]
        self.assertEqual(3, len(derivation))
        self.assertNotIn('APP_PORT="${MONOFLOW_APP_PORT', source)
        self.assertNotIn('"ASPNETCORE_URLS=', source)
        self.assertIn("printf '%s %s\\n' \"$PG_PORT\" \"$APP_PORT\" > \"$CONFIG/ports\"", source)
        script = 'set -euo pipefail\nAPP_PORT=""\n' + '\n'.join(derivation) + '\nprintf "%s" "$APP_PORT"\n'
        with tempfile.TemporaryDirectory() as directory:
            settings = Path(directory) / "app" / "appsettings.json"
            settings.parent.mkdir()
            for url, expected in (('http://127.0.0.1:5199', '5199'), ('http://0.0.0.0:6001/', '6001'), ('http://127.0.0.1:5199;https://127.0.0.1:5200', '5200')):
                settings.write_text(json.dumps({'Urls': url, 'Logging': {}}))
                result = subprocess.run(['bash', '-c', script], env=dict(os.environ, PACKAGE=directory), text=True, capture_output=True)
                self.assertEqual(expected, result.stdout, result.stderr)

    def test_port_pipeline_reads_all_output_under_pipefail(self):
        source = (SCRIPTS / "deploy-linux.sh").read_text()
        condition = next(line for line in source.splitlines() if line.startswith('if ss -H -ltn "sport = :$APP_PORT"'))
        producer = '''ss() { "$SCRIPT_TEST_PYTHON" -c 'import sys; sys.stdout.write("LISTEN 127.0.0.1:5188\\n" * 100000)'; }\n'''
        result = subprocess.run(["bash", "-euo", "pipefail", "-c", producer + condition + "\nprintf 'occupied\\n'\nelse\nprintf 'free\\n'\nfi\n"], env=dict(os.environ, APP_PORT="5188", SCRIPT_TEST_PYTHON=sys.executable), text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual("occupied\n", result.stdout)
        self.assertEqual("", result.stderr)


class DeploymentReuseTests(unittest.TestCase):
    """首发时"已有的就别再下一份"和"下载的东西必须过校验"这两条判定，不安装、不停服务。"""

    SHIM = r'''
log() { printf '%s\n' "$*"; }
fail() { printf '%s\n' "$*" >&2; exit 1; }
download() {
  printf '%s\n' "$1" >> "$TRACE"
  if [[ "$1" == *dotnet-install.sh ]]; then cp "${FAKE_DOTNET_INSTALLER:-/dev/null}" "$2"; else : > "$2"; fi
}
'''

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.root = self.base / "opt"
        self.config = self.base / "etc"
        self.bin = self.base / "bin"
        self.trace = self.base / "trace.log"
        (self.root / "downloads").mkdir(parents=True)
        self.config.mkdir(parents=True)
        self.bin.mkdir(parents=True)
        self.source = (SCRIPTS / "deploy-linux.sh").read_text()
        # dotnet-install.sh 的替身：只按 --install-dir 造一个能报 ASP.NET Core 8 的 dotnet。
        (self.base / "dotnet-template").write_text('#!/bin/bash\n'
                                                   'if [ "$1" = "--list-runtimes" ]; then printf \'Microsoft.AspNetCore.App 8.0.11\\n\'; fi\n')
        fake = self.base / "dotnet-install.sh"
        fake.write_text('#!/bin/bash\n'
                        'dir=""\n'
                        'while [[ $# -gt 0 ]]; do if [ "$1" = "--install-dir" ]; then dir="$2"; shift 2; else shift; fi; done\n'
                        'mkdir -p "$dir"\n'
                        'cp "$FAKE_DOTNET_TEMPLATE" "$dir/dotnet"\n'
                        'chmod 755 "$dir/dotnet"\n')
        fake.chmod(0o755)

    def block(self, start, end, include=False):
        begin = self.source.index(start)
        stop = self.source.index(end, begin)
        return self.source[begin:stop + len(end) if include else stop]

    def helpers(self):
        return self.block("has_aspnetcore8() {", "# BEGIN acme helpers")

    def fake_dotnet(self, name, *runtimes):
        path = self.bin / name
        body = "#!/bin/bash\n"
        if runtimes:
            body += 'if [ "$1" = "--list-runtimes" ]; then\n'
            body += "".join(f"  printf '{line}\\n'\n" for line in runtimes)
            body += "fi\n"
        path.write_text(body)
        path.chmod(0o755)
        return path

    def shell(self, body, extra_env=None, path=None):
        header = (f'ROOT={self.root}\nCONFIG={self.config}\nRUNTIME="$ROOT/dotnet8/dotnet"\n'
                  f'CERT={self.config}/tls/fullchain.pem\n'
                  f'TRACE={self.trace}\n')
        result = subprocess.run(["bash", "-c", header + self.SHIM + body], text=True, capture_output=True,
                                cwd=self.base, env=dict(os.environ, PATH=(str(path) if path else str(self.bin)) + os.pathsep + os.environ["PATH"],
                                                       FAKE_DOTNET_INSTALLER=str(self.base / "dotnet-install.sh"),
                                                       FAKE_DOTNET_TEMPLATE=str(self.base / "dotnet-template"),
                                                       **(extra_env or {})))
        return result

    def traced(self):
        return self.trace.read_text() if self.trace.exists() else ""

    def test_private_runtime_copy_wins_over_system_dotnet(self):
        private = self.fake_dotnet("private-dotnet", "Microsoft.AspNetCore.App 8.0.11 [linux-x64]")
        (self.root / "dotnet8").mkdir()
        (self.root / "dotnet8" / "dotnet").write_text(private.read_text())
        (self.root / "dotnet8" / "dotnet").chmod(0o755)
        self.fake_dotnet("dotnet", "Microsoft.AspNetCore.App 8.0.20 [linux-x64]")
        result = self.shell(self.helpers() + self.block('\nif has_aspnetcore8 "$RUNTIME"; then\n', '"$CONFIG/dotnet"\n', include=True))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("复用已安装的专用 ASP.NET Core 8 Runtime", result.stdout)
        self.assertEqual(self.root / "dotnet8" / "dotnet", Path((self.config / "dotnet").read_text().strip()))
        self.assertNotIn("dot.net", self.traced())

    def test_system_dotnet_is_reused_when_no_private_copy(self):
        self.fake_dotnet("dotnet", "Microsoft.AspNetCore.App 8.0.20 [linux-x64]", "Microsoft.NETCore.App 8.0.20 [linux-x64]")
        result = self.shell(self.helpers() + self.block('\nif has_aspnetcore8 "$RUNTIME"; then\n', '"$CONFIG/dotnet"\n', include=True))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(f"复用系统 dotnet：{self.bin / 'dotnet'}", result.stdout)
        self.assertEqual(str(self.bin / "dotnet"), (self.config / "dotnet").read_text().strip())
        self.assertNotIn("dot.net", self.traced())
        self.assertFalse((self.root / "dotnet8").exists())

    def test_installs_private_copy_when_nothing_qualifies(self):
        self.fake_dotnet("dotnet", "Microsoft.NETCore.App 10.0.0 [linux-x64]")
        result = self.shell(self.helpers() + self.block('\nif has_aspnetcore8 "$RUNTIME"; then\n', '"$CONFIG/dotnet"\n', include=True))
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn("安装专用 ASP.NET Core 8 Runtime", result.stdout)
        self.assertIn("https://dot.net/v1/dotnet-install.sh", self.traced())
        self.assertEqual(str(self.root / "dotnet8" / "dotnet"), (self.config / "dotnet").read_text().strip())

    def test_refuses_monoflow_dotnet_without_aspnetcore8(self):
        broken = self.fake_dotnet("broken-dotnet", "Microsoft.NETCore.App 10.0.0 [linux-x64]")
        result = self.shell(self.helpers() + self.block('\nif has_aspnetcore8 "$RUNTIME"; then\n', '"$CONFIG/dotnet"\n', include=True),
                          extra_env={"MONOFLOW_DOTNET": str(broken)})
        self.assertNotEqual(0, result.returncode)
        self.assertIn("没有 Microsoft.AspNetCore.App 8.x", result.stderr)
        self.assertFalse((self.config / "dotnet").exists())

    def test_recorded_runtime_falls_back_to_the_private_copy(self):
        resolver = next(line for line in (SCRIPTS / "backup-linux.sh").read_text().splitlines() if line.startswith("dotnet_bin() {"))
        chosen = self.fake_dotnet("system-dotnet", "Microsoft.AspNetCore.App 8.0.11 [linux-x64]")
        script = f'ROOT={self.root}\nCONFIG={self.config}\n{resolver}\ndotnet_bin\n'
        for record, expected in ((None, self.root / "dotnet8" / "dotnet"), (chosen, chosen), (Path("/removed/dotnet"), self.root / "dotnet8" / "dotnet")):
            with self.subTest(record=str(record)):
                if record is None:
                    (self.config / "dotnet").unlink(missing_ok=True)
                else:
                    (self.config / "dotnet").write_text(f"{record}\n")
                result = subprocess.run(["bash", "-c", script], text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(str(expected), result.stdout.strip())

    def test_consumers_and_generated_env_use_the_resolved_runtime(self):
        deploy = (SCRIPTS / "deploy-linux.sh").read_text()
        self.assertIn('DOTNET_ROOT=$DOTNET_HOME', deploy)
        self.assertIn('printf \'%s\\n\' "$RUNTIME" > "$CONFIG/dotnet"', deploy)
        self.assertIn('-p \"EnvironmentFile=$CONFIG/monoflow.env\"', (SCRIPTS / "backup-linux.sh").read_text())
        restore = (SCRIPTS / "restore-linux.sh").read_text()
        self.assertIn('read -r runtime < "$CONFIG/dotnet"', restore)
        self.assertIn('"$runtime" "$APP/MonoFlow.Web.dll" --server-recovery "$@"', restore)
        self.assertNotIn('pg_restore', restore)
        self.assertNotIn('python3', restore)
        self.assertNotIn('systemctl reload nginx', restore)
        self.assertIn(".NET 运行时：", (SCRIPTS / "manage-linux.sh").read_text())
        # 专用副本只允许作为各脚本里那一处兜底出现，其余调用点必须走部署记录。
        for name in ("deploy-linux.sh", "backup-linux.sh", "manage-linux.sh"):
            self.assertEqual(1, (SCRIPTS / name).read_text().count('"$ROOT/dotnet8/dotnet"'), name)


if __name__ == "__main__":
    unittest.main(verbosity=2)
