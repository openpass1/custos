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
        self.responses[f"{catalog.RELEASES_API}/tags/{tag}"] = release
        return release

    def get(self, url):
        if url == f"{catalog.RELEASES_API}?per_page=100&page=1":
            return json.dumps(self.listed).encode()
        response = self.responses[url]
        if isinstance(response, HTTPError):
            raise response
        return json.dumps(response).encode() if isinstance(response, dict) else response

    @staticmethod
    def files(result):
        return {file["id"]: (row["tag"], file) for group in result["groups"]
                for row in group["variants"] for file in row["files"]}

    def publish_preview(self, version="2.0.0"):
        """A partial public build, including an update ZIP that must not become an installer."""
        return self.publish("client-v" + version, [
            f"CUSTOS-Setup-{version}.exe", f"Custos-{version}.pkg",
            f"custos-desktop_{version}_arm64.deb", "custos-linux-x64.tar.gz", f"custos-{version}.zip",
        ], prerelease=True)

    def test_preview_keeps_the_published_tag_and_does_not_change_stable_links(self):
        stable = catalog.make_catalog()
        self.assertNotIn("preview", stable)
        published = self.publish_preview()
        result = catalog.make_catalog()
        self.assertEqual(stable["groups"], result["groups"])
        for language, path in catalog.READMES.items():
            text = path.read_text(encoding="utf-8")
            self.assertEqual(catalog.render_readme(text, stable, language), catalog.render_readme(text, result, language))

        preview = result.pop("preview")
        self.assertEqual(result, stable)
        self.assertEqual(preview["tag"], "client-v2.0.0")
        self.assertIs(preview["prerelease"], True)
        self.assertIs(preview["draft"], False)
        self.assertEqual([group["id"] for group in preview["groups"]], ["windows", "macos", "linux"])
        files = self.files(preview)
        self.assertEqual(set(files), {"windows-x64-exe", "macos-pkg", "linux-deb-arm64", "linux-headless-x64"})
        for group in preview["groups"]:
            for row in group["variants"]:
                self.assertEqual(row["version"], "2.0.0")
                self.assertEqual(row["tag"], preview["tag"])
                self.assertEqual(row["publishedAt"], published["published_at"])
                self.assertEqual(row["releaseUrl"], published["html_url"])
                self.assertEqual(row["checksumsUrl"], published["assets"][-1]["browser_download_url"])
                for guide in row["guides"].values():
                    self.assertTrue(guide.startswith(catalog.REPO + "/blob/client-v2.0.0/"))
        for tag, file in files.values():
            path = f"{tag}/{file['name']}"
            self.assertEqual(file["sha256"], digest(path.encode()))
            self.assertEqual(file["url"], f"{catalog.REPO}/releases/download/{path}")

    def test_only_the_newest_numeric_preview_can_supply_packages(self):
        self.publish_preview("2.0.9")
        self.publish("client-v2.0.10", ["custos-linux-arm64.tar.gz"], prerelease=True)
        self.publish_preview("2.0.2")
        preview = catalog.make_catalog()["preview"]
        self.assertEqual(preview["tag"], "client-v2.0.10")
        self.assertEqual(list(self.files(preview)), ["linux-headless-arm64"])
        self.publish("client-v2.0.11", ["custos-2.0.11.zip"], prerelease=True)
        self.assertNotIn("preview", catalog.make_catalog())

    def test_drafts_other_products_and_unpublished_tags_cannot_provide_a_preview(self):
        before = catalog.make_catalog()
        for tag in ("client-legacy-v2.0.0", "server-v2.0.0", "client-v1.9.9", "client-v3.0.0",
                    "client-v2.0.0-rc.1", "client-v2.0.0/other"):
            self.publish(tag, ["custos-linux-arm64.tar.gz"], prerelease=True)
        self.publish("client-v2.0.1", ["custos-linux-arm64.tar.gz"], prerelease=True, draft=True)
        self.publish("client-v2.0.2", ["custos-linux-arm64.tar.gz"], prerelease=True, published_at=None)
        self.publish("client-v2.0.3", ["custos-linux-arm64.tar.gz"], prerelease=1)
        self.assertEqual(catalog.make_catalog(), before)

    def test_missing_preview_checksums_or_unfinished_uploads_are_never_advertised(self):
        release = self.publish_preview()
        windows, mac, deb, _, _, sums = release["assets"]
        mac["state"] = "starter"
        deb["size"] = 0
        url = sums["browser_download_url"]
        data = self.responses[url].splitlines(keepends=True)[0]  # Only Windows has a checksum.
        self.responses[url] = data
        sums["digest"] = "sha256:" + digest(data)
        self.assertEqual(list(self.files(catalog.make_catalog()["preview"])), ["windows-x64-exe"])
        windows["state"] = "starter"
        self.assertNotIn("preview", catalog.make_catalog())
        windows["state"] = "uploaded"
        release["assets"].remove(sums)
        self.assertNotIn("preview", catalog.make_catalog())

    def test_preview_rejects_mismatched_hashes_and_links_outside_its_own_tag(self):
        release = self.publish_preview()
        asset, sums = release["assets"][-3], release["assets"][-1]
        for entry, field, value in (
            (asset, "digest", "sha256:" + "0" * 64),
            (sums, "digest", "sha256:" + "0" * 64),
            (asset, "browser_download_url", self.client["assets"][-3]["browser_download_url"]),
            (sums, "browser_download_url", self.client["assets"][-1]["browser_download_url"]),
            (release, "html_url", self.client["html_url"]),
            (release, "published_at", "invalid"),
        ):
            with self.subTest(field=field, value=value), patch.dict(entry, {field: value}):
                with self.assertRaises(ValueError):
                    catalog.make_catalog()

    def test_known_preview_rechecked_after_edit_and_withdrawal_despite_stale_listing(self):
        preview = self.publish_preview()
        first = catalog.make_catalog()
        known = catalog.known_release_tags(first)
        tag = preview["tag_name"]
        self.assertIn(tag, known)
        self.listed.remove(preview)
        self.assertEqual(catalog.make_catalog(known), first)
        edited = self.publish(tag, ["custos-linux-arm64.tar.gz"], prerelease=True)
        self.listed[-1] = preview  # Only the individual tag endpoint has the updated architecture.
        self.assertEqual(list(self.files(catalog.make_catalog(known)["preview"])), ["linux-headless-arm64"])
        self.listed[-1] = edited  # The list can still lag a second change after catching up to the edit.
        url = f"{catalog.RELEASES_API}/tags/{tag}"
        self.responses[url] = json.dumps({**edited, "draft": True}).encode()
        withdrawn = catalog.make_catalog(known)
        self.assertNotIn("preview", withdrawn)
        after = catalog.known_release_tags(withdrawn)
        self.assertNotIn(tag, after)
        self.assertEqual(catalog.make_catalog(after), withdrawn)
        self.responses[url] = HTTPError(url, 404, "Not Found", None, None)
        self.assertEqual(catalog.make_catalog(after), withdrawn)

    def test_only_the_selected_preview_is_checked_and_only_once(self):
        self.publish_preview()
        latest = self.publish_preview("2.0.1")
        url = f"{catalog.RELEASES_API}/tags/{latest['tag_name']}"
        result = catalog.make_catalog()
        queries = [call.args[0] for call in catalog.get.call_args_list if "/tags/" in call.args[0]]
        self.assertEqual(queries, [url])
        catalog.get.reset_mock()
        known = catalog.known_release_tags(result)
        self.assertEqual(catalog.make_catalog(known), result)
        queries = [call.args[0] for call in catalog.get.call_args_list if "/tags/" in call.args[0]]
        self.assertCountEqual(queries, [f"{catalog.RELEASES_API}/tags/{tag}" for tag in known])

    def test_edit_at_the_same_url_reloads_sums_even_if_github_has_no_manifest_digest(self):
        name = "custos-linux-arm64.tar.gz"
        tag = "client-v2.0.0"
        release = self.publish(tag, [name], prerelease=True)
        package, sums = release["assets"]
        del sums["digest"]
        before = catalog.make_catalog()
        checksum = digest(b"replacement binary")
        package["digest"] = "sha256:" + checksum
        self.responses[sums["browser_download_url"]] = f"{checksum}  {name}\n".encode()
        self.responses[f"{catalog.RELEASES_API}/tags/{tag}"] = json.dumps(release).encode()
        refreshed = catalog.make_catalog(catalog.known_release_tags(before))
        self.assertEqual(self.files(refreshed["preview"])["linux-headless-arm64"][1]["sha256"], checksum)
        self.assertEqual(refreshed["groups"], before["groups"])

    def test_promotion_blocks_older_previews_even_for_other_architectures(self):
        self.publish_preview()
        latest = self.publish("client-v2.0.1", ["custos-linux-arm64.tar.gz"], prerelease=True)
        known = catalog.known_release_tags(catalog.make_catalog())
        url = f"{catalog.RELEASES_API}/tags/{latest['tag_name']}"
        self.responses[url] = json.dumps({**latest, "prerelease": False}).encode()
        result = catalog.make_catalog(known)
        self.assertNotIn("preview", result)
        self.assertEqual(self.files(result)["linux-headless-arm64"][0], "client-v2.0.1")
        self.assertEqual(self.files(result)["linux-headless-x64"][0], "client-v1.7.0")
        # A first-time refresh must also detect a promotion despite the stale listing.
        self.assertEqual(catalog.make_catalog(), result)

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
