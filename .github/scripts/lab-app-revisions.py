"""Two revisions of the same offline WordPress site and Dovecot mailbox."""
import imaplib
import os
import re
import stat
import subprocess

from apps import CONFIG, MAIL, RECEIPTS, SITE, exercise, seed, serve, sql


def _check_token(token):
    if not isinstance(token, str) or not re.fullmatch("[0-9a-f]{32}", token):
        raise ValueError("Invalid fixture marker")


def _replace(previous, token):
    # Keep the page ID, attachment URL and mailbox. A mixture of SQL and files
    # from different dates must fail even though all paths remain valid.
    page = int((RECEIPTS / "page").read_text())
    upload, = (SITE / "wp-content/uploads").rglob("evidence.txt")
    if upload.read_bytes() != ("upload-" + previous).encode():
        raise RuntimeError("Unexpected original WordPress upload")

    with serve(["dovecot", "-F", "-c", CONFIG / "dovecot.conf"], 11143):
        with imaplib.IMAP4("127.0.0.1", 11143, timeout=15) as client:
            client.login("reader", previous)
            if client.select("INBOX") != ("OK", [b"1"]):
                raise RuntimeError("Expected one original message")
            if client.store("1", "+FLAGS.SILENT", r"(\Deleted)")[0] != "OK" or client.expunge()[0] != "OK":
                raise RuntimeError("Could not remove the original message")

    sql(f"""
        UPDATE shop.wp_posts SET post_content=REPLACE(post_content, 'page-{previous}', 'page-{token}')
        WHERE ID={page} AND post_type='page' AND post_status='publish';
        UPDATE mail.users SET password='{{PLAIN}}{token}'
        WHERE username='reader' AND BINARY password='{{PLAIN}}{previous}';
    """)
    upload.write_bytes(("upload-" + token).encode())


def _check_grants(user, password, expected, statement):
    # Connect without a default database so a login failure cannot stand in for a table denial.
    query = "SELECT CURRENT_USER(), (SELECT COUNT(*) FROM information_schema.APPLICABLE_ROLES); SHOW GRANTS;\n"
    result = subprocess.run(["mariadb", "--no-defaults", "--protocol=TCP", "--host=127.0.0.1", "--port=14306",
                             "--user=" + user, "--batch", "--skip-column-names", "--local-infile=0"],
                            input=query + statement, text=True, capture_output=True,
                            env={**os.environ, "MYSQL_PWD": password}, timeout=15)
    # Never include the raw grant rows (which can contain password hashes) in a failure message.
    rows = result.stdout.splitlines()
    if not rows or rows[0] != user + "@127.0.0.1\t0":
        raise RuntimeError(f"Unexpected MariaDB identity or roles for {user}")
    principal = f"`{user}`@`127.0.0.1`"
    grants = {line.partition(" IDENTIFIED BY PASSWORD ")[0] for line in rows[1:]}
    if (len(rows) != 3 or grants != {f"GRANT USAGE ON *.* TO {principal}", f"GRANT {expected} TO {principal}"}
            or any("WITH GRANT OPTION" in line for line in rows[1:])):
        raise RuntimeError(f"Unexpected MariaDB privileges for {user}")
    if not result.returncode or not re.search(r"^ERROR 1142 \(42000\)[ :]", result.stderr, re.MULTILINE):
        raise RuntimeError(f"Expected MariaDB table access denial for {user}")


def check_files(*roots, source=False):
    for root in roots:
        for path in (root, *root.rglob("*")):
            info = path.lstat()
            if not (stat.S_ISREG(info.st_mode) or stat.S_ISDIR(info.st_mode)):
                raise RuntimeError(f"Unexpected application file type at {path}")
            # Dovecot creates this empty, read-only marker inside the private source maildir.
            marker = (source and path.parent == MAIL and re.fullmatch(r"dovecot-uidvalidity\.[0-9a-f]+", path.name)
                      and stat.S_ISREG(info.st_mode) and not info.st_size and stat.S_IMODE(info.st_mode) == 0o444)
            if (info.st_uid, info.st_gid) != (os.geteuid(), os.getegid()) or (info.st_mode & 0o7077 and not marker):
                raise RuntimeError(f"Unexpected owner or permissions at {path}")


def _check_access():
    _check_grants("wp", "wp-fixture", "ALL PRIVILEGES ON `shop`.*", "SELECT username FROM mail.users LIMIT 0")
    _check_grants("mailbox", "mail-fixture", "SELECT ON `mail`.*", "SELECT ID FROM shop.wp_posts LIMIT 0")
    _check_grants("mailbox", "mail-fixture", "SELECT ON `mail`.*", "DELETE FROM mail.users WHERE 1=0")
    print("PASS private files, expected owners and SQL roles, cross-database reads and mailbox write denied", flush=True)


def prepare(token, previous=None):
    _check_token(token)
    if previous is None:
        seed(token)
    else:
        _check_token(previous)
        if token == previous:
            raise ValueError("Expected a new fixture marker")
        _replace(previous, token)
    # APPEND one message with this revision's body and binary attachment, then
    # stop both services before the caller fingerprints the source and backs it up.
    exercise(token, create=True)
    check_files(SITE, CONFIG, MAIL, source=True)
    _check_access()


def verify(token):
    # The caller compares the restored files first. IMAP may update index files.
    _check_token(token)
    _check_access()
    exercise(token, create=False)
