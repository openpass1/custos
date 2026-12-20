"""Run inside two disconnected, disposable containers, with no host services or application credentials."""
import email
import email.policy
import hashlib
import imaplib
import os
import re
from pathlib import Path
import secrets
import socket
import subprocess
import sys
import time
import urllib.request
from contextlib import contextmanager
from email.message import EmailMessage

LAB = Path("/tmp/fixture")
SITE = LAB / "site"
CONFIG = LAB / "config"
MAIL = LAB / "mail"
RECEIPTS = Path("/receipts")
URL = "http://127.0.0.1:18080"


@contextmanager
def serve(command, port):
    # The disposable container kills any workers left behind if the parent exits unexpectedly.
    with subprocess.Popen(command, stdout=subprocess.DEVNULL) as process:
        try:
            for _ in range(150):
                if process.poll() is not None:
                    raise RuntimeError(f"{command[0]} exited during startup")
                try:
                    with socket.create_connection(("127.0.0.1", port), timeout=1):
                        break
                except ConnectionRefusedError:
                    time.sleep(.1)
            else:
                raise TimeoutError(command[0])
            yield
        finally:
            process.terminate()
            try:
                process.wait(timeout=15)
            except subprocess.TimeoutExpired:
                process.kill()
                raise


def sql(script):
    subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--socket=/tmp/fixture/db.sock",
                    "--user=lab"], input=script.encode(), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True)


def initialize():
    # Accounts are synthetic, local to this network namespace and recreated in each container.
    subprocess.run(["mariadb-install-db", "--no-defaults", "--basedir=/usr", "--datadir=/tmp/fixture/db",
                    "--skip-test-db", "--auth-root-authentication-method=socket", "--auth-root-socket-user=lab"],
                   check=True, stdout=subprocess.DEVNULL)


def seed(token):
    sql(f"""
        CREATE USER 'copier'@'127.0.0.1' IDENTIFIED BY 'backup-fixture';
        GRANT SELECT ON mysql.* TO 'copier'@'127.0.0.1';
        GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON shop.* TO 'copier'@'127.0.0.1';
        GRANT SELECT, SHOW VIEW, EVENT, TRIGGER ON mail.* TO 'copier'@'127.0.0.1';
        CREATE TABLE mail.users (username varchar(40) PRIMARY KEY, password varchar(64));
        INSERT INTO mail.users VALUES ('reader', '{{PLAIN}}{token}');
    """)
    SITE.mkdir()
    subprocess.run(["tar", "xzf", "/wordpress.tar.gz", "--strip-components=1", "-C", SITE], check=True)
    (SITE / "wp-config.php").write_text(f"""<?php
define('DB_NAME', 'shop');
define('DB_HOST', '127.0.0.1:14306');
define('DB_USER', 'wp');
define('DB_PASSWORD', 'wp-fixture');
define('DB_CHARSET', 'utf8mb4');
define('DB_COLLATE', '');
define('DISABLE_WP_CRON', true);
define('WP_HTTP_BLOCK_EXTERNAL', true);
define('DISALLOW_FILE_MODS', true);
define('AUTOMATIC_UPDATER_DISABLED', true);
define('UPLOADS', 'wp-content/uploads');
$table_prefix = 'wp_';
if (!defined('ABSPATH')) define('ABSPATH', __DIR__ . '/');
require_once ABSPATH . 'wp-settings.php';
""")
    # Use WordPress itself for schema creation, uploading an attachment and publishing its page.
    subprocess.run(["php", "-d", "sendmail_path=/bin/true"], cwd=SITE, check=True, input=b"""<?php
define('WP_INSTALLING', true);
$_SERVER['HTTP_HOST'] = '127.0.0.1:18080';
$_SERVER['SERVER_PROTOCOL'] = 'HTTP/1.1';
$_SERVER['REQUEST_URI'] = '/';
require_once 'wp-load.php';
require_once ABSPATH . 'wp-admin/includes/upgrade.php';
wp_install('CUSTOS recovery', 'editor', 'lab@example.invalid', false, '', wp_generate_password(40));
update_option('siteurl', 'http://127.0.0.1:18080');
update_option('home', 'http://127.0.0.1:18080');
update_option('permalink_structure', '');
$token = getenv('MARKER');
$upload = wp_upload_bits('evidence.txt', null, 'upload-' . $token);
if ($upload['error']) exit(2);
$attachment = wp_insert_attachment(['post_mime_type'=>'text/plain','post_title'=>'Evidence','post_status'=>'inherit'], $upload['file']);
if (!$attachment || is_wp_error($attachment)) exit(3);
$id = wp_insert_post(['post_type'=>'page','post_title'=>'Recovery','post_content'=>'page-' . $token . ' <a href="' . wp_get_attachment_url($attachment) . '">Evidence</a>', 'post_status'=>'publish']);
if (!$id || is_wp_error($id)) exit(4);
file_put_contents('/receipts/page', (string)$id);
""", env={**os.environ, "MARKER": token})

    CONFIG.mkdir()
    MAIL.mkdir()
    (CONFIG / "dovecot.conf").write_text("""base_dir = /tmp/fixture/run
state_dir = /tmp/fixture/state
log_path = /dev/stderr
protocols = imap
listen = 127.0.0.1
ssl = no
disable_plaintext_auth = no
default_internal_user = lab
default_login_user = lab
default_internal_group = lab
mail_uid = lab
mail_gid = lab
mail_location = maildir:/tmp/fixture/mail
passdb {
  driver = sql
  args = /tmp/fixture/config/dovecot-sql.conf.ext
}
userdb {
  driver = static
  args = uid=lab gid=lab
}
service anvil {
  chroot =
}
service imap-login {
  chroot =
  inet_listener imap {
    port = 11143
  }
  inet_listener imaps {
    port = 0
  }
}
service auth-worker {
  user = lab
}
""")
    (CONFIG / "dovecot-sql.conf.ext").write_text("""driver = mysql
connect = host=127.0.0.1 port=14306 dbname=mail user=mailbox password=mail-fixture
password_query = SELECT username AS user, password FROM users WHERE username = '%u'
""")


