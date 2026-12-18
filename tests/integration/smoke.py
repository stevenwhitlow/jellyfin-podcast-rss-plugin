#!/usr/bin/env python3
"""Exercise the release ZIP against a disposable Jellyfin installation."""
import argparse
import contextlib
import hashlib
import http.client
import json
from pathlib import Path
import shutil
import socket
import subprocess
import tempfile
import time
from urllib.parse import urlencode, urlsplit
import xml.etree.ElementTree as ET
import zipfile

PLUGIN = '8c56bacb-8850-4fd6-a953-2f46062b639e'
PASSWORD = 'disposable-test-account-only'
CLIENT = 'MediaBrowser Client="PodcastRSS Smoke", Device="Fixture", DeviceId="PodcastRSSSmoke", Version="1"'
UNSET = object()
ITUNES = '{http://www.itunes.com/dtds/podcast-1.0.dtd}'


def eventually(action, seconds=35):
    until = time.monotonic() + seconds
    while time.monotonic() < until:
        if result := action():
            return result
        time.sleep(0.25)
    raise AssertionError('Timed out waiting for Jellyfin')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('jellyfin', type=Path, help='path to the Jellyfin executable')
    parser.add_argument('--expect-version', help='require this exact server version')
    parser.add_argument('--ffmpeg', default=shutil.which('ffmpeg'), help='FFmpeg executable')
    parser.add_argument('--web', type=Path, help='matching jellyfin-web directory')
    parser.add_argument('--archive', type=Path, default=Path('dist/PodcastRSS.zip'))
    parser.add_argument('--caddy', type=Path, help='optionally smoke-test dedicated proxy route matching')
    parser.add_argument('--work', type=Path, help='empty working directory to preserve the server fixture and logs')
    options = parser.parse_args()
    if not options.ffmpeg:
        parser.error('FFmpeg is required')
    if options.work:
        options.work.mkdir(parents=True, exist_ok=True)
        if any(options.work.iterdir()):
            parser.error('--work must be empty')
    with tempfile.TemporaryDirectory(prefix='podcastrss-') as temporary:
        smoke(options, (options.work or Path(temporary)).resolve())


