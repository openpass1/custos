#!/usr/bin/env python3
"""Generate CUSTOS download links and README version tables from published assets."""

import argparse
import hashlib
import json
import os
import re
import sys
import tempfile
from collections import defaultdict
from datetime import datetime
from functools import lru_cache
from pathlib import Path
from urllib.error import HTTPError
from urllib.request import Request, urlopen

from release_readme import render_readme


REPO = "https://github.com/openpass1/custos"
RELEASES_API = "https://api.github.com/repos/openpass1/custos/releases"
ROOT = Path(__file__).resolve().parents[1]
CATALOG = ROOT / "docs/download-catalog.json"
READMES = {"en": ROOT / "README.md", "ru": ROOT / "README.ru.md"}
RELEASE_TAG = re.compile(r"(client-legacy|client|server)-v(\d+\.\d+\.\d+)\Z", re.ASCII)


def labels(en, ru=None):
    return {"ru": ru or en, "en": en}


# Expected names identify the installer a visitor can use, including its architecture.
# GitHub also publishes ZIP files intended solely for updates through the control panel.
GROUPS = {
    "windows": labels("Windows"),
    "macos": labels("macOS"),
    "linux": labels("Linux"),
    "monitor": labels("CUSTOS Monitor"),
}
VARIANTS = [
    ("windows", "windows-x64", "client", labels("Windows x64"),
     labels("client/README.md#windows", "client/README.ru.md#windows"), [
         ("windows-x64-exe", labels("Windows x64 · EXE"), "CUSTOS-Setup-{v}.exe"),
     ]),
    ("windows", "windows-legacy", "client-legacy", labels("Windows Legacy x86"),
     labels("client/README.md#edition-for-windows-7-and-81", "client/README.ru.md#версия-для-windows-7-и-81"), [
         ("windows-legacy-exe", labels("Windows 7 SP1 / 8.1 · EXE"), "CUSTOS-Legacy-Setup-{v}.exe"),
     ]),
    ("macos", "macos-universal", "client", labels("macOS 15+"),
     labels("client/README.md#macos", "client/README.ru.md#macos"), [
         ("macos-pkg", labels("Apple silicon & Intel · PKG", "Apple silicon и Intel · PKG"), "Custos-{v}.pkg"),
     ]),
    ("linux", "linux-desktop", "client", labels("Linux Desktop"),
     labels("client/linux/desktop/README.md", "client/linux/desktop/README.ru.md"), [
         ("linux-deb-x64", labels("DEB · x64"), "custos-desktop_{v}_amd64.deb"),
         ("linux-deb-arm64", labels("DEB · ARM64"), "custos-desktop_{v}_arm64.deb"),
         ("linux-rpm-x64", labels("RPM · x64"), "custos-desktop-{v}-1.x86_64.rpm"),
         ("linux-rpm-arm64", labels("RPM · ARM64"), "custos-desktop-{v}-1.aarch64.rpm"),
     ]),
    ("linux", "linux-headless", "client", labels("Linux headless", "Linux без интерфейса"),
     labels("client/README.md#custos-for-linux", "client/README.ru.md#custos-для-linux"), [
         ("linux-headless-x64", labels("TAR.GZ · x64"), "custos-linux-x64.tar.gz"),
         ("linux-headless-arm64", labels("TAR.GZ · ARM64"), "custos-linux-arm64.tar.gz"),
     ]),
    ("monitor", "monitor-windows", "server", labels("Monitor for Windows", "Monitor для Windows"),
     labels("packaging/windows-monitor/README.md", "packaging/windows-monitor/README.md#установка"), [
         ("monitor-windows-exe", labels("Windows x64 · EXE"), "CUSTOS-Monitor-Setup-{v}-x64.exe"),
     ]),
    ("monitor", "monitor-linux", "server", labels("Monitor for Linux", "Monitor для Linux"),
     labels("server/INSTALL.en.md", "server/INSTALL.md"), [
         ("monitor-linux-script", labels("Installer · SH", "Установщик · SH"), "install.sh"),
         ("monitor-linux-zip", labels("Manual installation · ZIP", "Ручная установка · ZIP"), "custos-server-{v}.zip"),
     ]),
]


def get(url):
    request = Request(url, headers={"User-Agent": "custos-public-download-catalog"})
    if url.startswith((RELEASES_API + "?", RELEASES_API + "/")):
        request.add_header("Accept", "application/vnd.github+json")
        token = os.environ.get("GITHUB_TOKEN")
        if token:
            request.add_unredirected_header("Authorization", f"Bearer {token}")
    with urlopen(request, timeout=30) as response:
        return response.read()


