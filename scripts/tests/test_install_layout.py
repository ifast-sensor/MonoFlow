"""Filesystem-only deployment layout tests. No system services or database operations."""
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]

class InstallationLayoutTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(dir='/tmp', prefix='mf-')
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name).resolve()
        self.root = self.base / 'installed'
        self.root.mkdir()
        self.source = (SCRIPTS / 'deploy-linux.sh').read_text()

    def run_shell(self, body, **values):
        return subprocess.run(['bash', '-euo', 'pipefail', '-c', body],
                              env=dict(os.environ, **{k: str(v) for k, v in values.items()}),
                              text=True, capture_output=True)

    def layout(self, root=None):
        return self.run_shell('source "$HELPER"\nmonoflow_layout "$TARGET"\nprintf "%s\\n" "$ROOT" "$APP" "$CONFIG" "$DATA" "$BACKUPS" "$RECOVERY"',
                              HELPER=SCRIPTS / 'install-layout.sh', TARGET=root or self.root)

    def test_flat_paths_follow_script_installation_not_working_directory(self):
        result = self.layout()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([str(self.root), str(self.root / 'app'), str(self.root / 'config'),
                          str(self.root / 'data'), str(self.root / 'backups/manual'),
                          str(self.root / 'data/recovery')], result.stdout.splitlines())

    def test_legacy_install_preserves_runtime_data_and_recovery(self):
        # Remap only the fixed legacy roots into this isolated filesystem.
        old = self.base / 'old'; old.mkdir()
        config = self.base / 'etc'; config.mkdir()
        helper = (SCRIPTS / 'install-layout.sh').read_text().replace('/opt/monoflow', str(old)).replace('/etc/monoflow', str(config))
        result = self.run_shell(helper + '\nmonoflow_layout "$TARGET"\nprintf "%s\\n" "$LEGACY" "$APP" "$DATA" "$RECOVERY"', TARGET=old)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(['1', str(old / 'current/app'), '/var/lib/monoflow', '/var/lib/monoflow-recovery'], result.stdout.splitlines())

    def test_unsafe_root_is_rejected(self):
        for root in ['/tmp', '/', '/home', self.base / 'bad name']:
            if isinstance(root, Path): root.mkdir()
            self.assertNotEqual(0, self.layout(root).returncode)

    def test_other_installation_cannot_be_taken_over(self):
        command = 'source "$HELPER"\nmonoflow_layout "$TARGET"\nsystemctl() { printf "%s\\n" "$ENV_FILE"; }\nmonoflow_check_owner'
        for value, expected in [(str(self.root / 'config/monoflow.env') + ' (ignore_errors=no)', 0),
                                ('/other/config/monoflow.env (ignore_errors=no)', 1), ('', 0)]:
            result = self.run_shell(command, HELPER=SCRIPTS / 'install-layout.sh', TARGET=self.root, ENV_FILE=value)
            self.assertEqual(expected, result.returncode, result.stderr)

    def test_missing_unit_allows_install_but_systemd_failure_does_not(self):
        body = 'source "$HELPER"\nmonoflow_layout "$TARGET"\nsystemctl() { if [[ "$*" = *LoadState* ]]; then printf "%s" "$LOAD_STATE"; else return 1; fi; }\nmonoflow_check_owner'
        for state, expected in [('not-found', 0), ('', 1)]:
            result = self.run_shell(body, HELPER=SCRIPTS / 'install-layout.sh', TARGET=self.root, LOAD_STATE=state)
            self.assertEqual(expected, result.returncode, result.stderr)

    def stage(self, package):
        begin = self.source.index('if [[ "$LEGACY" = 1 ]]; then\n  RELEASE=')
        end = self.source.index('# systemd-run reads', begin)
        # The block sources model-files.sh relative to $0, as when deploy runs normally.
        block = self.source[begin:end].replace('chown -R root:root "$RELEASE/app"\n', '').replace('"$(dirname "$0")/model-files.sh"', shlex.quote(str(SCRIPTS / 'model-files.sh')))
        return self.run_shell('fail() { echo "$*" >&2; exit 1; }\n' + block + '\nprintf "%s\\n" "$RELEASE"',
                              LEGACY=0, ROOT=self.root, APP=self.root / "app", CONFIG=self.root / 'config', PACKAGE=package, VERSION='20261023000000',
                              NEW_INSTALL=int(not (self.root / 'config/installed-release.json').exists()))

    def populate(self, path, value):
        (path / 'app').mkdir(exist_ok=True)
        (path / 'app/MonoFlow.Web.dll').write_text(value)
        (path / 'release.json').write_text(value)
        (path / 'config').mkdir(exist_ok=True)
        (path / 'config/monoflow.env').write_text('Storage__Root=preserve\n')

    def test_first_install_uses_package_app_without_duplicate_and_does_not_expose_config(self):
        self.populate(self.root, 'new')
        (self.root / 'config').chmod(0o700)
        result = self.stage(self.root)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(str(self.root), result.stdout.strip())
        self.assertFalse((self.root / 'releases').exists())
        self.assertEqual(0o700, (self.root / 'config').stat().st_mode & 0o777)

    def test_upgrade_stages_then_switches_app_and_keeps_data_config_and_old_code(self):
        self.populate(self.root, 'old')
        (self.root / 'config/installed-release.json').write_text('old')
        (self.root / 'data').mkdir(); (self.root / 'data/important').write_text('keep')
        package = self.base / 'package'; package.mkdir(); self.populate(package, 'new')
        result = self.stage(package)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('old', (self.root / 'app/MonoFlow.Web.dll').read_text())
        begin = self.source.index('if [[ "$LEGACY" = 1 ]]; then\n  [[ ! -e "$ROOT/current.next"')
        end = self.source.index('\nACTIVATED=1\ncat >', begin)
        result = self.run_shell('fail() { echo "$*" >&2; exit 1; }\n' + self.source[begin:end], LEGACY=0,
                              ROOT=self.root, CONFIG=self.root / 'config', PACKAGE=package,
                              RELEASE=self.root / '.upgrade-20261023000000', VERSION='20261023000000')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual('new', (self.root / 'app/MonoFlow.Web.dll').read_text())
        self.assertEqual('old', (self.root / '.previous-20261023000000/MonoFlow.Web.dll').read_text())
        self.assertEqual('keep', (self.root / 'data/important').read_text())
        self.assertEqual('Storage__Root=preserve\n', (self.root / 'config/monoflow.env').read_text())
        self.assertNotEqual(0, self.stage(self.root).returncode)  # Never overwrite live app in place.

    def test_uninstall_targets_never_include_flat_root_or_business_data_by_default(self):
        source = (SCRIPTS / 'uninstall-linux.sh').read_text()
        begin = source.index('if [[ "$LEGACY" = 1 ]]; then TARGETS=')
        end = source.index('for directory in', begin)
        command = 'source "$HELPER"\nmonoflow_layout "$TARGET"\n' + source[begin:end] + '\nprintf "%s\\n" "${TARGETS[@]}"'
        result = self.run_shell(command, HELPER=SCRIPTS / 'install-layout.sh', TARGET=self.root, WITH_DATA=0)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual([str(self.root / part) for part in ['app', 'dotnet8', 'downloads']], result.stdout.splitlines())

if __name__ == '__main__': unittest.main()