def smoke(options, root):
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        port = listener.getsockname()[1]
    base_path = '/jellyfin'
    origin = f'http://127.0.0.1:{port}{base_path}'
    config_route = f'/Plugins/{PLUGIN}/Configuration'
    rotate = '/PodcastRSS/Admin/Feeds/history/RotateToken'
    lookup = '/PodcastRSS/Admin/Albums'
    diagnostics = '/PodcastRSS/Admin/Diagnostics'
    data = root / 'data'
    config = root / 'config'
    config_file = data / 'plugins/configurations/Jellyfin.Plugin.PodcastRSS.xml'
    install = data / 'plugins/PodcastRSS'
    install.mkdir(parents=True)
    with zipfile.ZipFile(options.archive) as archive:
        assert set(archive.namelist()) == {'Jellyfin.Plugin.PodcastRSS.dll', 'meta.json'}
        archive.extractall(install)
    config.mkdir()
    (config / 'network.xml').write_text(f'''<NetworkConfiguration>
      <AutoDiscovery>false</AutoDiscovery><EnableRemoteAccess>false</EnableRemoteAccess>
      <LocalNetworkAddresses><string>127.0.0.1</string></LocalNetworkAddresses>
      <InternalHttpPort>{port}</InternalHttpPort><BaseUrl>{base_path}</BaseUrl>
    </NetworkConfiguration>''')
    music = root / 'music'
    show = music / 'Artist' / 'History & Stories'
    other = music / 'Artist' / 'Other Show'
    show.mkdir(parents=True)
    other.mkdir(parents=True)

    def audio(path, album, title, number):
        subprocess.run([options.ffmpeg, '-v', 'error', '-f', 'lavfi', '-i', 'sine=duration=1',
                        '-metadata', f'album={album}', '-metadata', 'artist=Artist', '-metadata', 'album_artist=Artist',
                        '-metadata', f'title={title}', '-metadata', f'track={number}', '-metadata', 'disc=1',
                        str(path)], check=True, capture_output=True)

    original = show / 'one.mp3'
    audio(original, show.name, 'First <Episode>', 1)
    audio(other / 'other.m4a', other.name, 'Other episode', 1)
    artwork = show / 'cover.png'
    subprocess.run([options.ffmpeg, '-v', 'error', '-f', 'lavfi', '-i', 'color=red:size=64x64',
                    '-frames:v', '1', '-threads', '1', str(artwork)], check=True, capture_output=True)

    def request(path, code=None, method='GET', payload=UNSET, token=None, headers=None):
        if path.startswith(origin):
            path = path[len(origin):]
        outgoing = {'Accept': 'application/json', 'Authorization': CLIENT + (f', Token="{token}"' if token else '')}
        if payload is not UNSET:
            outgoing['Content-Type'] = 'application/json'
            payload = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
        outgoing.update(headers or {})
        connection = http.client.HTTPConnection('127.0.0.1', port, timeout=8)
        try:
            connection.request(method, base_path + path, None if payload is UNSET else payload, outgoing)
            response = connection.getresponse()
            result = response.status, {k.lower(): v for k, v in response.getheaders()}, response.read()
        finally:
            connection.close()
        if code is not None:
            assert result[0] == code, (method, urlsplit(path).path, 'expected', code, 'got', result[0])
        return result

    def document(path, token=None):
        status, headers, body = request(path, 200, token=token)
        return {k[0].lower() + k[1:]: val for k, val in json.loads(body).items()}, headers

    def log_in(user):
        _, _, result = request('/Users/AuthenticateByName', 200, 'POST', {'Username': user, 'Pw': PASSWORD})
        fields = json.loads(result)
        return fields.get('AccessToken', fields.get('accessToken'))

    def config_get(admin):
        values, headers = document(config_route, admin)
        assert headers['cache-control'] == 'no-store'
        assert headers['x-podcastrss-refresh-degraded'] == 'false'
        return values

    def feeds(values):
        return [{k[0].lower() + k[1:]: val for k, val in feed.items()} for feed in values['feeds']]

    @contextlib.contextmanager
    def host():
        cmd = [str(options.jellyfin.resolve()), '-d', str(data), '-c', str(config), '-C', str(root / 'cache'),
               '-l', str(root / 'logs'), '--ffmpeg', options.ffmpeg]
        cmd.extend(['-w', str(options.web.resolve())] if options.web else ['--nowebclient'])
        with (root / 'console.log').open('ab') as log:
            process = subprocess.Popen(cmd, stdout=log, stderr=subprocess.STDOUT)
            try:
                def ready():
                    if process.poll() is not None:
                        raise AssertionError(f'Jellyfin exited with {process.returncode}; check console.log')
                    try:
                        return request('/System/Info/Public')[0] == 200
                    except OSError:
                        return False
                eventually(ready)
                yield
            finally:
                if process.poll() is None:
                    process.terminate()
                    try:
                        process.wait(timeout=8)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()

    secrets = []
    with host():
        server, _ = document('/System/Info/Public')
        version = server['version']
        if options.expect_version:
            assert version == options.expect_version, (options.expect_version, version)
        request('/Startup/User', 200)
        request('/Startup/User', 204, 'POST', {'Name': 'podcast-admin', 'Password': PASSWORD})
        request('/Startup/Complete', 204, 'POST')
        admin = log_in('podcast-admin')
        request('/Users/New', 200, 'POST', {'Name': 'ordinary-user', 'Password': PASSWORD}, admin)
        ordinary = log_in('ordinary-user')
        assert admin and ordinary and admin != ordinary
        for path in (config_route, lookup, diagnostics):
            assert request(path)[0] in (401, 403)
            assert request(path, token=ordinary)[0] in (401, 403)
        for path in (config_route, rotate):
            assert request(path, method='POST', payload={'revision': 0}, token=ordinary)[0] in (401, 403)
        request('/PodcastRSS/history/rss.xml', 404)
        old = config_get(admin)
        assert not old['enabled'] and not old['feeds']
        assert not old['allowInsecureHttp']
        request(config_route, 400, 'POST', b'null', admin)
        request(config_route, 400, 'POST', {'feeds': []}, admin)
        request(config_route, 400, 'POST', {'revision': old['revision']}, admin)
        assert b'Podcast RSS' in request('/web/ConfigurationPage?name=Podcast%20RSS', 200, token=admin)[2]
        query = urlencode(dict(name='Smoke Music', collectionType='music', paths=str(music), refreshLibrary='true'))
        request('/Library/VirtualFolders?' + query, 204, 'POST', {'LibraryOptions': {
            'EnableInternetProviders': False, 'EnableRealtimeMonitor': False
        }}, admin)

        def indexed():
            page, headers = document(lookup + '?limit=2', admin)
            assert headers['x-podcastrss-refresh-degraded'] == 'false'
            items = {item.get('Name', item.get('name')): item.get('Id', item.get('id')) for item in page['items']}
            return items if {show.name, other.name} <= items.keys() else None

        ids = eventually(indexed)

        def streams_indexed():
            page, _ = document('/Items?Recursive=true&IncludeItemTypes=Audio&Fields=MediaStreams', admin)
            return sum(bool(item.get('MediaStreams', item.get('mediaStreams'))) for item in page['items']) == 2

        eventually(streams_indexed)
        page, _ = document(lookup + '?limit=1', admin)
        assert page['hasMore'] and len(page['items']) == 1
        first = dict(albumId=ids[show.name], slug='history', enabled=True, authMode='token', token='ignored',
                     type='serial', datePolicy='track-order', dateAnchor='2000-01-01T00:00:00Z')
        second = dict(albumId=ids[other.name], slug='other', enabled=True, authMode='none', type='episodic',
                      language='en-ca', datePolicy='metadata')
        update = dict(revision=old['revision'], enabled=True, publicBaseUrl=origin, feeds=[first, second])
        request(config_route, 400, 'POST', update, admin)
        second['acknowledgeNoAuth'] = True
        request(config_route, 400, 'POST', {**update, 'feeds': [{**first, 'language': 'en_CA'}, second]}, admin)
        request(config_route, 204, 'POST', update, admin)
        current = config_get(admin)
        secret = feeds(current)[0]['token']
        secrets.append(secret)
        assert len(secret) == 43 and current['instanceId'] == old['instanceId']
        empty, headers = document(diagnostics, admin)
        assert headers['cache-control'] == 'no-store' and not empty['feeds']
        rss = '/PodcastRSS/history/rss.xml'
        clean = '/PodcastRSS/other/rss.xml'
        authorized = rss + '?token=' + secret
        def check(*args, **kwargs):
            return request(authorized, *args, **kwargs)
        clean_xml = ET.fromstring(request(clean, 200)[2])
        assert clean_xml.findtext('./channel/language') == 'en-ca'
        assert all('?' not in element.attrib['url'] for element in clean_xml.findall('.//enclosure'))
        request(clean + '?token=' + secret, 404)
        request(rss, 404)
        request(authorized, 404, headers={'Origin': 'https://untrusted.example'})
        request(authorized + '&token=' + secret, 404)
        request(authorized.replace('/history/', '/%68istory/'), 404)
        request(authorized, 405, 'PUT')

        def episode_count(expected):
            status, _, body = request(authorized)
            if status == 200:
                feed = ET.fromstring(body)
                if len(feed.findall('.//item')) == expected and feed.find(f'.//{ITUNES}image') is not None:
                    return feed
            return None

        initial = eventually(lambda: episode_count(1))
        _, rss_headers, bytes_rss = check(200, headers={'Host': 'example.invalid', 'X-Forwarded-Host': 'example.invalid'})
        assert rss_headers['etag'] and 'private' in rss_headers['cache-control'] and rss_headers['referrer-policy'] == 'no-referrer'
        assert origin.encode() in bytes_rss and b'example.invalid' not in bytes_rss
        report, _ = document(diagnostics, admin)
        assert secret not in json.dumps(report)
        entry = next(item for item in feeds(report) if item['feedId'] == feeds(current)[0]['feedId'])
        assert entry['rssBytes'] == len(bytes_rss) and entry['episodeCount'] == 1
        assert entry['generatedAt'] and entry['reason'] in ('NotCached', 'LibraryChanged')
        assert abs(entry['durationMs'] - sum(entry[key] for key in
                   ('albumProcessingMs', 'mediaInspectionMs', 'rssGenerationMs'))) < 0.001
        _, head, body = check(200, method='HEAD')
        assert not body and int(head['content-length']) == len(bytes_rss)
        check(304, headers={'If-None-Match': 'W/' + rss_headers['etag']})
        request(rss, 404, headers={'If-None-Match': rss_headers['etag']})

        enclosure = initial.find('.//enclosure').attrib
        assert enclosure['type'] == 'audio/mpeg' and int(enclosure['length']) == original.stat().st_size
        audio_url = enclosure['url']
        actual = request(audio_url, 200)[2]
        assert hashlib.sha256(actual).digest() == hashlib.sha256(original.read_bytes()).digest()
        _, audio_headers, body = request(audio_url, 200, 'HEAD')
        assert not body and int(audio_headers['content-length']) == len(actual) and audio_headers['accept-ranges'] == 'bytes'
        for range_value, expected in [('0-31', actual[:32]), ('32-', actual[32:]), ('-16', actual[-16:])]:
            _, headers, body = request(audio_url, 206, headers={'Range': 'bytes=' + range_value, 'Accept-Encoding': 'gzip'})
            assert body == expected and 'content-encoding' not in headers and headers['content-range'].endswith('/' + str(len(actual)))
        request(audio_url, 416, headers={'Range': f'bytes={len(actual)}-'})
        request(audio_url, 200, headers={'Range': 'bytes=0-31', 'If-Range': '"not-the-file"'})
        request(audio_url, 304, headers={'If-None-Match': audio_headers['etag']})
        request(audio_url.replace('/history/', '/other/').split('?')[0], 404)
        other_audio = clean_xml.find('.//enclosure').attrib['url']
        assert request(other_audio, 200)[1]['content-type'] == 'audio/mp4'
        request(other_audio.replace('/other/', '/history/') + '?token=' + secret, 404)
        assert request(initial.find(f'.//{ITUNES}image').attrib['href'], 200)[2] == artwork.read_bytes()

        audio(show / 'two.mp3', show.name, 'Second Episode', 2)
        request('/Library/Refresh', 204, 'POST', token=admin)
        updated = eventually(lambda: episode_count(2))
        assert initial.findtext('.//guid') == updated.findtext('.//guid')
        original.unlink()
        request('/Library/Refresh', 204, 'POST', token=admin)
        eventually(lambda: episode_count(1))
        request(audio_url, 404)

        request(rotate, 204, 'POST', {'revision': current['revision']}, admin)
        rotated = config_get(admin)
        new_secret = feeds(rotated)[0]['token']
        secrets.append(new_secret)
        assert secret != new_secret
        request(authorized, 404)
        request(audio_url, 404)
        request(config_route, 409, 'POST', current, admin)
        new_url = rss + '?token=' + new_secret
        request(new_url, 200)

        # Realtime monitoring is disabled, so hiding the only valid track leaves
        # the album indexed under an intact library root. A settings revision
        # forces regeneration, which must report the storage failure as 503.
        hidden = root / 'two.mp3.hidden'
        try:
            (show / 'two.mp3').rename(hidden)
            bumped = {**rotated, 'rssCacheLifetimeSeconds': rotated.get('rssCacheLifetimeSeconds', 43200) + 1}
            request(config_route, 204, 'POST', bumped, admin)
            request(new_url, 503)
        finally:
            if hidden.exists():
                hidden.rename(show / 'two.mp3')
        rotated = config_get(admin)
        restored = ET.fromstring(request(new_url, 200)[2])
        assert len(restored.findall('.//item')) == 1
        if options.caddy:
            proxy_smoke(options.caddy, root, port, base_path, new_url, clean)

        saved = config_file.read_bytes()
        config_file.unlink()
        config_file.mkdir()
        try:
            request(config_route, 500, 'POST', {**rotated, 'enabled': False}, admin)
            assert config_get(admin)['revision'] == rotated['revision']
            request(new_url, 200)
        finally:
            config_file.rmdir()
            config_file.write_bytes(saved)

        for invalid in ('/', 'https://example.com/a//b/', 'https://example.com/../'):
            request(config_route, 400, 'POST', {**rotated, 'enabled': False, 'publicBaseUrl': invalid}, admin)
        for base in ('https://jellyfin.example.com', 'https://example.com/jellyfin'):
            for suffix in ('', '/', '///'):
                request(config_route, 204, 'POST', {**rotated, 'publicBaseUrl': base + suffix}, admin)
                rotated = config_get(admin)
                assert rotated['publicBaseUrl'] == base
                assert ET.fromstring(request(new_url, 200)[2]).findtext('./channel/link') == base + new_url

        insecure_base = 'http://192.0.2.10:8096' + base_path
        insecure = {**rotated, 'publicBaseUrl': insecure_base}
        request(config_route, 400, 'POST', insecure, admin)
        assert config_get(admin)['revision'] == rotated['revision']
        request(config_route, 204, 'POST', {**insecure, 'allowInsecureHttp': True, 'publicBaseUrl': insecure_base + '/'}, admin)
        assert config_get(admin)['allowInsecureHttp']
        assert ET.fromstring(request(new_url, 200)[2]).findtext('./channel/link') == insecure_base + new_url
    with host():
        admin = log_in('podcast-admin')
        persisted = config_get(admin)
        assert persisted['instanceId'] == old['instanceId']
        assert persisted['allowInsecureHttp'] and persisted['publicBaseUrl'] == insecure_base
        request(config_route, 409, 'POST', current, admin)
        request(authorized, 404)
        assert ET.fromstring(request(new_url, 200)[2]).find('./channel/language') is None
        request(config_route, 400, 'POST', {**persisted, 'allowInsecureHttp': False}, admin)
        secure_base = 'https://podcast.example' + base_path
        request(config_route, 204, 'POST', {**persisted, 'allowInsecureHttp': False, 'publicBaseUrl': secure_base}, admin)
        assert not config_get(admin)['allowInsecureHttp']
        assert ET.fromstring(request(new_url, 200)[2]).findtext('./channel/link') == secure_base + new_url

    saved = config_file.read_bytes()
    marker = b'<PluginConfiguration broken'
    config_file.write_bytes(marker)
    try:
        with host():
            admin = log_in('podcast-admin')
            assert config_get(admin)['startupError']
            request(new_url, 404)
            request(config_route, 503, 'POST', rotated, admin)
            assert config_file.read_bytes() == marker
    finally:
        config_file.write_bytes(saved)

    logs = list((root / 'logs').glob('*.log')) + [root / 'console.log']
    for log in logs:
        captured = log.read_bytes()
        assert not any(value.encode() in captured for value in secrets), 'Podcast token in host log'
    print(f'Jellyfin {version} smoke passed: configuration, RSS refresh, original bytes/ranges, artwork, and revocation across restart.')
    if options.work:
        print(f'Fixture preserved: {root} (base URL: {origin})')


