#!/usr/bin/env python3
"""Sign the exact bytes of a reviewed CUSTOS application profile with OpenSSL."""

import argparse
import base64
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile


# DER SubjectPublicKeyInfo for id-ecPublicKey, prime256v1, uncompressed X and Y.
P256 = bytes.fromhex("3059301306072a8648ce3d020106082a8648ce3d03010703420004")
MAX_PROFILE = 64 * 1024
MAX_PACKAGE = 96 * 1024


def unique_fields(pairs):
    fields = dict(pairs)
    if len(fields) != len(pairs):
        raise ValueError
    return fields


def invalid_number(_):
    raise ValueError


def read_profile(path):
    with path.open("rb") as source:
        raw = source.read(MAX_PROFILE + 1)
    if not raw or len(raw) > MAX_PROFILE:
        raise SystemExit("Размер профиля должен быть от 1 до 65 536 байт.")
    try:
        doc = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_fields, parse_constant=invalid_number)
        if (not isinstance(doc, dict) or set(doc) != {"schema", "id", "revision", "name", "operations", "restore"}
                or type(doc["schema"]) is not int or doc["schema"] != 1
                or type(doc["revision"]) is not int or not 1 <= doc["revision"] <= 2147483647):
            raise ValueError
    except (ValueError, RecursionError):
        raise SystemExit("Проверьте JSON профиля командой custos profile validate.") from None
    return raw


def openssl(*args):
    # OpenSSL prompts for encrypted keys on the controlling terminal. Never pass a
    # password through Python, its arguments, the environment or the profile stream.
    return subprocess.run(["openssl", *args], check=True, stdin=subprocess.DEVNULL,
                          stdout=subprocess.PIPE, stderr=subprocess.DEVNULL).stdout


def encode(binary):
    return base64.b64encode(binary).decode("ascii")


def sign(path, key):
    raw = read_profile(path)
    key = key.resolve(strict=True)
    if not key.is_file() or any((folder / ".git/HEAD").is_file() or (folder / ".git").is_file()
                                for folder in key.parents):
        raise SystemExit("Укажите файл закрытого ключа за пределами репозитория.")
    public = openssl("pkey", "-in", key, "-pubout", "-outform", "DER")
    if len(public) != len(P256) + 64 or not public.startswith(P256):
        raise SystemExit("Нужен ключ ECDSA P-256 с именованной кривой и несжатой точкой.")

    # Read the source once. Both OpenSSL calls and the package use those same bytes.
    with tempfile.TemporaryDirectory() as folder:
        source = Path(folder) / "profile.json"
        pub = Path(folder) / "public.der"
        sig = Path(folder) / "signature.der"
        source.write_bytes(raw)
        pub.write_bytes(public)
        signature = openssl("dgst", "-sha256", "-sign", key, source)
        if not 8 <= len(signature) <= 72:
            raise SystemExit("Неверный размер подписи P-256.")
        sig.write_bytes(signature)
        openssl("dgst", "-sha256", "-keyform", "DER", "-verify", pub, "-signature", sig, source)

    package = json.dumps({"schema": 1, "key": encode(public), "profile": encode(raw),
                          "signature": encode(signature)}, separators=(",", ":")).encode("ascii")
    if len(package) > MAX_PACKAGE:
        raise SystemExit("Размер пакета превышает 96 КиБ.")
    sys.stdout.buffer.write(package)
    sys.stdout.buffer.flush()
    print(hashlib.sha256(public).hexdigest().upper(), file=sys.stderr)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description="Подписать проверенный профиль CUSTOS.")
    parser.add_argument("--key", type=Path, required=True, help="Путь к закрытому ключу P-256")
    parser.add_argument("profile", type=Path, help="Исходный JSON профиля")
    args = parser.parse_args()
    try:
        sign(args.profile, args.key)
    except subprocess.CalledProcessError:
        sys.exit("OpenSSL не смог прочитать ключ, создать или проверить подпись.")
    except OSError:
        sys.exit("Проверьте доступ к файлам, временному каталогу и программе openssl.")
