"""Exercise the application ORM and File API in an unmodified ERPNext image."""

import hashlib
import json
import os
from pathlib import Path
import secrets
import socket
import sys

import frappe
import pymysql


SITE = Path("/work/site")
DATABASE = {"db_type": "mariadb", "db_host": "127.0.0.1", "db_port": 14306, "db_name": "custoslab"}
TOKEN = os.environ["LAB_TOKEN"]
TAG = hashlib.sha256(TOKEN.encode()).hexdigest()[:16]
PARENT = "Equipment " + TAG
CHILD = "Monitors " + TAG


def install():
    from frappe.installer import _new_site

    if any(SITE.iterdir()):
        raise RuntimeError("The seed site must be empty")
    # The harness creates a blank database and a restricted site account. The
    # native installer must bootstrap that database without dropping/recreating it.
    password = "Lab-Db-1-local"
    with pymysql.connect(host=DATABASE["db_host"], port=DATABASE["db_port"], database=DATABASE["db_name"],
                         user=DATABASE["db_name"], password=password) as connection:
        with connection.cursor() as cursor:
            cursor.execute("SHOW TABLES")
            if cursor.fetchone():
                raise RuntimeError("The seed database must be empty")

    frappe.init(site="site", new_site=True)
    try:
        _new_site(site="site", **DATABASE, db_password=password, setup_db=False,
                  force=True, admin_password=secrets.token_urlsafe(24), install_apps=["erpnext"])
    finally:
        frappe.destroy()


def attachments():
    for private, label in ((0, "public"), (1, "private")):
        name = f"manual-{label}-{TAG}.txt"
        content = f"ERPNext\n{CHILD}\n{label}\n{TOKEN}\n".encode()
        yield private, name, content


def seed():
    from frappe.utils.nestedset import get_root_of

    root = get_root_of("Item Group")
    for name, parent, group in [(PARENT, root, 1), (CHILD, PARENT, 0)]:
        frappe.get_doc({"doctype": "Item Group", "item_group_name": name,
                        "parent_item_group": parent, "is_group": group}).insert()
    for private, name, content in attachments():
        # File.before_insert writes the bytes and creates the attachment link.
        frappe.get_doc({"doctype": "File", "file_name": name, "content": content,
                        "attached_to_doctype": "Item Group", "attached_to_name": CHILD,
                        "is_private": private}).insert()
    frappe.db.commit()


def verify():
    import erpnext

    if erpnext.__version__ != "15.96.0" or "erpnext" not in frappe.get_installed_apps():
        raise RuntimeError("Unexpected ERPNext version or missing installation")
    parent = frappe.get_doc("Item Group", PARENT)
    child = frappe.get_doc("Item Group", CHILD)
    if (child.parent_item_group != parent.name or not parent.is_group or child.is_group
            or not parent.lft < child.lft < child.rgt < parent.rgt):
        raise RuntimeError("Broken item group hierarchy")
    files = frappe.get_all("File", filters={"attached_to_doctype": "Item Group", "attached_to_name": child.name},
                           pluck="name")
    if len(files) != 2:
        raise RuntimeError("Expected two linked attachments")
    documents = [frappe.get_doc("File", key) for key in files]
    for private, name, expected in attachments():
        doc, = [item for item in documents if item.file_name == name]
        path = SITE / ("private" if private else "public") / "files" / name
        url = ("/private/files/" if private else "/files/") + name
        if doc.is_private != private or doc.file_url != url or Path(doc.get_full_path()).resolve() != path:
            raise RuntimeError("Wrong attachment visibility or path")
        data = doc.get_content()
        if isinstance(data, str):
            data = data.encode()
        if doc.file_size != len(expected) or hashlib.sha256(data).digest() != hashlib.sha256(expected).digest():
            raise RuntimeError("Attachment SHA-256 or size mismatch")
    backups = SITE / "private/backups"
    if backups.exists() and any(backups.iterdir()):
        raise RuntimeError("Nested application backups are outside this fixture")
    print(f"PASS ERPNext {erpnext.__version__} / Frappe {frappe.__version__} {sys.argv[1]}, "
          "item group hierarchy, public and private File links, paths, SHA-256")


def main(phase):
    if phase not in {"seed", "verify"} or os.geteuid() != 1000 or [n for _, n in socket.if_nameindex()] != ["lo"]:
        raise RuntimeError("Requires the isolated application lab")
    if not SITE.is_dir() or SITE.is_symlink():
        raise RuntimeError("Missing site directory")
    # Only the disposable bench points to the site. No symlink in the backed-up volume.
    Path("site").symlink_to(SITE, target_is_directory=True)
    if phase == "seed":
        install()
    else:
        for folder in ("locks", "logs"):
            (SITE / folder).mkdir(exist_ok=True)

    # Read, never patch, the exact native JSON that the signed profile must parse.
    config = json.loads((SITE / "site_config.json").read_bytes())
    if type(config.get("db_port")) is not int or any(config.get(k) != v for k, v in DATABASE.items()):
        raise RuntimeError("Unexpected native Frappe database settings")
    frappe.init(site="site")
    try:
        frappe.connect()
        if phase == "seed":
            seed()
        verify()
    finally:
        frappe.destroy()


main(sys.argv[1])
