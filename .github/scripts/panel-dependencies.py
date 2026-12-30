"""Check the panel's source pins. Use --offline for local checks without Composer or network access."""
import argparse
import hashlib
from http.client import HTTPException
import json
import os
from pathlib import Path
import re
import subprocess
from time import sleep
from urllib.request import urlopen


ROOT = Path(__file__).resolve().parents[2]
SERVER = ROOT / "server"
WINDOWS = ROOT / "packaging/windows-monitor"
VENDOR = SERVER / "public/assets/vendor"
# SHA-256 of package/dist/chart.umd.js in the official chart.js 4.6.4 npm tarball.
CHART_SHA256 = "00b420295b61f4b3828c7fa0cce0498028597240923b3576d34242ae5a752fb4"
# LICENSE.md in chart.js 4.6.4 and LICENSE in its bundled @kurkle/color 0.6.6, from the npm tarballs.
LICENSE_SHA256 = {
    "chart.js-LICENSE.md": "41a84aa2caba645f966a18d9c2056b73e6d3a81d80bc0046bc0011a2634d4cce",
    "kurkle-color-LICENSE.txt": "89ba0032731489153d552db918b727feb05128cf9eca20092875a9ad14147671",
}
VERSION = r"[0-9]+\.[0-9]+\.[0-9]+"
MAILER = "phpmailer/phpmailer"


def report(text, level=""):
    print(f"::{level}::{text}" if level else text, flush=True)
    if path := os.getenv("GITHUB_STEP_SUMMARY"):
        with open(path, "a", encoding="utf-8") as summary:
            print(f"- **{level or 'OK'}** {text}", file=summary)


def require(condition, message):
    if not condition:
        raise ValueError(message)


def match(path, pattern):
    values = re.findall(pattern, path.read_text(encoding="utf-8"), re.MULTILINE)
    require(len(values) == 1, f"Check the pin in {path.name}.")
    return values[0]


def pins():
    manifest = json.loads((SERVER / "composer.json").read_text(encoding="utf-8"))
    packages = json.loads((SERVER / "composer.lock").read_text(encoding="utf-8"))["packages"]
    require(MAILER in manifest["require"] and [p["name"] for p in packages] == [MAILER],
            "Production packages changed. Review the shipped inventory and extend these checks.")
    package = packages[0]
    mail = package["version"].removeprefix("v")
    ref = package["source"]["reference"]
    require(re.fullmatch(VERSION, mail) and re.fullmatch("[0-9a-f]{40}", ref)
            and package["source"]["url"] == "https://github.com/PHPMailer/PHPMailer.git"
            and package["dist"]["reference"] == ref
            and package["dist"]["url"] == f"https://api.github.com/repos/PHPMailer/PHPMailer/zipball/{ref}",
            "Review PHPMailer version and source in composer.lock.")

    chart_file = VENDOR / "chart.umd.min.js"
    require(list(VENDOR.rglob("*.js")) == [chart_file],
            "Bundled JavaScript changed. Review public/assets/vendor and extend these checks.")
    chart = match(chart_file, rf"^ \* Chart\.js v({VERSION})$")
    color = match(chart_file, rf"^ \* @kurkle/color v({VERSION})$")
    require(hashlib.sha256(chart_file.read_bytes()).hexdigest() == CHART_SHA256,
            "Chart.js bytes changed. Verify dist/chart.umd.js from npm before updating CHART_SHA256.")
    for name, digest in LICENSE_SHA256.items():
        require(hashlib.sha256((VENDOR / name).read_bytes()).hexdigest() == digest,
                f"Verify {name} against the npm tarball before updating LICENSE_SHA256.")
    require(match(VENDOR / "README.md", rf"^\| chart\.umd\.min\.js \|[^|]*\| ({VERSION}) ") == chart,
            "Update vendor/README.md.")
    require(match(VENDOR / "README.md", rf"^\|[^|]*\| \[@kurkle/color\][^|]*\| ({VERSION}) ") == color,
            "Update @kurkle/color in vendor/README.md.")
    notices = SERVER / "THIRD-PARTY-NOTICES.txt"
    for name, version in (("PHPMailer", mail), ("Chart.js", chart), ("@kurkle/color", color)):
        require(match(notices, rf"^{re.escape(name)} ({VERSION})$") == version,
                f"Update {name} in {notices.name}.")

    build = WINDOWS / "build.ps1"
    php = match(build, rf"^ +\$phpFile = 'php-({VERSION})-Win32-vs17-x64\.zip'$")
    digest = match(build, r"^ +\$phpHash = '([0-9A-Fa-f]{64})'$").lower()
    require(f"PHP {php} Thread Safe" in (WINDOWS / "README.md").read_text(encoding="utf-8"),
            "Update the PHP version in packaging/windows-monitor/README.md.")
    major, minor, patch = map(int, php.split("."))
    check = match(WINDOWS / "smoke-check.php", r"PHP_VERSION_ID < ([0-9]+) \|\| !PHP_ZTS")
    require(int(check) == major * 10000 + minor * 100 + patch,
            "Update the PHP version and thread-safety check in smoke-check.php.")
    return mail, ref, chart, php, digest