def proxy_smoke(caddy, root, upstream, base_path, feed, clean):
    with socket.socket() as listener:
        listener.bind(('127.0.0.1', 0))
        port = listener.getsockname()[1]
    server = root / 'Caddyfile'
    route = f'^{base_path}/PodcastRSS/[a-z0-9][a-z0-9-]{{0,63}}/(rss[.]xml|artwork|audio/[a-f0-9]{{32}})$'
    server.write_text(f'''{{
        admin off
        auto_https off
    }}
    http://127.0.0.1:{port} {{
        @denied {{
            remote_ip 192.0.2.1
            method GET HEAD
            path_regexp denied "{route}"
        }}
        @podcast {{
            remote_ip 127.0.0.1
            method GET HEAD
            path_regexp podcast "{route}"
            not path {base_path}/PodcastRSS/other/*
        }}
        handle @denied {{
            reverse_proxy 127.0.0.1:{upstream}
        }}
        handle @podcast {{
            reverse_proxy 127.0.0.1:{upstream}
        }}
        handle {{
            respond 404
        }}
    }}''')
    command = [str(caddy.resolve()), '--config', str(server), '--adapter', 'caddyfile']
    subprocess.run(command[:1] + ['validate'] + command[1:], check=True, capture_output=True)
    with (root / 'caddy.log').open('wb') as log:
        process = subprocess.Popen(command[:1] + ['run'] + command[1:], stdout=log, stderr=subprocess.STDOUT)
        try:
            def through(path, method='GET', headers=None):
                with contextlib.closing(http.client.HTTPConnection('127.0.0.1', port, timeout=3)) as connection:
                    connection.request(method, path, headers=headers or {})
                    result = connection.getresponse()
                    return result.status, result.read()

            def ready():
                if process.poll() is not None:
                    raise AssertionError('Caddy exited; check caddy.log')
                try:
                    return through('/')[0] == 404
                except OSError:
                    return False

            eventually(ready, seconds=5)
            status, body = through(base_path + feed)
            assert status == 200 and through(base_path + feed, 'HEAD') == (200, b'')
            enclosure = urlsplit(ET.fromstring(body).find('.//enclosure').attrib['url'])
            media = f'{enclosure.path}?{enclosure.query}'
            assert through(media, headers={'Range': 'bytes=0-15'})[0] == 206
            assert through(base_path + clean)[0] == 404
            assert through(base_path + '/System/Info/Public')[0] == 404
            assert through(base_path + feed, 'POST')[0] == 404
            assert through(base_path + '/PodcastRSS/Admin/Albums')[0] == 404
        finally:
            process.terminate()
            process.wait(timeout=5)
    assert b'token=' not in (root / 'caddy.log').read_bytes()


if __name__ == '__main__':
    main()
