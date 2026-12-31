"""Keep development and deployment locks aligned when adding package references."""
import json
from pathlib import Path
import unittest
import xml.etree.ElementTree as ET


ROOT = Path(__file__).resolve().parents[2]


class PackageLockTests(unittest.TestCase):
    def test_direct_dependencies_match_both_framework_locks(self):
        projects = sorted((ROOT / 'src').glob('*/*.csproj')) + sorted((ROOT / 'tests').glob('*/*.csproj'))
        for project in projects:
            references = ET.parse(project).findall('.//PackageReference')
            for framework, name in [('net10.0', 'packages.lock.json'), ('net8.0', 'packages.net8.0.lock.json')]:
                dependencies = json.loads(project.with_name(name).read_text())['dependencies'][framework]
                for reference in references:
                    package, version = reference.attrib['Include'], reference.attrib['Version']
                    with self.subTest(project=project.stem, framework=framework, package=package):
                        self.assertIn(package, dependencies)
                        self.assertEqual('Direct', dependencies[package]['type'])
                        self.assertEqual(f'[{version}, )', dependencies[package]['requested'])

    def test_deployment_locks_cover_both_supported_runtimes(self):
        # restore -r overrides RuntimeIdentifiers; a single-RID lock breaks normal publish.
        for lock in sorted(ROOT.glob('src/*/packages.net8.0.lock.json')) + sorted(ROOT.glob('tests/*/packages.net8.0.lock.json')):
            with self.subTest(lock=str(lock.relative_to(ROOT))):
                dependencies = json.loads(lock.read_text())['dependencies']
                self.assertIn('net8.0/linux-x64', dependencies)
                self.assertIn('net8.0/win-x64', dependencies)


if __name__ == '__main__':
    unittest.main()
