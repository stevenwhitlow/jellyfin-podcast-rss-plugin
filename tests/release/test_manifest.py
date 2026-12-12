import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from zipfile import BadZipFile, ZipFile

SCRIPT = Path(__file__).resolve().parents[2] / 'scripts' / 'update-manifest.py'
spec = importlib.util.spec_from_file_location('manifest', SCRIPT)
manifest = importlib.util.module_from_spec(spec)
spec.loader.exec_module(manifest)
REPO = 'example/podcasts'
VERSION = '1.0.1.0'
PUBLISHED = '2026-12-12T02:01:14Z'


def package(version=VERSION, *, include_dll=True, extra=False, **changes):
    metadata = dict(guid=manifest.GUID, name='Podcast RSS', overview='RSS feeds', description='Music albums',
                    category='General', version=version, targetAbi='12.0.0.0', assemblies=[manifest.DLL])
    metadata.update(changes)
    data = io.BytesIO()
    with ZipFile(data, 'w') as archive:
        if include_dll:
            archive.writestr(manifest.DLL, b'plugin bytes')
        archive.writestr('meta.json', json.dumps(metadata))
        if extra:
            archive.writestr('unwanted', b'extra')
    return data.getvalue()


class ManifestTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.path = Path(directory.name) / 'manifest.json'
        self.data = package()

    def publish(self, version=VERSION, *, data=None, asset_changes=None, **changes):
        tag = 'v' + version
        data = self.data if data is None else data
        url = f'https://github.com/{REPO}/releases/download/{tag}/PodcastRSS.zip'
        asset = dict(name='PodcastRSS.zip', browser_download_url=url,
                     digest='sha256:' + hashlib.sha256(data).hexdigest())
        asset.update(asset_changes or {})
        release = dict(tag_name=tag, draft=False, prerelease=False, published_at=PUBLISHED,
                       body='Release notes', name='Release title', assets=[asset])
        release.update(changes)
        responses = {f'https://api.github.com/repos/{REPO}/releases/tags/{tag}': json.dumps(release), url: data}
        return manifest.update(self.path, REPO, tag, responses.__getitem__)

    def test_first_public_version_and_idempotent_rerun(self):
        self.publish()
        plugin, = json.loads(self.path.read_bytes())
        self.assertEqual(plugin['owner'], 'example')
        self.assertEqual(plugin['versions'], [{
            'version': VERSION, 'changelog': 'Release notes', 'targetAbi': '12.0.0.0',
            'sourceUrl': 'https://github.com/example/podcasts/releases/download/v1.0.1.0/PodcastRSS.zip',
            'timestamp': PUBLISHED, 'checksum': hashlib.md5(self.data, usedforsecurity=False).hexdigest()
        }])
        before = self.path.stat()
        self.publish()
        self.assertEqual((before.st_ino, before.st_mtime_ns), (self.path.stat().st_ino, self.path.stat().st_mtime_ns))

    def test_numeric_order_preserves_history_and_unknown_fields(self):
        self.publish()
        plugin, = json.loads(self.path.read_bytes())
        plugin['extra'] = 5
        plugin['versions'][0]['old'] = True
        self.path.write_text(json.dumps([plugin]))
        self.publish('1.0.2.0', data=package('1.0.2.0'), body=None)
        self.publish('1.0.10.0', data=package('1.0.10.0'), name='', body=' ')
        result, = json.loads(self.path.read_bytes())
        self.assertEqual(result['extra'], 5)
        entries = result['versions']
        self.assertEqual([v['version'] for v in entries], ['1.0.10.0', '1.0.2.0', VERSION])
        self.assertEqual([v['changelog'] for v in entries[:2]], ['v1.0.10.0', 'Release title'])
        self.assertEqual(entries[2], plugin['versions'][0])

    def test_invalid_release_or_package_leaves_existing_bytes_untouched(self):
        self.publish('1.0.0.0', data=package('1.0.0.0'))
        original = self.path.read_bytes()
        for case in [dict(draft=True), dict(prerelease=True), dict(tag_name='v1.0.0.0'),
                     dict(published_at=None), dict(assets=[]), dict(assets=[{}, {}]),
                     dict(asset_changes={'browser_download_url': 'https://example.net/other.zip'}),
                     dict(asset_changes={'digest': 'sha256:bad'}), dict(data=b'bad ZIP'),
                     dict(data=package(guid='wrong')), dict(data=package('1.0.2.0')),
                     dict(data=package(targetAbi='12')), dict(data=package(include_dll=False)),
                     dict(data=package(extra=True)), dict(data=self.data.replace(b'plugin bytes', b'broken bytes')),
                     dict(data=package(overview=''))]:
            with self.subTest(fields=list(case), digest=hashlib.sha256(case.get('data', b'')).hexdigest()[:8]):
                with self.assertRaises((ValueError, BadZipFile)):
                    self.publish(**case)
                self.assertEqual(self.path.read_bytes(), original)

        self.publish()
        original = self.path.read_bytes()
        with self.assertRaisesRegex(ValueError, 'Conflicting release'):
            self.publish(data=package(description='different bytes for same version'))
        self.assertEqual(self.path.read_bytes(), original)

    def test_corrupt_or_duplicate_history_is_never_reset(self):
        self.publish()
        plugin, = json.loads(self.path.read_bytes())
        duplicate = dict(plugin, versions=plugin['versions'] * 2)
        for bad in ['{', 'null', '[]', json.dumps([duplicate]), json.dumps([dict(plugin, guid='other')])]:
            self.path.write_text(bad)
            with self.assertRaises(ValueError):
                self.publish()
            self.assertEqual(self.path.read_text(), bad)

    def test_download_error_leaves_no_catalog(self):
        def unavailable(url):
            raise OSError('download failed')

        with self.assertRaises(OSError):
            manifest.update(self.path, REPO, 'v' + VERSION, unavailable)
        self.assertFalse(self.path.exists())

    def test_checkout_rejects_untracked_and_staged_catalog(self):
        root = self.path.parent
        subprocess.run(['git', 'init', '-q', '-b', 'main'], cwd=root, check=True)
        manifest.check_checkout(root)
        self.path.write_text('draft')
        with self.assertRaisesRegex(ValueError, 'untracked or modified'):
            manifest.check_checkout(root)
        subprocess.run(['git', 'update-index', '--add', 'manifest.json'], cwd=root, check=True)
        with self.assertRaisesRegex(ValueError, 'untracked or modified'):
            manifest.check_checkout(root)
        self.assertEqual(self.path.read_text(), 'draft')
