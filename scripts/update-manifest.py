#!/usr/bin/env python3
"""Update the local Jellyfin catalog from a public GitHub release. Never publish it."""
import argparse
import hashlib
import io
import json
import os
from datetime import datetime, timedelta
from pathlib import Path
import re
import subprocess
import tempfile
import urllib.request
from zipfile import BadZipFile, ZipFile

GUID = '8c56bacb-8850-4fd6-a953-2f46062b639e'
DLL = 'Jellyfin.Plugin.PodcastRSS.dll'
ASSET = 'PodcastRSS.zip'
FIELDS = ('name', 'description', 'overview', 'category')
VERSION = re.compile(r'[0-9]+(?:\.[0-9]+){3}')


def version_key(value):
    if not isinstance(value, str) or not VERSION.fullmatch(value):
        raise ValueError(f'Expected a four-part numeric version, got {value!r}')
    return tuple(map(int, value.split('.')))


def check_timestamp(value):
    if not isinstance(value, str) or datetime.fromisoformat(value.replace('Z', '+00:00')).utcoffset() != timedelta(0):
        raise ValueError('Expected a UTC publication timestamp')


def check_metadata(data):
    if not isinstance(data, dict) or data.get('guid') != GUID:
        raise ValueError('Wrong plugin GUID')
    for key in FIELDS:
        if not isinstance(data.get(key), str) or not data[key].strip():
            raise ValueError(f'Missing plugin {key}')


def asset_url(repo, version):
    return f'https://github.com/{repo}/releases/download/v{version}/{ASSET}'


def release_asset(release, repo, tag):
    if (not isinstance(release, dict) or release.get('tag_name') != tag
            or release.get('draft') is not False or release.get('prerelease') is not False):
        raise ValueError(f'Expected published stable release {tag}')
    check_timestamp(release.get('published_at'))
    assets = release.get('assets')
    if not isinstance(assets, list) or len(assets) != 1 or not isinstance(assets[0], dict):
        raise ValueError(f'Expected a single {ASSET} asset')
    asset = assets[0]
    if asset.get('name') != ASSET or asset.get('browser_download_url') != asset_url(repo, tag[1:]):
        raise ValueError('Unexpected release asset or download URL')
    return asset


def package_metadata(data, version, digest):
    if digest is not None and digest != 'sha256:' + hashlib.sha256(data).hexdigest():
        raise ValueError('GitHub asset digest mismatch')
    with ZipFile(io.BytesIO(data)) as archive:
        if sorted(archive.namelist()) != [DLL, 'meta.json'] or archive.testzip():
            raise ValueError('Invalid plugin ZIP contents or CRC')
        metadata = json.loads(archive.read('meta.json'))
    check_metadata(metadata)
    if metadata.get('version') != version or metadata.get('assemblies') != [DLL]:
        raise ValueError('Packaged version or assemblies do not match the release')
    version_key(metadata.get('targetAbi'))
    return metadata


def merge_catalog(catalog, repo, metadata, entry):
    plugin = {'guid': GUID, 'owner': repo.split('/')[0], **{key: metadata[key] for key in FIELDS}}
    if catalog is None:
        return [{**plugin, 'versions': [entry]}]
    if not isinstance(catalog, list) or len(catalog) != 1:
        raise ValueError('Expected a single plugin in manifest.json')
    existing = catalog[0]
    check_metadata(existing)
    versions = existing.get('versions')
    if existing.get('owner') != plugin['owner'] or not isinstance(versions, list) or not versions:
        raise ValueError('Unexpected catalog owner or missing versions')
    by_version = {}
    for item in versions:
        if not isinstance(item, dict):
            raise ValueError('Invalid catalog entry')
        key = version_key(item.get('version'))
        version_key(item.get('targetAbi'))
        check_timestamp(item.get('timestamp'))
        if (key in by_version or item.get('sourceUrl') != asset_url(repo, item['version'])
                or not isinstance(item.get('changelog'), str) or not isinstance(item.get('checksum'), str)
                or not re.fullmatch('[a-f0-9]{32}', item['checksum'])):
            raise ValueError(f'Invalid or duplicate catalog entry: {item["version"]}')
        by_version[key] = item
    key = version_key(entry['version'])
    if key in by_version:
        if any(by_version[key].get(k) != v for k, v in entry.items()):
            raise ValueError(f'Conflicting release for {entry["version"]}; existing entry not replaced')
        return catalog
    by_version[key] = entry
    ordered = [by_version[k] for k in sorted(by_version, reverse=True)]
    return [{**existing, **plugin, 'versions': ordered}]


