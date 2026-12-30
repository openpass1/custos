"""Regression tests for the bilingual stable-release table in the root READMEs."""

import json
import unittest
from pathlib import Path

from release_readme import CELL, COMPONENTS, render_readme


ROOT = Path(__file__).resolve().parents[1]
RELEASES = "https://github.com/openpass1/custos/releases/tag/"


def row(component, tag, asset_ids):
    version = tag.rsplit("-v", 1)[1]
    return {
        "id": component,
        "version": version,
        "releaseUrl": RELEASES + tag,
        "guides": {lang: f"https://github.com/openpass1/custos/blob/{tag}/guide.{lang}.md"
                   for lang in ("ru", "en")},
        "files": [{"id": name, "label": {"ru": "Файл " + name, "en": "File " + name}}
                  for name in asset_ids],
    }


class ReadmeTests(unittest.TestCase):
    def setUp(self):
        self.rows = [row(name, "client-v1.2.3", ["default"]) for name in sorted(COMPONENTS)]
        self.catalog = {"schemaVersion": 1, "groups": [{"variants": self.rows}]}

    def test_only_marked_links_change_in_each_readme(self):
        for language, filename in [("en", "README.md"), ("ru", "README.ru.md")]:
            with self.subTest(language=language):
                text = (ROOT / filename).read_text(encoding="utf-8").replace("\n", "\r\n")
                # Split the old link and the generated replacement out of each README.
                old = render_readme(text, self.catalog, language)
                self.assertEqual(old.count("[1.2.3]"), len(COMPONENTS))
                self.assertEqual(old, render_readme(old, self.catalog, language))
                self.assertEqual(CELL.split(text), CELL.split(old))

    def test_stable_guides_in_both_readmes_follow_the_committed_catalog(self):
        catalog = json.loads((ROOT / "docs/download-catalog.json").read_text(encoding="utf-8"))
        for language, filename, anchor, guide in [
            ("en", "README.md", "choose-what-to-install", "Guide"),
            ("ru", "README.ru.md", "что-установить", "Инструкция"),
        ]:
            with self.subTest(language=language):
                text = render_readme((ROOT / filename).read_text(encoding="utf-8"), catalog, language)
                intro = text.split("## ", 1)[0]
                self.assertIn(f"](#{anchor})", intro)
                self.assertNotRegex(intro, r"/custos/blob/(?:server|client(?:-legacy)?)-v[0-9]")
                for group in catalog["groups"]:
                    for variant in group["variants"]:
                        component = variant["id"].removesuffix("-" + variant["version"])
                        cell = text.split(f"<!-- release:{component} -->")[1].split("<!-- /release -->")[0]
                        self.assertIn(f'[{variant["version"]}]({variant["releaseUrl"]}) · '
                                      f'[{guide}]({variant["guides"][language]})', cell)

    def test_each_package_links_to_its_own_stable_release_and_guide(self):
        for component, new_files, old_files in [
            ("linux-headless", ["x64"], ["ARM64"]),
            ("linux-desktop", ["DEB x64", "RPM x64"], ["DEB ARM64", "RPM ARM64"]),
            ("monitor-linux", ["site ZIP"], ["install.sh"]),
        ]:
            with self.subTest(component=component):
                other = [r for r in self.rows if r["id"] != component]
                stream = "server" if component == "monitor-linux" else "client"
                newer = row(component, stream + "-v1.10.0", new_files)
                older = row(component + "-1.9.9", stream + "-v1.9.9", old_files)
                self.catalog["groups"][0]["variants"] = [older, *other, newer]
                for language, prefix, filename, guide in [
                    ("ru", "Файл ", "README.ru.md", "Инструкция"),
                    ("en", "File ", "README.md", "Guide"),
                ]:
                    text = render_readme((ROOT / filename).read_text(encoding="utf-8"), self.catalog, language)
                    generated = text.split(f"<!-- release:{component} -->")[1].split("<!-- /release -->")[0]
                    self.assertEqual(generated,
                                     f'[1.10.0]({newer["releaseUrl"]}) · [{guide}]({newer["guides"][language]}) '
                                     f'({", ".join(prefix + s for s in new_files)}), '
                                     f'[1.9.9]({older["releaseUrl"]}) · [{guide}]({older["guides"][language]}) '
                                     f'({", ".join(prefix + s for s in old_files)})')

    def test_missing_duplicate_or_unpaired_markers_fail(self):
        original = (ROOT / "README.md").read_text(encoding="utf-8")
        opening = "<!-- release:windows-x64 -->"
        for text in [original.replace(opening, ""), original.replace(opening, opening * 2),
                     original + "<!-- /release -->", original.replace(opening, opening + "|")]:
            with self.assertRaisesRegex(ValueError, "marker"):
                render_readme(text, self.catalog, "en")

    def test_missing_catalog_variant_fails(self):
        self.rows.pop()
        with self.assertRaisesRegex(ValueError, "variant"):
            render_readme((ROOT / "README.md").read_text(encoding="utf-8"), self.catalog, "en")


if __name__ == "__main__":
    unittest.main()
