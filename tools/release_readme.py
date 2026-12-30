"""Render the stable release links embedded in the two product READMEs."""

import re


COMPONENTS = {
    "windows-x64", "windows-legacy", "macos-universal", "linux-desktop",
    "linux-headless", "monitor-linux", "monitor-windows",
}
# A replacement may not cross a Markdown table column, a newline or another marker.
CELL = re.compile(r"<!-- release:([a-z0-9-]+) -->[^|\r\n<]*<!-- /release -->")


def render_readme(text: str, catalog: dict, language: str) -> str:
    """Update each marked version and its guide from the schema v1 catalog."""
    if language not in {"ru", "en"}:
        raise ValueError(f"Unknown README language: {language}")
    if catalog.get("schemaVersion") != 1:
        raise ValueError("Unsupported release catalog schema")

    markers = CELL.findall(text)
    if (set(markers) != COMPONENTS or len(markers) != len(COMPONENTS)
            or text.count("<!-- release:") != len(markers)
            or text.count("<!-- /release -->") != len(markers)):
        raise ValueError("Expected exactly one complete README release marker per component")

    variants = {component: [] for component in COMPONENTS}
    for group in catalog["groups"]:
        for row in group["variants"]:
            # When packages ship separately, subsequent rows carry the version suffix.
            version = row["version"]
            component = row["id"].removesuffix("-" + version)
            if component in variants:
                if not re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) or not row["files"]:
                    raise ValueError(f"Missing stable version or assets for {component}")
                variants[component].append(row)

    guide = "Инструкция" if language == "ru" else "Guide"

    def render_cell(match):
        component = match[1]
        rows = variants[component]
        if not rows:
            raise ValueError(f"Missing release catalog variant for {component}")
        links = []
        for row in sorted(rows, key=lambda row: tuple(map(int, row["version"].split("."))), reverse=True):
            link = f'[{row["version"]}]({row["releaseUrl"]})'
            link += f' · [{guide}]({row["guides"][language]})'
            if len(rows) > 1:
                assets = ", ".join(file["label"][language] for file in row["files"])
                link += f" ({assets})"
            links.append(link)
        return f'<!-- release:{component} -->{", ".join(links)}<!-- /release -->'

    return CELL.sub(render_cell, text)
