import configparser
import os
from pathlib import Path
import shlex
import subprocess
import tempfile
import unittest


SOURCE = (Path(__file__).resolve().parents[1] / 'deploy-linux.sh').read_text()


class PostgresPackageTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.config = self.root / 'config'
        self.config.mkdir()
        self.prefix = self.root / 'application-pg'
        self.vendor = self.root / 'vendor-pg'
        self.share = self.root / 'vendor-share'
        self.data = self.root / 'data'
        self.data.mkdir()
        self.policy = self.root / 'policy-rc.d'
        self.create = self.root / 'postgresql-common/createcluster.conf'
        self.create.parent.mkdir()
        self.trace = self.root / 'trace'
        start = SOURCE.index('install_postgres_rpms() {')
        end = SOURCE.index('\nconfigure_postgres_program\n', start)
        self.functions = SOURCE[start:end]
        for old, new in {
            '/etc/pki/rpm-gpg': self.root / 'keys',
            '/etc/yum.repos.d': self.root / 'repos',
            '/usr/share/keyrings': self.root / 'keys',
            '/etc/apt/sources.list.d': self.root / 'repos',
            '/usr/sbin/policy-rc.d': self.policy,
            '/etc/postgresql-common/createcluster.conf': self.create,
        }.items():
            self.functions = self.functions.replace(old, str(new))

    def run_install(self, manager='dnf', action='configure_postgres_program', **settings):
        values = dict(PKG=manager, ID='alinux', PG_EL='8', PG_PREFIX=str(self.prefix),
                      PG_PACKAGE_PREFIX=str(self.vendor), PG_PACKAGE_SHARE=str(self.share),
                      PG_DATA=str(self.data), CONFIG=str(self.config), TRACE=str(self.trace),
                      POLICY=str(self.policy), CREATE=str(self.create), INSTALLED='', FAIL_INSTALL='0',
                      PG_RUN=str(self.root / 'pg-run'), PG_PORT='5432', SELINUX='Disabled',
                      PORT_RULES='postgresql_port_t tcp 5432, 9898', PORT_ADD_FAIL='0', FCONTEXT_EXISTS='0',
                      APT_SOURCE_READY='0')
        values.update(settings)
        script = 'set -euo pipefail\n' + ''.join(f'{key}={shlex.quote(value)}\n' for key, value in values.items())
        script += r'''
log() { :; }
fail() { printf '%s\n' "$*" >&2; exit 1; }
download() { printf 'download %s\n' "$1" >> "$TRACE"; printf 'verified-key-fixture\n' > "$2"; }
installed() { [[ " $INSTALLED " = *" $1 "* ]]; }
rpm() { if [[ "$1" = -q ]]; then installed "$2"; else printf 'import %s\n' "$2" >> "$TRACE"; fi; }
dpkg-query() { installed "${@: -1}" && printf 'install ok installed'; }
apt-cache() { [[ "$APT_SOURCE_READY" = 1 ]]; }
getenforce() { printf '%s\n' "$SELINUX"; }
semanage() {
  printf 'semanage %s\n' "$*" >> "$TRACE"
  if [[ "$1 $2" = 'port -l' ]]; then printf '%s\n' "$PORT_RULES"
  elif [[ "$1 $2" = 'port -a' ]]; then [[ "$PORT_ADD_FAIL" = 0 ]]
  elif [[ "$1 $2" = 'fcontext -a' ]]; then [[ "$FCONTEXT_EXISTS" = 0 ]]
  else return 0; fi
}
restorecon() { printf 'restorecon %s\n' "$*" >> "$TRACE"; }
make_programs() {
  mkdir -p "$PG_PACKAGE_PREFIX/bin" "$PG_PACKAGE_PREFIX/lib" "$PG_PACKAGE_SHARE/extension"
  printf '#!/bin/sh\nprintf "postgres (PostgreSQL) 18.6\\n"\n' > "$PG_PACKAGE_PREFIX/bin/postgres"
  chmod 755 "$PG_PACKAGE_PREFIX/bin/postgres"
  : > "$PG_PACKAGE_PREFIX/lib/vector.so"
  : > "$PG_PACKAGE_SHARE/extension/vector.control"
}
dnf() { printf 'dnf %s\n' "$*" >> "$TRACE"; [[ "$FAIL_INSTALL" = 0 ]] || return 42; make_programs; }
apt-get() {
  printf 'apt %s\n' "$*" >> "$TRACE"
  [[ "$1" != update ]] || return 0
  # All package scripts must see the temporary no-start policy, including postgresql-common.
  local denied=0; "$POLICY" || denied=$?
  [[ "$denied" = 101 ]] || return 73
  if [[ " $* " = *' postgresql-common '* ]]; then
    [[ -e "$CREATE" ]] || printf '# original defaults\ncreate_main_cluster = true\n' > "$CREATE"
    return 0
  fi
  [[ "$(tail -n 1 "$CREATE")" = 'create_main_cluster = false' ]] || return 74
  [[ "$FAIL_INSTALL" = 0 ]] || return 42
  make_programs
}
'''
        return subprocess.run(['bash', '-c', script + self.functions + '\n' + action + '\n'],
                              text=True, errors='replace', capture_output=True, env=os.environ)

    def test_alinux_uses_el8_signed_mirror_and_preserves_shared_executable_path(self):
        result = self.run_install()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(self.vendor, self.prefix.resolve())
        repo = configparser.ConfigParser()
        repo.read(self.root / 'repos/monoflow-pgdg.repo')
        for section in ('18', 'common'):
            entry = repo[f'monoflow-pgdg-{section}']
            self.assertIn(f'mirrors.aliyun.com/postgresql/repos/yum/{section}/redhat/rhel-8-x86_64/', entry['baseurl'])
            self.assertEqual('1', entry['gpgcheck'])
            self.assertEqual('1', entry['repo_gpgcheck'])
            self.assertEqual('0', entry['enabled'])
            self.assertNotIn('$releasever', entry['baseurl'])
        self.assertIn('postgresql18 postgresql18-server pgvector_18', self.trace.read_text())

    def test_rocky_selects_el9_without_alibaba_release_mapping(self):
        result = self.run_install(ID='rocky', PG_EL='9')
        self.assertEqual(0, result.returncode, result.stderr)
        repo = (self.root / 'repos/monoflow-pgdg.repo').read_text()
        self.assertIn('rhel-9-x86_64', repo)
        self.assertNotIn('mirrors.aliyun.com', repo)

    def test_package_failure_does_not_create_executable_link_or_touch_data(self):
        sentinel = self.data / 'existing'
        sentinel.write_text('keep')
        result = self.run_install(FAIL_INSTALL='1')
        self.assertEqual(42, result.returncode, result.stderr)
        self.assertFalse(self.prefix.exists())
        self.assertEqual('keep', sentinel.read_text())

    def test_complete_legacy_source_install_is_reused_without_package_operations(self):
        (self.prefix / 'bin').mkdir(parents=True)
        (self.prefix / 'share/extension').mkdir(parents=True)
        (self.prefix / 'share/extension/vector.control').touch()
        for name, body in (('postgres', 'exit 0'), ('pg_config', 'printf /legacy/lib')):
            path = self.prefix / 'bin' / name
            path.write_text('#!/bin/sh\n' + body + '\n')
            path.chmod(0o755)
        (self.data / 'PG_VERSION').write_text('18')
        result = self.run_install()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.trace.exists())
        self.assertFalse(self.prefix.is_symlink())

    def test_partial_legacy_install_is_not_overlaid_with_rpm_files(self):
        self.prefix.mkdir()
        (self.prefix / 'keep').write_text('source installation')
        result = self.run_install()
        self.assertNotEqual(0, result.returncode)
        self.assertFalse(self.trace.exists())
        self.assertEqual('source installation', (self.prefix / 'keep').read_text())

    def test_foreign_link_and_other_database_major_are_rejected_before_install(self):
        self.prefix.symlink_to(self.root / 'foreign')
        self.assertNotEqual(0, self.run_install().returncode)
        self.assertFalse(self.trace.exists())
        self.prefix.unlink()
        (self.data / 'PG_VERSION').write_text('17')
        self.assertNotEqual(0, self.run_install().returncode)
        self.assertFalse(self.trace.exists())
        self.assertEqual('17', (self.data / 'PG_VERSION').read_text())

    def test_complete_rpm_install_is_reused_without_refreshing_or_upgrading_packages(self):
        self.assertEqual(0, self.run_install().returncode)
        self.trace.unlink()
        result = self.run_install(INSTALLED='postgresql18 postgresql18-server pgvector_18')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.trace.exists())

    def test_only_missing_rpm_packages_are_requested(self):
        result = self.run_install(INSTALLED='postgresql18 postgresql18-server')
        self.assertEqual(0, result.returncode, result.stderr)
        command = next(line for line in self.trace.read_text().splitlines() if line.startswith('dnf '))
        self.assertTrue(command.endswith(' pgvector_18'))
        self.assertNotIn(' postgresql18', command)

    def test_ubuntu_installs_signed_packages_without_creating_or_starting_default_cluster(self):
        result = self.run_install('apt', ID='ubuntu')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.policy.exists())
        self.assertEqual('# original defaults\ncreate_main_cluster = true\n', self.create.read_text())
        self.assertEqual([], list(self.config.iterdir()))
        repo = (self.root / 'repos/monoflow-pgdg.sources').read_text()
        self.assertIn('Suites: noble-pgdg', repo)
        self.assertIn('Signed-By:', repo)
        self.assertEqual(self.vendor, self.prefix.resolve())

    def test_ubuntu_failure_restores_original_policy_permissions_and_cluster_settings(self):
        self.policy.write_text('#!/bin/sh\nexit 100\n')
        self.policy.chmod(0o750)
        original = '# operator settings\ncreate_main_cluster = true\n'
        self.create.write_text(original)
        result = self.run_install('apt', ID='ubuntu', FAIL_INSTALL='1')
        self.assertEqual(42, result.returncode, result.stderr)
        self.assertEqual('#!/bin/sh\nexit 100\n', self.policy.read_text())
        self.assertEqual(0o750, self.policy.stat().st_mode & 0o777)
        self.assertEqual(original, self.create.read_text())
        self.assertFalse(self.prefix.exists())
        self.assertEqual([], list(self.config.iterdir()))

    def test_complete_deb_install_is_reused_without_package_or_policy_changes(self):
        self.assertEqual(0, self.run_install('apt', ID='ubuntu').returncode)
        self.trace.unlink()
        result = self.run_install('apt', ID='ubuntu', INSTALLED='postgresql-18 postgresql-client-18 postgresql-18-pgvector')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse(self.trace.exists())
        self.assertFalse(self.policy.exists())

    def test_ubuntu_reuses_existing_source_without_creating_conflicting_signed_by_entry(self):
        result = self.run_install('apt', ID='ubuntu', APT_SOURCE_READY='1')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertFalse((self.root / 'repos').exists())
        self.assertNotIn('download ', self.trace.read_text())
        self.assertTrue(self.prefix.is_symlink())

    def test_selinux_is_untouched_when_disabled_or_on_ubuntu(self):
        for manager, mode in [('dnf', 'Disabled'), ('apt', 'Enforcing')]:
            with self.subTest(manager=manager):
                result = self.run_install(manager, action='configure_postgres_selinux', SELINUX=mode)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertFalse(self.trace.exists())

    def test_selinux_labels_private_paths_and_reuses_existing_postgres_port(self):
        for ports in ['postgresql_port_t tcp 5432, 9898', 'postgresql_port_t tcp 5400-5499']:
            with self.subTest(ports=ports):
                result = self.run_install(action='configure_postgres_selinux', SELINUX='Enforcing',
                                          PORT_RULES=ports, FCONTEXT_EXISTS='1')
                self.assertEqual(0, result.returncode, result.stderr)
                trace = self.trace.read_text()
                self.assertIn(f'fcontext -m -t postgresql_db_t {self.data}(/.*)?', trace)
                self.assertIn(f'fcontext -m -t postgresql_var_run_t {self.root}/pg-run(/.*)?', trace)
                self.assertIn(f'restorecon -R {self.data} {self.root}/pg-run', trace)
                self.assertNotIn('semanage port -a', trace)
                self.trace.unlink()

    def test_selinux_adds_custom_port_without_changing_other_service_labels(self):
        result = self.run_install(action='configure_postgres_selinux', SELINUX='Permissive', PG_PORT='5433')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn('port -a -t postgresql_port_t -p tcp 5433', self.trace.read_text())
        self.assertNotIn('port -m', self.trace.read_text())

    def test_selinux_port_conflict_stops_without_overwriting_existing_label(self):
        result = self.run_install(action='configure_postgres_selinux', SELINUX='Enforcing',
                                  PG_PORT='5433', PORT_ADD_FAIL='1')
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn('port -m', self.trace.read_text())


if __name__ == '__main__':
    unittest.main()
