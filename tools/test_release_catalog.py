"""Offline tests for selecting downloadable CUSTOS releases from GitHub metadata."""

import hashlib
import json
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch
from urllib.error import HTTPError

import release_catalog as catalog


def digest(data):
    return hashlib.sha256(data).hexdigest()


class CatalogTests(unittest.TestCase):
    def setUp(self):
        self.listed = []
        self.responses = {}
        self.client = self.publish("client-v1.7.0", [
            "CUSTOS-Setup-1.7.0.exe", "Custos-1.7.0.pkg",
            "custos-desktop_1.7.0_amd64.deb", "custos-desktop_1.7.0_arm64.deb",
            "custos-desktop-1.7.0-1.x86_64.rpm", "custos-desktop-1.7.0-1.aarch64.rpm",
            "custos-linux-x64.tar.gz", "custos-linux-arm64.tar.gz",
        ])
        self.publish("client-legacy-v1.1.2", ["CUSTOS-Legacy-Setup-1.1.2.exe"])
        self.publish("server-v1.5.2", [
            "CUSTOS-Monitor-Setup-1.5.2-x64.exe", "install.sh", "custos-server-1.5.2.zip",
        ])
        self.addCleanup(catalog.checksum_manifest.cache_clear)
        get_patch = patch.object(catalog, "get", side_effect=self.get)
        get_patch.start()
        self.addCleanup(get_patch.stop)

    def test_control_panel_keeps_package_names_ids_and_older_release_labels(self):
        group = catalog.make_catalog()["groups"][-1]
        self.assertEqual(group["label"]["en"], "CUSTOS Monitor")
        self.publish("server-v2.0.0", ["CUSTOS-Monitor-Setup-2.0.0-x64.exe"])
        group = catalog.make_catalog()["groups"][-1]
        self.assertEqual(group["label"], {"en": "CUSTOS Control Panel", "ru": "Панель управления CUSTOS"})
        self.assertEqual(group["id"], "monitor")
        windows, linux = group["variants"]
        self.assertEqual(windows["id"], "monitor-windows")
        self.assertEqual(windows["label"]["ru"], "Панель управления для Windows")
        self.assertEqual(windows["files"][0]["name"], "CUSTOS-Monitor-Setup-2.0.0-x64.exe")
        self.assertEqual(linux["label"]["en"], "Monitor for Linux")

    def publish(self, tag, names, **status):
        base = f"{catalog.REPO}/releases/download/{tag}/"
        assets = []
        sums = []
        for name in names:
            data = f"{tag}/{name}".encode()
            checksum = digest(data)
            sums.append(f"{checksum}  {name}\n")
            assets.append({"name": name, "state": "uploaded", "digest": "sha256:" + checksum,
                           "size": len(data), "browser_download_url": base + name})
        manifest = "".join(sums).encode()
        self.responses[base + "SHA256SUMS.txt"] = manifest
        assets.append({"name": "SHA256SUMS.txt", "state": "uploaded", "digest": "sha256:" + digest(manifest),
                       "size": len(manifest), "browser_download_url": base + "SHA256SUMS.txt"})
        release = {"tag_name": tag, "html_url": f"{catalog.REPO}/releases/tag/{tag}", "assets": assets,
                   "published_at": "2026-12-01T12:00:00Z", "draft": False, "prerelease": False, **status}
        self.listed.append(release)
        self.responses[f"{catalog.RELEASES_API}/tags/{tag}"] = json.dumps(release).encode()
        return release

    def get(self, url):
        if url == f"{catalog.RELEASES_API}?per_page=100&page=1":
            return json.dumps(self.listed).encode()
        response = self.responses[url]
        if isinstance(response, HTTPError):
            raise response
        return response

    @staticmethod
    def files(result):
        return {file["id"]: (row["tag"], file) for group in result["groups"]
                for row in group["variants"] for file in row["files"]}

    def test_partial_releases_select_each_edition_and_architecture(self):
        self.publish("client-v1.7.1", ["CUSTOS-Setup-1.7.1.exe"])
        self.publish("client-v1.7.2", ["custos-desktop_1.7.2_arm64.deb"])
        self.publish("client-v1.8.0", ["CUSTOS-Setup-1.8.0.exe"], draft=True)
        self.publish("client-v1.9.0", ["CUSTOS-Setup-1.9.0.exe"], prerelease=True)
        result = catalog.make_catalog()
        files = self.files(result)
        self.assertEqual({key: tag for key, (tag, _) in files.items()}, {
            "windows-x64-exe": "client-v1.7.1", "windows-legacy-exe": "client-legacy-v1.1.2",
            "macos-pkg": "client-v1.7.0", "linux-deb-x64": "client-v1.7.0",
            "linux-deb-arm64": "client-v1.7.2", "linux-rpm-x64": "client-v1.7.0",
            "linux-rpm-arm64": "client-v1.7.0", "linux-headless-x64": "client-v1.7.0",
            "linux-headless-arm64": "client-v1.7.0", "monitor-windows-exe": "server-v1.5.2",
            "monitor-linux-script": "server-v1.5.2", "monitor-linux-zip": "server-v1.5.2",
        })
        for tag, file in files.values():
            path = f"{tag}/{file['name']}"
            self.assertEqual(file["url"], f"{catalog.REPO}/releases/download/{path}")
            self.assertEqual(file["sha256"], digest(path.encode()))
        linux = next(group for group in result["groups"] if group["id"] == "linux")
        self.assertEqual([row["id"] for row in linux["variants"] if row["id"].startswith("linux-desktop")],
                         ["linux-desktop", "linux-desktop-1.7.0"])

    def test_known_release_survives_stale_list_then_rolls_back_after_confirmed_deletion(self):
        new = self.publish("client-v1.7.1", ["CUSTOS-Setup-1.7.1.exe"])
        before = catalog.make_catalog()
        known = catalog.known_release_tags(before)
        self.listed.remove(new)
        self.assertEqual(catalog.make_catalog(known), before)
        self.listed.append(new)  # GitHub's list still advertises the withdrawn installer.
        url = f"{catalog.RELEASES_API}/tags/client-v1.7.1"
        self.responses[url] = HTTPError(url, 404, "Not Found", None, None)
        self.assertEqual(self.files(catalog.make_catalog(known))["windows-x64-exe"][0], "client-v1.7.0")

    def test_release_event_rechecks_a_promoted_preview(self):
        before = catalog.make_catalog()
        promoted = self.publish("client-v1.7.1", ["CUSTOS-Setup-1.7.1.exe"])
        self.listed[-1] = {**promoted, "prerelease": True}
        with tempfile.TemporaryDirectory() as temp:
            event = Path(temp, "event.json")
            event.write_text(json.dumps({"release": {"tag_name": "client-v1.7.1"}}), encoding="utf-8")
            known = catalog.known_release_tags(before, event)
        self.assertEqual(self.files(catalog.make_catalog(known))["windows-x64-exe"][0], "client-v1.7.1")

    def test_transient_api_failure_aborts_refresh(self):
        tag = self.client["tag_name"]
        url = f"{catalog.RELEASES_API}/tags/{tag}"
        for code in (403, 429, 503):
            with self.subTest(code=code):
                self.responses[url] = HTTPError(url, code, "Unavailable", None, None)
                with self.assertRaises(HTTPError) as error:
                    catalog.make_catalog([tag])
                self.assertEqual(error.exception.code, code)

    def test_asset_checksum_mismatch_aborts_refresh(self):
        self.client["assets"][0]["digest"] = "sha256:" + "0" * 64
        with self.assertRaisesRegex(ValueError, "inconsistent checksum"):
            catalog.make_catalog()

    def test_manifest_digest_mismatch_aborts_refresh(self):
        url = self.client["assets"][-1]["browser_download_url"]
        self.responses[url] += b"\n"
        with self.assertRaisesRegex(ValueError, "Manifest digest differs"):
            catalog.make_catalog()


if __name__ == "__main__":
    unittest.main()
