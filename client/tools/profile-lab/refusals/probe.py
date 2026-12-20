"""Run inside the unprivileged application image. No server, worker or SQL connection."""
import base64
import os
from pathlib import Path
import sys

phase = sys.argv[1]
secret = os.environ.pop("LAB_SECRET")
assert os.geteuid() != 0
if phase == "odoo":
    import odoo.init
    from odoo import release, sql_db, tools

    assert release.version_info[0] == 19
    original = Path(os.environ["ODOO_RC"]).read_text()
    assert "[options]" in original and "db_engine" not in original
    # Add only native deployment options to the image's own file. PostgreSQL is implicit.
    config = Path("/tmp/odoo.conf")
    config.write_text(original + "\ndb_host = db\ndb_port = 15432\ndb_name = tickets\n"
                      + "db_user = app\ndb_password = " + secret + "\n")
    tools.config.parse_config(["-c", str(config)], setup_logging=False)
    assert "db_engine" not in tools.config.options_index
    assert tools.config["db_name"] == ["tickets"]
    name, params = sql_db.connection_info_for(tools.config["db_name"][0])
    assert name == "tickets" and params["host"] == "db" and int(params["port"]) == 15432
    assert params["password"] == secret
else:
    # The upstream env file contains no PAPERLESS_DB* settings. Only the Compose
    # webserver environment supplies DBHOST, so the very same image switches engines.
    config = Path("/tmp/docker-compose.env")
    config.write_bytes(base64.b64decode(os.environ.pop("LAB_ENV_FILE"), validate=True))
    os.environ["PAPERLESS_CONFIGURATION_PATH"] = str(config)
    os.environ["PAPERLESS_SECRET_KEY"] = secret
    from paperless import settings

    assert settings.SECRET_KEY == secret
    db = settings.DATABASES["default"]
    if phase == "paperless-file":
        assert db["ENGINE"] == "django.db.backends.sqlite3"
    else:
        assert phase == "paperless-compose"
        assert db["ENGINE"] == "django.db.backends.postgresql" and db["HOST"] == "db"
        assert db["NAME"] == "paperless" and "PORT" not in db
print("PASS")