def refresh_tag(releases, tag):
    try:
        release = json.loads(get(f"{RELEASES_API}/tags/{tag}"))
    except HTTPError as error:
        if error.code != 404:
            raise
        releases.pop(tag, None)
        return
    if not isinstance(release, dict) or release.get('tag_name') != tag:
        raise ValueError(f"GitHub did not return the release for {tag}")
    releases[tag] = release


def release_streams(known_tags=()):
    releases = {}
    page = 1
    while True:
        batch = json.loads(get(f"{RELEASES_API}?per_page=100&page={page}"))
        if not isinstance(batch, list):
            raise ValueError("GitHub did not return a release list")
        for release in batch:
            releases[release['tag_name']] = release
        if len(batch) < 100:
            break
        page += 1

    # The release list can lag behind publication or withdrawal. Recheck the
    # published event's tag and the tags visitors already see before selecting.
    checked = {tag for tag in known_tags if RELEASE_TAG.fullmatch(tag)}
    for tag in sorted(checked):
        refresh_tag(releases, tag)

    # A withdrawn tag disappears from the saved catalog before the list necessarily
    # catches up. Confirm every selected preview, including one first seen on this run.
    # Reclassify after a lookup: a promoted tag now belongs to the stable channel.
    while True:
        streams = classify(releases)
        stable, previews = streams['client'], streams['client-preview']
        if not previews or not stable or previews[0][0] <= stable[0][0]:
            return streams, None
        candidate = previews[0]
        tag = candidate[2]['tag_name']
        if tag in checked:
            return streams, candidate
        refresh_tag(releases, tag)
        checked.add(tag)


def classify(releases):
    streams = defaultdict(list)
    for tag, release in releases.items():
        match = RELEASE_TAG.fullmatch(tag)
        if not match or release.get('draft') is not False:
            continue
        stream, version = match.groups()
        if release.get('prerelease') is True:
            if stream != 'client' or not version.startswith('2.') or not release.get('published_at'):
                continue
            stream = 'client-preview'
        elif release.get('prerelease') is not False:
            continue
        assets = {asset['name']: asset for asset in release['assets'] if asset['state'] == 'uploaded'}
        streams[stream].append((tuple(map(int, version.split('.'))), version, release, assets))
    for releases in streams.values():
        releases.sort(key=lambda item: item[0], reverse=True)
    return streams


@lru_cache(maxsize=None)
def checksum_manifest(url, digest):
    data = get(url)
    if digest and digest != 'sha256:' + hashlib.sha256(data).hexdigest():
        raise ValueError(f"Manifest digest differs from GitHub release metadata: {url}")
    hashes = {}
    for line in data.decode('utf-8-sig').splitlines():
        if line.strip():
            match = re.fullmatch(r'([a-fA-F0-9]{64})[ \t]+\*?(.+)', line)
            if not match or match[2] in hashes:
                raise ValueError(f"Invalid or duplicate checksum entry in {url}")
            hashes[match[2]] = match[1].lower()
    return hashes


def resolve(releases, file_spec, *, preview=False):
    file_id, label, pattern = file_spec
    for version_key, version, release, assets in releases:
        name = pattern.format(v=version)
        if name not in assets:
            continue
        asset = assets[name]
        sums = assets.get('SHA256SUMS.txt')
        if preview and (not sums or type(asset.get('size')) is not int or asset['size'] <= 0):
            return None
        if not sums:
            raise ValueError(f"Missing SHA256SUMS.txt for {release['tag_name']}")
        sums_url = sums['browser_download_url']
        if preview:
            # Several packages have unversioned names. Bind both the installer and the
            # checksum document to this tag before requesting the document.
            tag = release['tag_name']
            base = f'{REPO}/releases/download/{tag}/'
            if (sums_url != base + 'SHA256SUMS.txt' or asset['browser_download_url'] != base + name
                    or release['html_url'] != f'{REPO}/releases/tag/{tag}'):
                raise ValueError(f"Unexpected preview links for {tag}")
        sha256 = checksum_manifest(sums_url, sums.get('digest')).get(name)
        if preview and not sha256:
            return None
        if not sha256 or (asset.get('digest') and asset['digest'] != 'sha256:' + sha256):
            raise ValueError(f"Missing or inconsistent checksum for {name} in {release['tag_name']}")
        details = {
            'id': file_id, 'label': label, 'name': name,
            'url': asset['browser_download_url'], 'sha256': sha256, 'size': asset['size'],
        }
        metadata = {
            'version': version, 'tag': release['tag_name'], 'releaseUrl': release['html_url'],
            'checksumsUrl': sums_url, 'publishedAt': release['published_at'],
        }
        return version_key, metadata, details
    if preview:
        return None
    raise ValueError(f"No stable release contains {pattern}")