def release_line(version, mail, chart, php):
    """Keep the one-line inventory in sync with Releases::panelComponents()."""
    require(match(SERVER / "src/App.php", rf"^ +public const VERSION = '({VERSION})';$") == version,
            "The release version differs from the control panel version.")
    require(all(re.fullmatch(r"[0-9]{1,6}(?:\.[0-9]{1,6}){2}", v) for v in (version, mail, chart, php)),
            "Invalid version in the panel inventory.")
    return f"CUSTOS Panel {version} — PHPMailer {mail}, Chart.js {chart}, PHP {php} (Windows)."


def fetch(url):
    for attempt in range(2):
        try:
            with urlopen(url, timeout=15) as response:
                return json.load(response)
        except (OSError, HTTPException):
            if attempt:
                raise
            sleep(2)


def mailer_release(version, ref):
    releases = fetch("https://repo.packagist.org/p2/phpmailer/phpmailer.json")["packages"][MAILER]
    stable = {p["version"].removeprefix("v"): p for p in releases if re.fullmatch("v?" + VERSION, p["version"])}
    if stable[version]["source"]["reference"] != ref:
        raise RuntimeError("PHPMailer commit differs from Packagist. Review composer.lock.")
    return max(stable, key=version_key)


def php_release(version, digest):
    branch = version.rsplit(".", 1)[0]
    release = fetch("https://downloads.php.net/~windows/releases/releases.json")[branch]
    latest = release["version"]
    archive = release["ts-vs17-x64"]["zip"]
    require(latest.rsplit(".", 1)[0] == branch and archive["path"] == f"php-{latest}-Win32-vs17-x64.zip"
            and re.fullmatch("[a-fA-F0-9]{64}", archive["sha256"]), "Missing Windows TS x64 ZIP.")
    if latest == version and archive["sha256"].lower() != digest:
        raise RuntimeError("Windows PHP SHA-256 differs from php.net. Verify the ZIP and review build.ps1.")
    return latest


def version_key(version):
    require(re.fullmatch(VERSION, version), "Expected a stable version.")
    return tuple(map(int, version.split(".")))


def audit(production):
    command = ["composer", "--no-plugins", "--no-scripts", "--no-cache", "--no-interaction",
               "audit", "--locked", "--format=json"]
    if production:
        command.append("--no-dev")
    result = subprocess.run(command, cwd=SERVER, stdout=subprocess.PIPE, timeout=60)
    data = json.loads(result.stdout)
    if data["advisories"] or data.get("abandoned"):
        print(json.dumps(data, ensure_ascii=True))
        raise RuntimeError("Composer reported advisories or abandoned packages. Review the audit log and update the lock.")
    result.check_returncode()
    report("Composer audit passed " + ("for production." if production else "including development tools."))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--offline", action="store_true")
    mode.add_argument("--release-line", metavar="VERSION", help="Print the verified inventory for the release notes offline.")
    args = parser.parse_args()
    try:
        mail, ref, chart, php, digest = pins()
        if args.release_line is not None:
            print(release_line(args.release_line, mail, chart, php))
            return 0
    except (OSError, AttributeError, KeyError, TypeError, ValueError) as error:
        report(f"Invalid panel pins. {error}", "error")
        return 1
    report(f"Source pins verified. PHPMailer {mail}, Chart.js {chart}, Windows PHP {php} TS x64.")
    if args.offline:
        return 0

    checks = [
        ("PHPMailer / Packagist", mail, lambda: mailer_release(mail, ref), "Review the Composer update and test mail."),
        ("Chart.js / npm", chart, lambda: fetch("https://registry.npmjs.org/chart.js/latest")["version"],
         "Verify the npm bundle, update its checksum and test charts."),
        ("PHP / Windows", php, lambda: php_release(php, digest), "Review the TS x64 ZIP and SHA-256 and test Setup."),
        ("Composer production", None, lambda: audit(True), ""),
        ("Composer including development", None, lambda: audit(False), ""),
    ]
    failed = False
    for name, current, check, action in checks:
        try:
            latest = check()
            if current is None:
                continue
            require(version_key(latest) >= version_key(current), "Stale upstream metadata.")
            if latest != current:
                report(f"{name} {current} → {latest}. {action}", "warning")
            else:
                report(f"{name} {current} matches the current stable release.")
        except RuntimeError as error:
            report(f"{name}. {error}", "error")
            failed = True
        except (OSError, HTTPException, AttributeError, KeyError, TypeError, ValueError,
                subprocess.SubprocessError) as error:
            # A missed scheduled or manual check must be visible. A feed outage must not block a PR.
            strict = os.getenv("GITHUB_EVENT_NAME") not in ("pull_request", "push")
            report(f"{name} check incomplete ({type(error).__name__}). Check the source and rerun before release.",
                   "error" if strict else "warning")
            failed |= strict
    return int(failed)


if __name__ == "__main__":
    raise SystemExit(main())
