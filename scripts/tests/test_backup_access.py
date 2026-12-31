"""Backup directory probes and management wiring, with simulated Linux service commands."""
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]


class BackupAccessTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(dir='/tmp', prefix='mf-backup-')
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name).resolve()
        self.root = self.base / 'installed'
        self.config = self.root / 'config'
        self.config.mkdir(parents=True)
        self.backups = self.root / 'backups/manual'
        self.envfile = self.config / 'monoflow.env'
        self.envfile.write_text(f'Backup__Directory={self.backups}\n')
        (self.config / 'ports').write_text('54321 5188\n')
        self.proc = self.base / 'proc'
        (self.proc / '123').mkdir(parents=True)
        (self.proc / '123/environ').write_bytes(f'Backup__Directory={self.backups}\0'.encode())
        self.helper = self.base / 'install-layout.sh'
        self.helper.write_text((SCRIPTS / 'install-layout.sh').read_text().replace('/proc/', str(self.proc) + '/'))
        self.bin = self.base / 'bin'
        self.bin.mkdir()
        self.trace = self.base / 'trace'
        self.env = dict(os.environ, PATH=str(self.bin) + os.pathsep + os.environ['PATH'],
                        TRACE=str(self.trace), TEST_CONFIG=str(self.config))
        self.stub('uname', 'echo Linux')
        self.stub('systemctl', '''echo "systemctl $*" >> "$TRACE"
case "$*" in
  *--property=EnvironmentFiles*) echo "$TEST_CONFIG/monoflow.env (ignore_errors=no)" ;;
  *--property=LoadState*) echo loaded ;;
  *--property=MainPID*) echo "${TEST_PID:-123}" ;;
  *--property=User*) echo monoflow ;;
esac''')
        self.stub('curl', 'exit 0')
        self.stub('runuser', '''echo "runuser $*" >> "$TRACE"
[[ "$1 $2 $3" = '-u monoflow --' ]] || exit 9
shift 3
exec "$@"''')
        self.stub('nsenter', '''echo "nsenter $*" >> "$TRACE"
[[ "$1 $2 $3 $4" = '--target 123 --mount --' ]] || exit 9
if [[ -n "${TEST_NS_ERROR:-}" ]]; then echo "$TEST_NS_ERROR" >&2; exit 1; fi
shift 4
exec "$@"''')
        # macOS lacks GNU readlink -m and cannot chown to the Linux application account.
        self.stub('readlink', 'exec python3 -c \'import os,sys; print(os.path.realpath(sys.argv[-1]))\' "$@"')
        self.stub('install', '''echo "install $*" >> "$TRACE"
if [[ -n "${TEST_INSTALL_ERROR:-}" ]]; then echo 'Read-only file system' >&2; exit 1; fi
[[ "$1 $2 $3 $4 $5 $6 $7 $8" = '-d -o monoflow -g monoflow -m 700 --' ]] || exit 9
mkdir -p -- "${@: -1}"
chmod 700 "${@: -1}"''')

    def stub(self, name, body):
        path = self.bin / name
        path.write_text('#!/bin/bash\nset -eu\n' + body + '\n')
        path.chmod(0o755)

    def run_helper(self, command, **env):
        return subprocess.run(['bash', '-euo', 'pipefail', '-c',
                               f'source {shlex.quote(str(self.helper))}\n'
                               f'monoflow_layout {shlex.quote(str(self.root))}\n' + command],
                              env=dict(self.env, **env), text=True, capture_output=True)

    def manage(self, *args, **env):
        scripts = self.root / 'scripts'
        scripts.mkdir(exist_ok=True)
        (scripts / 'install-layout.sh').write_text(self.helper.read_text())
        # Root checks are bypassed only in this isolated copy; all mutation tools are shims.
        source = (SCRIPTS / 'manage-linux.sh').read_text().replace('[[ $EUID -eq 0 ]]', 'true')
        (scripts / 'manage-linux.sh').write_text(source)
        return subprocess.run(['bash', str(scripts / 'manage-linux.sh'), *args],
                              env=dict(self.env, **env), text=True, capture_output=True)

    def test_preparation_preserves_backup_contents_and_cleans_probe(self):
        self.backups.mkdir(parents=True)
        existing = self.backups / 'database.dump'
        existing.write_text('keep')
        result = self.run_helper('monoflow_prepare_backup_directory\nmonoflow_verify_backup_directory')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(['database.dump'], sorted(p.name for p in self.backups.iterdir()))
        self.assertEqual('keep', existing.read_text())
        self.assertIn('nsenter --target 123 --mount -- runuser -u monoflow --', self.trace.read_text())
        self.assertIn('备份目录可写', result.stdout)

    def test_reads_quoted_configuration_without_shell_execution(self):
        path = self.backups / 'custom'
        self.envfile.write_text(f'Ignored=$(touch {self.base}/executed)\nBackup__Directory="{path}"\n')
        result = self.run_helper('monoflow_prepare_backup_directory')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(path.is_dir())
        self.assertFalse((self.base / 'executed').exists())
        self.envfile.write_text(f'Backup__Directory=$(touch {self.base}/executed)\n')
        self.assertNotEqual(0, self.run_helper('monoflow_prepare_backup_directory').returncode)
        self.assertFalse((self.base / 'executed').exists())

    def test_external_and_symlink_directories_are_not_chowned(self):
        external = self.base / 'external'
        external.mkdir(mode=0o750)
        for path in (external, self.backups):
            if path == self.backups:
                path.parent.mkdir(parents=True)
                path.symlink_to(external, target_is_directory=True)
            self.envfile.write_text(f'Backup__Directory={path}\n')
            result = self.run_helper('monoflow_prepare_backup_directory')
            self.assertEqual(0, result.returncode, result.stderr)
            self.assertNotIn('install ', self.trace.read_text())
            self.assertEqual(0o750, external.stat().st_mode & 0o777)
        self.envfile.write_text(f'Backup__Directory={self.base}/missing\n')
        self.assertNotEqual(0, self.run_helper('monoflow_prepare_backup_directory').returncode)

    def test_probe_cleans_up_after_write_failure(self):
        self.backups.mkdir(parents=True)
        self.stub('mktemp', 'path="${1%XXXXXXXX}failure"\nmkdir "$path"\necho "$path"')
        # A directory in place of the probe forces the shell write to fail.
        self.stub('rm', 'rmdir -- "${@: -1}"')
        result = self.run_helper('monoflow_prepare_backup_directory')
        self.assertNotEqual(0, result.returncode)
        self.assertEqual([], list(self.backups.iterdir()))

    def test_restart_prepares_and_reloads_before_restart_and_probes_after(self):
        result = self.manage('restart', 'app')
        self.assertEqual(0, result.returncode, result.stderr)
        trace = self.trace.read_text()
        self.assertLess(trace.index('install '), trace.index('systemctl daemon-reload'))
        self.assertLess(trace.index('systemctl daemon-reload'), trace.index('systemctl restart monoflow'))
        self.assertLess(trace.index('systemctl restart monoflow'), trace.index('nsenter '))
        self.assertNotIn('restart monoflow-postgresql', trace)

    def test_host_failure_prevents_restart(self):
        result = self.manage('restart', 'app', TEST_INSTALL_ERROR='1')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('宿主机挂载是否只读', result.stderr)
        self.assertNotIn('systemctl restart', self.trace.read_text())

    def test_application_mount_failure_cannot_pass_health(self):
        for error, message in [('Read-only file system', '只读文件系统'), ('Permission denied', '权限不足')]:
            result = self.manage('restart', 'app', TEST_NS_ERROR=error)
            self.assertNotEqual(0, result.returncode)
            self.assertIn(message, result.stderr)
            self.assertIn('ReadWritePaths', result.stderr)
            self.assertNotIn('应用运行正常', result.stdout)

    def test_invalid_process_does_not_probe_as_root(self):
        self.backups.mkdir(parents=True)
        result = self.run_helper('monoflow_verify_backup_directory', TEST_PID='0')
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn('nsenter ', self.trace.read_text())

    def test_stale_process_configuration_cannot_report_success(self):
        self.backups.mkdir(parents=True)
        (self.proc / '123/environ').write_bytes(b'Backup__Directory=/old/backup\0Secret=never-print-me\0')
        result = self.run_helper('monoflow_verify_backup_directory')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('备份目录配置与当前安装配置不一致', result.stderr)
        self.assertNotIn('never-print-me', result.stderr + result.stdout)
        self.assertNotIn('nsenter ', self.trace.read_text())

    def test_start_app_checks_backup_without_forcing_restart(self):
        result = self.manage('start', 'app')
        self.assertEqual(0, result.returncode, result.stderr)
        trace = self.trace.read_text()
        self.assertIn('systemctl daemon-reload', trace)
        self.assertIn('systemctl start monoflow', trace)
        self.assertIn('nsenter ', trace)
        self.assertNotIn('systemctl restart', trace)

    def test_unrelated_service_operations_do_not_prepare_or_probe(self):
        for args in [('start', 'db'), ('restart', 'nginx'), ('stop', 'app')]:
            self.trace.write_text('')
            result = self.manage(*args)
            self.assertEqual(0, result.returncode, result.stderr)
            trace = self.trace.read_text()
            self.assertNotIn('install ', trace)
            self.assertNotIn('nsenter ', trace)
            self.assertNotIn('daemon-reload', trace)


if __name__ == '__main__':
    unittest.main()