def catalog_groups(streams, *, preview=False):
    groups = {key: {'id': key, 'label': label, 'variants': []} for key, label in GROUPS.items()}
    for group, variant, stream, label, guide_paths, file_specs in VARIANTS:
        if preview and stream != 'client':
            continue
        # If just one architecture has a newer release, preserve each file's own
        # version and checksum link by displaying separate versioned rows.
        rows = {}
        for file_spec in file_specs:
            resolved = resolve(streams[stream], file_spec, preview=preview)
            if resolved is None:
                continue
            version_key, metadata, details = resolved
            if version_key not in rows:
                # The product name changes in 2.0. Keep the actual 1.x labels, permanent IDs and filenames.
                title = label
                if group == "monitor" and version_key[0] >= 2:
                    groups[group]["label"] = labels("CUSTOS Control Panel", "Панель управления CUSTOS")
                    platform = {"monitor-windows": "Windows", "monitor-linux": "Linux"}[variant]
                    title = labels(f"Control Panel for {platform}", f"Панель управления для {platform}")
                guides = {lang: f"{REPO}/blob/{metadata['tag']}/{path}" for lang, path in guide_paths.items()}
                rows[version_key] = {
                    'id': variant, 'label': title, **metadata,
                    'guideUrl': guides['en'], 'guides': guides, 'files': [],
                }
            rows[version_key]['files'].append(details)
        for index, key in enumerate(sorted(rows, reverse=True)):
            row = rows[key]
            if index:
                row['id'] = f"{variant}-{row['version']}"
            groups[group]['variants'].append(row)
    return [group for group in groups.values() if group['variants']]


def make_catalog(known_tags=()):
    # A release can be edited in place, even when the API supplies no manifest digest.
    checksum_manifest.cache_clear()
    streams, candidate = release_streams(known_tags)
    catalog = {'schemaVersion': 1, 'releasesUrl': REPO + '/releases', 'groups': catalog_groups(streams)}
    if candidate is None:
        return catalog

    # Unlike the stable catalog, a preview describes one published client build.
    # Never backfill missing files from an older tag or resurrect one after promotion.
    release = candidate[2]
    published = release['published_at']
    if not isinstance(published, str) or not published.endswith('Z') or 'T' not in published:
        raise ValueError(f"Invalid publication time for {release['tag_name']}")
    datetime.fromisoformat(published[:-1] + '+00:00')
    groups = catalog_groups({'client': [candidate]}, preview=True)
    if groups:
        catalog['preview'] = {'tag': release['tag_name'], 'draft': False, 'prerelease': True, 'groups': groups}
    return catalog


def known_release_tags(catalog, event_file=None):
    tags = {row['tag'] for group in catalog['groups'] for row in group['variants']}
    if preview := catalog.get('preview'):
        tags.add(preview['tag'])
    if event_file is not None:
        release = json.loads(event_file.read_text(encoding='utf-8')).get('release')
        if release is not None:
            tags.add(release['tag_name'])
    return tags


def write_changed(path, content):
    if path.read_bytes() == content:
        return
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as temp:
        try:
            temp.write(content)
            temp.close()
            os.chmod(temp.name, 0o644)
            os.replace(temp.name, path)
        finally:
            Path(temp.name).unlink(missing_ok=True)
    print(f"Updated {path.relative_to(ROOT)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--event-file', type=Path, help='GitHub event payload to pick up newly published tags')
    parser.add_argument('--check', action='store_true', help='check the README tables against the committed catalog without network access')
    args = parser.parse_args()
    try:
        previous = json.loads(CATALOG.read_text(encoding='utf-8'))
        if previous.get('schemaVersion') != 1:
            raise ValueError('Unsupported download catalog schema')
        catalog = previous if args.check else make_catalog(known_release_tags(previous, args.event_file))
        outputs = {
            path: render_readme(path.read_text(encoding='utf-8'), catalog, language).encode('utf-8')
            for language, path in READMES.items()
        }
        if args.check:
            stale = [path.name for path, content in outputs.items() if path.read_bytes() != content]
            if stale:
                raise ValueError('README tables differ from the catalog: ' + ', '.join(stale))
            print('README tables match the committed catalog.')
            return 0
        outputs[CATALOG] = (json.dumps(catalog, ensure_ascii=False, indent=2) + '\n').encode('utf-8')
        for path, content in outputs.items():
            write_changed(path, content)
        return 0
    except (OSError, ValueError, KeyError, TypeError) as error:
        print(f'Could not refresh the download catalog: {error}', file=sys.stderr)
        return 2


if __name__ == '__main__':
    sys.exit(main())
