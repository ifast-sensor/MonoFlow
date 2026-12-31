"""Exercise publication and replacement using a fake compiler and real output files."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


SCRIPTS = Path(__file__).resolve().parents[1]


class PublishTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory(prefix='monoflow-publish-')
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve() / 'project with spaces'
        (self.root / 'src/MonoFlow.Web').mkdir(parents=True)
        (self.root / 'src/MonoFlow.Web/MonoFlow.Web.csproj').write_text('<Project/>')
        shutil.copy2(SCRIPTS.parent / 'Directory.Build.props', self.root / 'Directory.Build.props')
        (self.root / 'scripts').mkdir()
        for path in SCRIPTS.iterdir():
            if path.is_file():
                shutil.copy2(path, self.root / 'scripts' / path.name)
        dotnet = self.root / '.runtime/dotnet/dotnet'
        dotnet.parent.mkdir(parents=True)
        dotnet.write_text(f'#!{sys.executable}\n' + '''
import json, os, pathlib, sys
args = sys.argv[1:]
if args == ['--list-sdks']:
    print('10.0.401 [fixture]'); sys.exit(0)
assert args[0] == 'publish', args
with open(os.environ['PUBLISH_TRACE'], 'a') as trace: trace.write(json.dumps(args) + '\\n')
if os.environ.get('FAIL_PUBLISH') == '1': sys.exit(42)
out = pathlib.Path(args[args.index('--output') + 1])
out.mkdir(parents=True, exist_ok=True)
rid = args[args.index('--runtime') + 1]
(out / 'MonoFlow.Web.dll').write_text('application ' + rid)
(out / 'MonoFlow.Web.runtimeconfig.json').write_text('{"runtimeOptions":{"tfm":"net8.0"}}')
if os.environ.get('WRONG_RID') == '1': rid = 'invalid'
(out / 'MonoFlow.Web.deps.json').write_text(json.dumps({'runtimeTarget': {'name': '.NETCoreApp,Version=v8.0/' + rid}}))
for name in ('appsettings.Development.json', 'appsettings.Development.example.json', 'appsettings.Local.json', 'appsettings.Production.json'):
    (out / name).write_text('not for distribution')
(out / 'appsettings.json').write_text('{}')
(out / 'wwwroot').mkdir()
(out / 'wwwroot/site.css').write_text('body {}')
''')
        dotnet.chmod(0o755)
        self.output = self.root / 'artifacts/publish'
        self.trace = self.root / 'calls.jsonl'
        self.env = dict(os.environ, PUBLISH_TRACE=str(self.trace))

    def publish(self, *arguments, entry='publish.sh', ok=True):
        result = subprocess.run(['bash', str(self.root / 'scripts' / entry), *arguments,
                                 '--without-models', '--no-open', '--no-pause'],
                                cwd=self.temp.name, env=self.env, text=True, capture_output=True)
        if ok:
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        else:
            self.assertNotEqual(0, result.returncode)
        return result

    def verify_output(self, rid):
        package = self.output / rid
        self.assertEqual({'app', 'scripts', 'release.json', 'files.sha256'}, {p.name for p in package.iterdir()})
        metadata = json.loads((package / 'release.json').read_text())
        self.assertEqual(rid, metadata['runtime'])
        self.assertEqual('1.0', metadata['appVersion'])
        self.assertRegex(metadata['version'], r'^\d{14}$')
        self.assertFalse(metadata['selfContained'])
        for line in (package / 'files.sha256').read_text().splitlines():
            digest, path = line.split('  ', 1)
            self.assertEqual(digest, hashlib.sha256((package / path).read_bytes()).hexdigest(), path)
        self.assertEqual(['appsettings.json'], [p.name for p in (package / 'app').glob('appsettings*.json')])
        self.assertTrue((package / 'scripts/restore-windows.ps1').is_file())
        self.assertEqual(rid == 'linux-x64', (package / 'scripts/deploy-linux.sh').is_file())
        self.assertEqual(rid == 'win-x64', (package / 'scripts/run-windows.cmd').is_file())
        self.assertFalse(list(self.output.glob('.*')))
        self.assertFalse(list(self.output.glob('*.tar.gz')))
        self.assertFalse(list(self.output.glob('*.zip')))

    def test_default_publishes_both_platforms_with_locked_net8_dependencies(self):
        self.publish()
        self.assertEqual({'linux-x64', 'win-x64'}, {p.name for p in self.output.iterdir()})
        for rid in ('linux-x64', 'win-x64'):
            self.verify_output(rid)
        calls = [json.loads(line) for line in self.trace.read_text().splitlines()]
        self.assertEqual(2, len(calls))
        for args in calls:
            self.assertEqual('false', args[args.index('--self-contained') + 1])
            self.assertIn('-p:UseAppHost=false', args)
            self.assertIn('-p:RestoreLockedMode=true', args)
            self.assertIn('-p:MonoFlowTargetFramework=net8.0', args)

    def test_command_entries_forward_target_and_custom_output_from_other_directory(self):
        self.output = self.root / 'alternate output'
        for entry, rid in [('publish-linux-x64.command', 'linux-x64'), ('publish-windows-x64.command', 'win-x64')]:
            self.publish('--output', str(self.output), entry=entry)
            self.verify_output(rid)

    def test_republish_replaces_only_selected_platform_and_removes_stale_files(self):
        self.publish('all')
        stale = self.output / 'linux-x64/app/obsolete.dll'
        stale.write_text('old code')
        other = self.output / 'win-x64/app/retain.txt'
        other.write_text('other platform')
        self.publish('linux-x64')
        self.assertFalse(stale.exists())
        self.assertEqual('other platform', other.read_text())
        self.assertEqual({'linux-x64', 'win-x64'}, {p.name for p in self.output.iterdir()})
        self.verify_output('linux-x64')

    def test_failed_build_and_wrong_rid_preserve_previous_output_and_clean_temporary_files(self):
        self.publish('win-x64')
        previous = (self.output / 'win-x64/files.sha256').read_bytes()
        for variable in ('FAIL_PUBLISH', 'WRONG_RID'):
            with self.subTest(variable=variable):
                self.env[variable] = '1'
                self.publish('win-x64', ok=False)
                self.env.pop(variable)
                self.assertEqual(previous, (self.output / 'win-x64/files.sha256').read_bytes())
                self.verify_output('win-x64')

    def test_models_are_copied_then_removed_when_publishing_without_models(self):
        for relative in ('ppocrv5-mobile/det.onnx', 'ppocrv5-mobile/rec.onnx', 'ppocrv5-mobile/rec.yml', 'qwen3-embedding-0.6b-int8/model_int8.onnx'):
            path = self.root / '.runtime/models' / relative
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_text('model fixture')
        result = subprocess.run(['bash', str(self.root / 'scripts/publish.sh'), 'win-x64', '--no-open', '--no-pause'],
                                cwd=self.temp.name, env=self.env, text=True, capture_output=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        model = self.output / 'win-x64/app/models/ppocrv5-mobile/det.onnx'
        self.assertEqual('model fixture', model.read_text())
        self.publish('win-x64')
        self.assertFalse(model.exists())

    def test_symlink_and_unowned_output_are_not_deleted(self):
        outside = self.root / 'outside'
        outside.mkdir()
        sentinel = outside / 'keep.txt'
        sentinel.write_text('keep')
        self.output.mkdir(parents=True)
        target = self.output / 'linux-x64'
        target.symlink_to(outside, target_is_directory=True)
        self.publish('linux-x64', ok=False)
        self.assertEqual('keep', sentinel.read_text())
        target.unlink()
        target.mkdir()
        (target / 'keep.txt').write_text('unmanaged')
        self.publish('linux-x64', ok=False)
        self.assertEqual('unmanaged', (target / 'keep.txt').read_text())

    def test_existing_platform_lock_prevents_replacement_and_is_preserved(self):
        self.publish('linux-x64')
        lock = self.output / '.linux-x64.publish.lock'
        lock.mkdir()
        result = self.publish('linux-x64', ok=False)
        self.assertIn('锁目录', result.stderr)
        self.assertTrue(lock.is_dir())
        lock.rmdir()
        self.verify_output('linux-x64')

    def test_invalid_target_fails_before_creating_output(self):
        self.publish('invalid', ok=False)
        self.assertFalse(self.output.exists())


if __name__ == '__main__':
    unittest.main()
