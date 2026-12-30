"""Verify the staged server/ directory or the release ZIP against the checkout after composer install --no-dev."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import stat
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "server"
EXCLUDED = ("config/config.php", "config/keys", "var", "tests", "phpunit.xml.dist", ".phpunit.cache")
REQUIRED = (
    "LICENSE", "THIRD-PARTY-NOTICES.txt", "composer.json", "composer.lock", "src/App.php",
    "bin/update.php", "bin/migrate.php", "bin/cron.php", "public/index.php", "install.sh",
    "vendor/autoload.php", "vendor/composer/LICENSE", "vendor/composer/installed.json",
    "vendor/phpmailer/phpmailer/LICENSE", "vendor/phpmailer/phpmailer/src/PHPMailer.php",
    "public/assets/vendor/chart.js-LICENSE.md", "public/assets/vendor/kurkle-color-LICENSE.txt",
    "public/assets/vendor/chart.umd.min.js",
    "public/assets/fonts/Roboto-OFL.txt", "public/assets/fonts/RobotoMono-OFL.txt",
    "public/assets/icons-LICENSE.txt", "public/assets/icons.svg",
)


def require(condition, message):
    if not condition:
        raise SystemExit(message)


def package_files(package):
    if package.is_dir():
        files = {}
        for path in package.rglob("*"):
            require(not path.is_symlink(), f"Symbolic link in server package: {path}")
            if path.is_file():
                files[path.relative_to(package).as_posix()] = path.read_bytes()
        return files

    files = {}
    with ZipFile(package) as archive:
        for entry in archive.infolist():
            path = entry.filename
            require(path.startswith("server/") and not stat.S_ISLNK(entry.external_attr >> 16),
                    f"Unexpected ZIP entry: {path}")
            if not entry.is_dir():
                name = path.removeprefix("server/")
                require(name not in files, f"Duplicate ZIP entry: {path}")
                files[name] = archive.read(entry)
    return files


def check(package):
    files = package_files(package)
    sources = {"LICENSE": ROOT / "LICENSE"}
    for path in SERVER.rglob("*"):
        name = path.relative_to(SERVER).as_posix()
        if path.is_file() and not any(name == p or name.startswith(p + "/") for p in EXCLUDED):
            sources[name] = path
    missing = (sources.keys() | set(REQUIRED)) - files.keys()
    extra = files.keys() - sources.keys()
    require(not missing and not extra, f"Missing files: {sorted(missing)}. Unexpected files: {sorted(extra)}.")
    for name in REQUIRED:
        require(files[name], f"Empty file: {name}")
    for name, source in sources.items():
        require(files[name] == source.read_bytes(), f"Packaged file differs from the build: {name}")

    locked = json.loads(files["composer.lock"])["packages"]
    installed = json.loads(files["vendor/composer/installed.json"])
    require(not installed["dev"] and len(locked) == len(installed["packages"]) == 1
            and locked[0]["name"] == "phpmailer/phpmailer"
            and all(locked[0][key] == installed["packages"][0][key] for key in ("name", "version", "source")),
            "The installed production packages differ from composer.lock.")
    mail = locked[0]["version"].removeprefix("v")
    require(f"const VERSION = '{mail}'".encode() in files["vendor/phpmailer/phpmailer/src/PHPMailer.php"],
            "The packaged PHPMailer version differs from composer.lock.")
    versions = re.findall(rb"const VERSION = '([0-9]+\.[0-9]+\.[0-9]+)'", files["src/App.php"])
    require(len(versions) == 1, "Missing or ambiguous panel version.")
    version = versions[0].decode()
    if not package.is_dir():
        require(package.name == f"custos-server-{version}.zip", "ZIP name differs from the packaged panel version.")
        print(f"SHA256 {hashlib.sha256(package.read_bytes()).hexdigest()}  {package.name}")
    print(f"Verified CUSTOS Control Panel {version}, PHPMailer {mail}, licenses and {len(files)} packaged files.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("package", type=Path)
    check(parser.parse_args().package)