def exercise(token, create):
    with serve(["php", "-d", "sendmail_path=/bin/true", "-S", "127.0.0.1:18080", "-t", SITE], 18080):
        page = (RECEIPTS / "page").read_text()
        with urllib.request.urlopen(f"{URL}/?page_id={int(page)}", timeout=15) as response:
            html = response.read().decode()
        match = re.search(r'href="(http://127\.0\.0\.1:18080/wp-content/uploads/[0-9/]*evidence\.txt)"', html)
        if not match or "page-" + token not in html:
            raise RuntimeError("The live WordPress page or its attachment URL is missing")
        with urllib.request.urlopen(match[1], timeout=15) as upload:
            if upload.read() != ("upload-" + token).encode():
                raise RuntimeError("WordPress attachment did not match")
        print("PASS WordPress page and uploaded file via HTTP", flush=True)

    attachment = hashlib.sha256(token.encode()).digest()
    with serve(["dovecot", "-F", "-c", CONFIG / "dovecot.conf"], 11143):
        with imaplib.IMAP4("127.0.0.1", 11143, timeout=15) as client:
            client.login("reader", token)
            if create:
                message = EmailMessage()
                message["Subject"] = "Recovery"
                message["From"] = "sender@example.invalid"
                message["To"] = "reader@example.invalid"
                message.set_content("message-" + token)
                message.add_attachment(attachment, maintype="application", subtype="octet-stream", filename="proof.bin")
                if client.append("INBOX", None, None, message.as_bytes())[0] != "OK":
                    raise RuntimeError("Dovecot APPEND failed")
            if client.select("INBOX", readonly=True) != ("OK", [b"1"]):
                raise RuntimeError("Dovecot mailbox did not contain exactly one message")
            status, data = client.fetch("1", "(BODY.PEEK[])")
            if status != "OK":
                raise RuntimeError("IMAP FETCH failed")
            restored = email.message_from_bytes(data[0][1], policy=email.policy.default)
            if "message-" + token not in restored.get_body().get_content():
                raise RuntimeError("Dovecot message did not match")
            if [part.get_payload(decode=True) for part in restored.iter_attachments()] != [attachment]:
                raise RuntimeError("Dovecot attachment did not match")
            print("PASS Dovecot SQL login, message and attachment via IMAP", flush=True)


