"""Exercise certificate-only setup with real files and isolated command substitutes."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

SCRIPTS = Path(__file__).resolve().parents[1]


class AcmeSetupTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.openssl = shutil.which('openssl')
        if not cls.openssl:
            raise unittest.SkipTest('openssl is unavailable')
        cls.certs = tempfile.TemporaryDirectory()
        cls.addClassCleanup(cls.certs.cleanup)
        cls.cert_dir = Path(cls.certs.name)
        config = cls.cert_dir / 'openssl.cnf'
        config.write_text('[req]\ndistinguished_name=dn\nx509_extensions=ext\nprompt=no\n'
                          '[dn]\nCN=erp.example.test\n[ext]\nsubjectAltName=DNS:erp.example.test\n')
        for name in ('old', 'new'):
            subprocess.run([cls.openssl, 'req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1',
                            '-config', str(config), '-out', str(cls.cert_dir / (name + '.pem')),
                            '-keyout', str(cls.cert_dir / (name + '.key'))], check=True, capture_output=True)

    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.config = self.base / 'etc/monoflow'
        self.le = self.base / 'etc/letsencrypt'
        self.bin = self.base / 'bin'
        self.trace = self.base / 'trace'
        self.cert = self.config / 'tls/fullchain.pem'
        self.key = self.config / 'tls/private.key'
        self.cert.parent.mkdir(parents=True)
        self.bin.mkdir()
        (self.base / 'systemd').mkdir()
        (self.base / 'os-release').write_text('ID=alinux\nVERSION_ID=3\n')
        self.original_cert = (self.cert_dir / 'old.pem').read_bytes()
        self.original_key = (self.cert_dir / 'old.key').read_bytes()
        self.cert.write_bytes(self.original_cert)
        self.key.write_bytes(self.original_key)
        self.key.chmod(0o600)
        (self.config / 'server-name').write_text('erp.example.test\n')
        (self.config / 'tls-mode').write_text('self-signed\n')
        (self.config / 'tls-paths').write_text(f'{self.cert}\n{self.key}\n')
        self.nginx_conf = self.base / 'nginx.conf'
        self.nginx_conf.write_text(f'server {{\n ssl_certificate {self.cert};\n ssl_certificate_key {self.key};\n}}\n')
        self.source = (SCRIPTS / 'deploy-linux.sh').read_text()
        for old, new in [('/etc/letsencrypt', self.le), ('/etc/monoflow', self.config),
                         ('/var/lib/monoflow-recovery', self.base / 'maintenance'),
                         ('/var/www/monoflow-maintenance', self.base / 'www'),
                         ('/var/lib/monoflow', self.base / 'data'), ('/opt/monoflow', self.base / 'opt'),
                         ('/run/systemd/system', self.base / 'systemd'), ('/etc/os-release', self.base / 'os-release')]:
            self.source = self.source.replace(old, str(new))
        self.source = self.source.replace('[[ $EUID -eq 0 ]]', '[[ 1 = 1 ]]')
        # Exercise the unchanged certificate workflow with an isolated installation layout.
        begin = self.source.index('source "$(dirname "${BASH_SOURCE[0]}")/install-layout.sh"')
        end = self.source.index('RUNTIME="$ROOT/dotnet8/dotnet"', begin)
        self.source = self.source[:begin] + f'ROOT="{self.base}/opt"\nCONFIG="{self.config}"\nDATA="{self.base}/data"\nRECOVERY="{self.base}/maintenance"\n' + self.source[end:]

        self.script = self.base / 'deploy-linux.sh'
        self.script.write_text(self.source)
        shim = '''import json, os, pathlib, shutil, ssl, subprocess, sys
name=pathlib.Path(sys.argv[0]).name
args=sys.argv[1:]
base=pathlib.Path(os.environ['TEST_HOST'])
cert=base/'etc/monoflow/tls/fullchain.pem'
with (base/'trace').open('a') as log: log.write(json.dumps([name]+args)+'\\n')
def fail(phase):
    if os.environ.get('TEST_FAIL') == phase: sys.exit(1)
if name == 'uname': print('x86_64' if '-m' in args else 'Linux')
elif name == 'flock': pass
elif name == 'systemctl':
    timer=os.environ.get('TEST_TIMER','certbot-renew.timer')
    if args[0] == 'list-unit-files':
        if args[-1] == timer: print(timer+' disabled')
    elif args[0] in ('is-active','is-enabled'):
        if args[-1] != 'nginx' and (args[-1] != timer or os.environ.get('TEST_FAIL') == 'timer'): sys.exit(1)
    elif args[0] == 'enable': fail('enable')
    elif args[0] == 'reload' and cert.is_symlink(): fail('reload')
elif name == 'nginx':
    if '-T' in args: print((base/'nginx.conf').read_text())
    if cert.is_symlink(): fail('nginx')
elif name == 'certbot':
    if args[0] == 'plugins': print('* nginx')
    elif args[0] == 'certonly':
        fail('issue')
        lineage=base/'etc/letsencrypt/live/erp.example.test'
        lineage.mkdir(parents=True,exist_ok=True)
        source=pathlib.Path(os.environ['TEST_CERTS'])
        shutil.copyfile(source/'new.pem',lineage/'fullchain.pem')
        shutil.copyfile(source/('old.key' if os.environ.get('TEST_FAIL') == 'key' else 'new.key'),lineage/'privkey.pem')
    elif args[0] == 'renew': fail('dry-run')
elif name == 'sleep': pass
elif name == 'curl':
    assert args[0] == '--disable'
    assert args[args.index('--noproxy')+1] == '*'
    assert args[args.index('--resolve')+1] == 'erp.example.test:443:127.0.0.1'
    assert args[-1] == 'https://erp.example.test/'
    assert '--cacert' not in args and '-k' not in args and '--insecure' not in args
    count_file=base/'curl-count'
    count=int(count_file.read_text())+1 if count_file.exists() else 1
    count_file.write_text(str(count))
    if count <= int(os.environ.get('TEST_TLS_FAILURES','0')): sys.exit(60)
    assert cert.is_symlink()
    fail('trust')
elif name == 'openssl':
    if '-checkhost' in args:
        info=ssl._ssl._test_decode_cert(args[args.index('-in')+1])
        expected=args[args.index('-checkhost')+1]
        if ('DNS',expected) not in info['subjectAltName']: sys.exit(1)
    else: os.execv(os.environ['TEST_OPENSSL'],['openssl']+args)
elif name == 'install':
    filtered=[]; i=0
    while i<len(args):
        if args[i] in ('-o','-g'): i+=2
        else: filtered.append(args[i]); i+=1
    os.execv('/usr/bin/install',['install']+filtered)
elif name == 'mv':
    assert args[0] == '-Tf'
    os.replace(args[-2],args[-1])
elif name == 'cp':
    if '--remove-destination' in args:
        dest=pathlib.Path(args[-1]); dest.unlink(missing_ok=True)
        args.remove('--remove-destination')
    os.execv('/bin/cp',['cp']+args)
else: raise AssertionError(name)
'''
        for command in ('uname', 'flock', 'systemctl', 'nginx', 'certbot', 'curl', 'openssl', 'install', 'mv', 'cp', 'sleep'):
            path = self.bin / command
            path.write_text(f'#!{sys.executable}\n' + shim)
            path.chmod(0o755)
        self.env = dict(os.environ, PATH=str(self.bin) + os.pathsep + os.environ['PATH'],
                        TEST_HOST=str(self.base), TEST_CERTS=str(self.cert_dir), TEST_OPENSSL=self.openssl)
        self.env.pop('MONOFLOW_TLS_CERT', None)
        self.env.pop('MONOFLOW_TLS_KEY', None)

    def run_setup(self, **extra):
        return subprocess.run(['bash', str(self.script), '--tls-only', '--tls', 'acme',
                               '--tls-email', 'ops@example.test'], env=dict(self.env, **extra),
                              text=True, capture_output=True)

    def commands(self):
        return [json.loads(line) for line in self.trace.read_text().splitlines()] if self.trace.exists() else []

    def assert_original(self):
        self.assertFalse(self.cert.is_symlink())
        self.assertEqual(self.original_cert, self.cert.read_bytes())
        self.assertEqual(self.original_key, self.key.read_bytes())
        self.assertEqual('self-signed\n', (self.config / 'tls-mode').read_text())
        self.assertEqual([], list(self.config.glob('tls-switch.*')))

    def test_certificate_only_switches_without_release_or_database_and_reuses_on_repeat(self):
        before = self.nginx_conf.read_bytes()
        result = self.run_setup()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.cert.is_symlink())
        self.assertTrue(self.key.is_symlink())
        self.assertEqual((self.cert_dir / 'new.pem').read_bytes(), self.cert.read_bytes())
        self.assertEqual('acme\n', (self.config / 'tls-mode').read_text())
        self.assertEqual(before, self.nginx_conf.read_bytes())
        self.assertIn(['systemctl', 'enable', '--now', 'certbot-renew.timer'], self.commands())
        self.assertIn(['certbot', 'renew', '--cert-name', 'erp.example.test', '--dry-run', '--non-interactive'], self.commands())
        self.assertFalse((self.base / 'opt').exists())
        self.assertFalse((self.base / 'data').exists())
        self.assertFalse(any(row[0] == 'systemctl' and row[1] in ('stop', 'restart') for row in self.commands()))
        result = self.run_setup()
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertEqual(before, self.nginx_conf.read_bytes())
        self.assertEqual([], list(self.config.glob('tls-switch.*')))
        issue = next(row for row in self.commands() if row[:2] == ['certbot', 'certonly'])
        self.assertIn('--keep-until-expiring', issue)
        self.assertNotIn('--force-renewal', issue)

    def test_ubuntu_timer_is_supported(self):
        result = self.run_setup(TEST_TIMER='certbot.timer')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(['systemctl', 'enable', '--now', 'certbot.timer'], self.commands())

    def test_status_recognises_epel_timer_and_reports_inactive_timer(self):
        (self.config / 'tls-mode').write_text('acme\n')
        source = (SCRIPTS / 'manage-linux.sh').read_text()
        block = source[source.index('certbot_cron_installed() {'):source.index('\nsummary() {')]
        block = f'CONFIG="{self.config}"\n' + block.replace('/etc/monoflow', str(self.config))
        for phase, expected in [('', 'certbot-renew.timer（已启用、运行中）'), ('timer', '续期通道：未运行')]:
            with self.subTest(phase=phase):
                result = subprocess.run(['bash', '-euo', 'pipefail', '-c', block + '\ncertificate\n'],
                                        env=dict(self.env, TEST_FAIL=phase), text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertIn(expected, result.stdout)
        self.assertFalse(any(row[0] == 'systemctl' and row[1] in ('enable', 'reload', 'start') for row in self.commands()))

    def test_cron_file_skipped_on_systemd_is_not_treated_as_renewal(self):
        cron = self.base / 'certbot-cron'
        helper = next(line for line in self.source.splitlines() if line.startswith('certbot_cron_installed() {'))
        helper = helper.replace('/etc/cron.d/certbot', str(cron))
        for content, active, success in [('* * * * * root test ! -d ' + str(self.base / 'systemd') + ' && certbot renew', True, False),
                                         ('* * * * * root certbot renew', False, False),
                                         ('* * * * * root certbot renew', True, True)]:
            with self.subTest(content=content, active=active):
                cron.write_text(content)
                result = subprocess.run(['bash', '-euo', 'pipefail', '-c',
                                         'systemctl() { return ' + ('0' if active else '1') + '; }\n' + helper + '\ncertbot_cron_installed\n'],
                                        env=self.env, capture_output=True)
                self.assertEqual(success, result.returncode == 0)

    def test_failed_request_key_check_or_renewal_keeps_original_pair(self):
        for phase in ('issue', 'key', 'dry-run', 'enable', 'timer'):
            with self.subTest(phase=phase):
                result = self.run_setup(TEST_FAIL=phase)
                self.assertNotEqual(0, result.returncode)
                self.assert_original()

    def test_missing_timer_fails_instead_of_claiming_automatic_renewal(self):
        result = self.run_setup(TEST_TIMER='missing.timer')
        self.assertNotEqual(0, result.returncode)
        self.assertIn('没有可运行', result.stderr)
        self.assert_original()

    def test_failed_nginx_reload_or_public_trust_restores_pair(self):
        for phase in ('nginx', 'reload', 'trust'):
            with self.subTest(phase=phase):
                result = self.run_setup(TEST_FAIL=phase)
                self.assertNotEqual(0, result.returncode)
                self.assertIn('已恢复原证书', result.stderr)
                self.assert_original()

    def test_delayed_reload_retries_without_rolling_back_or_reissuing_certificate(self):
        result = self.run_setup(TEST_TLS_FAILURES='2', HTTPS_PROXY='http://proxy.invalid:3128')
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertTrue(self.cert.is_symlink())
        self.assertEqual('acme\n', (self.config / 'tls-mode').read_text())
        self.assertEqual(3, sum(row[0] == 'curl' for row in self.commands()))
        self.assertEqual(1, sum(row[:2] == ['certbot', 'certonly'] for row in self.commands()))
        self.assertEqual(1, sum(row == ['systemctl', 'reload', 'nginx'] for row in self.commands()))
        self.assertNotIn('已恢复原证书', result.stderr)

    def test_persistent_certificate_failure_is_bounded_and_rolls_back(self):
        result = self.run_setup(TEST_FAIL='trust')
        self.assertNotEqual(0, result.returncode)
        self.assertEqual(10, sum(row[0] == 'curl' for row in self.commands()))
        self.assertIn('本机 HTTPS 校验连续失败', result.stderr)
        self.assertIn('已恢复原证书', result.stderr)
        self.assert_original()

    def test_external_certificate_or_drifted_nginx_is_not_overwritten(self):
        record = self.config / 'tls-paths'
        original = record.read_text()
        record.write_text('/external/fullchain.pem\n/external/private.key\n')
        result = self.run_setup()
        self.assertNotEqual(0, result.returncode)
        self.assert_original()
        record.write_text(original)
        self.nginx_conf.write_text('server {}')
        result = self.run_setup()
        self.assertNotEqual(0, result.returncode)
        self.assert_original()
        self.assertFalse(any(row[0] == 'certbot' for row in self.commands()))

    def test_maintenance_and_invalid_domain_fail_before_issuance(self):
        maintenance = self.base / 'maintenance'
        maintenance.mkdir()
        marker = maintenance / 'maintenance.json'
        marker.write_text('{}')
        result = self.run_setup()
        self.assertNotEqual(0, result.returncode)
        marker.unlink()
        (self.config / 'server-name').write_text('127.0.0.1\n')
        result = self.run_setup()
        self.assertNotEqual(0, result.returncode)
        self.assert_original()
        self.assertFalse(any(row[0] == 'certbot' for row in self.commands()))

    def test_existing_deployment_changes_tls_only_when_explicitly_requested(self):
        start = self.source.index('if [[ "$KEEP_NGINX" = 1 ]]; then\n')
        block = self.source[start:self.source.index('\nelse\nTLS_DIR=', start)] + '\nfi\n'
        for mode, expected in [('', False), ('acme', True)]:
            with self.subTest(mode=mode):
                prelude = 'log() { :; }\nconfigure_existing_acme() { printf "configure\\n"; }\n'
                result = subprocess.run(['bash', '-euo', 'pipefail', '-c', prelude + block],
                                        env=dict(self.env, KEEP_NGINX='1', TLS_MODE=mode, CONFIG=str(self.config)),
                                        text=True, capture_output=True)
                self.assertEqual(0, result.returncode, result.stderr)
                self.assertEqual(expected, 'configure' in result.stdout)

    def test_reload_hook_checks_nginx_first(self):
        result = self.run_setup()
        self.assertEqual(0, result.returncode, result.stderr)
        hook = self.le / 'renewal-hooks/deploy/monoflow-nginx-reload.sh'
        self.trace.unlink()
        result = subprocess.run(['sh', str(hook)], env=dict(self.env, TEST_FAIL='nginx'), capture_output=True)
        self.assertNotEqual(0, result.returncode)
        self.assertNotIn(['systemctl', 'reload', 'nginx'], self.commands())
        self.trace.unlink()
        result = subprocess.run(['sh', str(hook)], env=self.env, capture_output=True)
        self.assertEqual(0, result.returncode, result.stderr)
        self.assertIn(['systemctl', 'reload', 'nginx'], self.commands())

    def test_certificate_only_rejects_incompatible_arguments(self):
        for args in [('--tls-only',), ('--tls-only', '--tls', 'acme', '--check'),
                     ('--tls-only', '--tls', 'acme', '--verify-package')]:
            result = subprocess.run(['bash', str(self.script), *args], env=self.env, capture_output=True)
            self.assertNotEqual(0, result.returncode)
            self.assertEqual([], self.commands())


if __name__ == '__main__':
    unittest.main(verbosity=2)