class HttpsRedirects(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        if not newurl.startswith('https://'):
            raise ValueError('Refusing non-HTTPS redirect')
        return super().redirect_request(req, fp, code, msg, headers, newurl)


def download(url):
    # Public downloads only; never forward GitHub CLI credentials to a CDN.
    with urllib.request.build_opener(HttpsRedirects).open(url, timeout=30) as response:
        return response.read()


def update(path, repo, tag, fetch=download):
    if not tag.startswith('v') or not re.fullmatch(r'[\w.-]+/[\w.-]+', repo, re.ASCII):
        raise ValueError('Invalid tag or GitHub repository')
    version = tag[1:]
    version_key(version)
    original = path.read_bytes() if path.exists() else None
    catalog = json.loads(original) if original is not None else None
    if original is not None and catalog is None:
        raise ValueError('Invalid null catalog')
    release = json.loads(fetch(f'https://api.github.com/repos/{repo}/releases/tags/{tag}'))
    asset = release_asset(release, repo, tag)
    data = fetch(asset['browser_download_url'])
    metadata = package_metadata(data, version, asset.get('digest'))
    notes = next(text.strip() for text in (release.get('body'), release.get('name'), tag)
                 if isinstance(text, str) and text.strip())
    entry = {'version': version, 'changelog': notes, 'targetAbi': metadata['targetAbi'],
             'sourceUrl': asset['browser_download_url'], 'checksum': hashlib.md5(data, usedforsecurity=False).hexdigest(),
             'timestamp': release['published_at']}
    updated = merge_catalog(catalog, repo, metadata, entry)
    if updated is not catalog:
        stream = tempfile.NamedTemporaryFile(mode='w', encoding='utf-8', dir=path.parent, delete=False)
        temp = Path(stream.name)
        try:
            with stream:
                json.dump(updated, stream, ensure_ascii=False, indent=2)
                stream.write('\n')
            if (path.read_bytes() if path.exists() else None) != original:
                raise ValueError('Catalog changed during download; retry after review')
            os.replace(temp, path)
        finally:
            temp.unlink(missing_ok=True)
    return entry


def check_checkout(root):
    def git(*args):
        return subprocess.check_output(['git', '--no-optional-locks', *args], cwd=root, text=True).strip()

    if git('branch', '--show-current') != 'main':
        raise ValueError('Run on main')
    if git('rev-parse', '--show-prefix'):
        raise ValueError('Run from the repository root')
    if git('status', '--porcelain', '--ignored', '--untracked-files=all', '--', 'manifest.json'):
        raise ValueError('manifest.json is untracked or modified; move the draft aside or review local changes first')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('tag', help='published release, e.g. v1.0.1.0')
    args = parser.parse_args()
    try:
        check_checkout(Path.cwd())
        repo = subprocess.check_output(['gh', 'repo', 'view', '--json', 'nameWithOwner', '--jq', '.nameWithOwner'],
                                       text=True).strip()
        entry = update(Path('manifest.json'), repo, args.tag)
    except (ValueError, OSError, BadZipFile, subprocess.CalledProcessError) as error:
        parser.error(str(error))
    print(f"{entry['version']}  {entry['sourceUrl']}  MD5: {entry['checksum']}")


if __name__ == '__main__':
    main()