def custos(phase):
    subprocess.run(["/dotnet/dotnet", "/tests/Custos.Linux.Tests.dll", "-noColor", "-failSkips",
                    "-method", "Custos.Linux.Tests.ApplicationRestoreLabTests.Transfer_wordpress_and_dovecot_between_disposable_servers"],
                   env={**os.environ, "CUSTOS_APPLICATION_LAB": phase}, check=True)
    # A missing or skipped test must never produce a green run.
    if not (LAB / f"{phase}.passed").is_file():
        raise RuntimeError("CUSTOS application test did not run")


def main():
    if os.geteuid() == 0 or [name for _, name in socket.if_nameindex()] != ["lo"]:
        raise RuntimeError("An unprivileged user with loopback only is required")
    phase = sys.argv[1]
    if phase not in {"backup", "restore"}:
        raise ValueError(phase)
    print(f"Starting {phase} in a clean container", flush=True)
    os.umask(0o077)
    LAB.mkdir()
    initialize()
    with serve(["mariadbd", "--no-defaults", "--datadir=/tmp/fixture/db", "--socket=/tmp/fixture/db.sock",
                "--user=lab", "--port=14306", "--bind-address=127.0.0.1", "--pid-file=/tmp/fixture/db.pid",
                "--skip-name-resolve", "--innodb-buffer-pool-size=32M", "--log-error=/tmp/fixture/db.log"], 14306):
        sql("""
        CREATE DATABASE shop CHARACTER SET utf8mb4;
        CREATE DATABASE mail;
        CREATE USER 'wp'@'127.0.0.1' IDENTIFIED BY 'wp-fixture';
        CREATE USER 'mailbox'@'127.0.0.1' IDENTIFIED BY 'mail-fixture';
        GRANT ALL ON shop.* TO 'wp'@'127.0.0.1';
        GRANT SELECT ON mail.* TO 'mailbox'@'127.0.0.1';
        """)
        if phase == "backup":
            token = secrets.token_hex(16)
            (RECEIPTS / "marker").write_text(token)
            seed(token)
            exercise(token, True)
            if os.environ.get("CUSTOS_SIGNED_PROFILE") != "1":
                subprocess.run(["/dotnet/dotnet", "/tests/Custos.Linux.Tests.dll", "-noColor", "-failSkips",
                                "-class", "Custos.Linux.Tests.ApplicationPresetPanelTests"],
                               env={**os.environ, "CUSTOS_PANEL_PRESET_LAB": "mariadb"}, check=True)
                print("PASS signed panel created the first WordPress backup without a template job", flush=True)
            custos(phase)
            if os.environ.get("CUSTOS_SIGNED_PROFILE") != "1":
                print("PASS WordPress wizard rejected destination drift, changed settings, another database and replay", flush=True)
                print("PASS signed panel refused an unapproved source, replay and access after local revocation", flush=True)
                print("PASS renewed access required explicit review and approval of the same task", flush=True)
            else:
                print("PASS wizard refused a stale signed profile approval after the WordPress database changed", flush=True)
            print("PASS both damaged copies refused after removing the upload or dovecot.conf", flush=True)
        else:
            token = (RECEIPTS / "marker").read_text()
            custos(phase)
            print("PASS fresh CLI restore matched both verified sets and refused cross-folder run IDs", flush=True)
            # Only import application data. This socket account cannot create users or change global grants.
            sql("""
            CREATE USER 'loader'@'localhost';
            GRANT ALL ON shop.* TO 'loader'@'localhost';
            GRANT ALL ON mail.* TO 'loader'@'localhost';
            """)
            for database in ("shop", "mail"):
                with (LAB / f"{database}.sql").open("rb") as dump:
                    # A failed import can echo application SQL and credentials into the job log.
                    subprocess.run(["mariadb", "--no-defaults", "--protocol=SOCKET", "--binary-mode",
                                    "--socket=/tmp/fixture/db.sock", "--user=loader", database],
                                   stdin=dump, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, check=True)
            exercise(token, False)
            if os.environ.get("CUSTOS_SIGNED_PROFILE") == "1":
                print("PASS signed WordPress profile restored on a clean server without the profile", flush=True)


if __name__ == "__main__":
    main()
