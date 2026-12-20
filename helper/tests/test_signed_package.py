"""Offline-only checks. No privilege, installation, service, network or uploaded signing key."""
import base64
import hashlib
import io
import json
import os
from pathlib import Path
import runpy
import subprocess
import tarfile
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parents[1] / 'v2'
code = runpy.run_path(str(HERE / 'install.py'))
package = runpy.run_path(str(HERE / 'package.py'))['package']
VERSION = '2.0.0'


class SelectionTests(unittest.TestCase):
    def test_sqlite_installs_only_the_confirmed_order_and_no_destination(self):
        check = code['check_policy']
        paths = ['/site/Проект A/data.db', '/site/Проект B/data.db']
        encoded = base64.b64encode(('CUSTOS-SCOPE-2\n1\n/site\n0\nsqlite\n0\n' + '\n'.join(paths)).encode())
        scope = {'Roots': ['/site'], 'Excludes': [], 'Engine': 'sqlite', 'Port': 0, 'Databases': paths}
        policy = {'Root': '/site', 'Scope': scope, 'DatabaseIds': ['a' * 64, 'b' * 64]}
        check(json.dumps(policy), encoded)
        for changes in [{'Port': 3306}, {'Engine': 'mysql'}, {'Databases': paths[::-1]},
                        {'Databases': [paths[0], '/else/data.db']}, {'Destination': '/else'}]:
            with self.subTest(changes=changes), self.assertRaises(SystemExit):
                check(json.dumps({**policy, 'Scope': {**scope, **changes}}), encoded)

    def test_exact_sources_only(self):
        check = code['check_policy']
        encoded = base64.b64encode('CUSTOS-SCOPE-2\n2\n/site\n/conf\n1\n/site/*/cache\npostgresql\n5432\nshop\nСклад'.encode())
        scope = {'Roots': ['/site', '/conf'], 'Excludes': ['/site/*/cache'],
                 'Engine': 'postgresql', 'Port': 5432, 'Databases': ['shop', 'Склад']}
        policy = {'Root': '/site', 'Scope': scope, 'DatabaseIds': ['a' * 64, 'b' * 64]}
        check(json.dumps(policy), encoded)
        for changes in [{'Roots': ['/site']}, {'Excludes': []}, {'Port': 5433}, {'Engine': 'mysql'},
                        {'Databases': ['shop', 'other']}, {'Databases': ['shop']}, {'Destination': '/other'}]:
            with self.subTest(changes=changes), self.assertRaises(SystemExit):
                check(json.dumps({**policy, 'Scope': {**scope, **changes}}), encoded)
        for ids in [[], ['c' * 64], ['a' * 64, 'a' * 64], ['b' * 64, 'c' * 63]]:
            with self.subTest(ids=ids), self.assertRaises(SystemExit):
                check(json.dumps({**policy, 'DatabaseIds': ids}), encoded)
        single = base64.b64encode(b'/site')
        check(json.dumps({'Root': '/site'}), single)
        with self.assertRaises(SystemExit):
            check(json.dumps(policy), single)


class SignedPackageTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.addCleanup(os.chdir, Path.cwd())
        self.root = Path(temp.name)
        os.chdir(self.root)
        self.key = self.root / 'test.pem'
        subprocess.run(['/usr/bin/openssl', 'genpkey', '-algorithm', 'Ed25519', '-out', self.key], check=True)
        self.pin = self.make_package(62)
        self.prefix = f'custos-helper-{VERSION}-linux-x64.'

    def make_package(self, cpu):
        # Only the ELF identification is needed. This is not executable code.
        binary = self.root / 'sample'
        binary.write_bytes(b'\x7fELF\x02\x01' + bytes(12) + cpu.to_bytes(2, 'little'))
        return package(binary, self.key, VERSION, self.root)

    def verify(self, arch='x64', pin=None, release=VERSION, mode='offline'):
        with tempfile.TemporaryDirectory(dir=self.root) as name:
            folder = Path(name)
            archive, state = code['verified'](folder, pin or self.pin, release, arch, mode)
            code['unpack'](folder, archive, arch)
            self.assertEqual(state[1], self.pin)
            self.assertEqual(state[2], hashlib.sha256(archive.read_bytes()).hexdigest())
            self.assertEqual(archive.stat().st_size, int(archive.with_suffix('.meta').read_bytes().splitlines()[3]))
            self.assertEqual((folder / 'custos-helper').read_bytes(), (self.root / 'sample').read_bytes())
            for unit in (code['SERVICE'], code['TIMER']):
                self.assertEqual((folder / unit).read_bytes(), (HERE.parent / 'systemd' / unit).read_bytes())

    def test_both_elf_architectures_and_offline_mode(self):
        with patch('urllib.request.build_opener', side_effect=AssertionError('unexpected network')):
            self.verify()
            self.assertEqual(self.pin, self.make_package(183))
            self.verify('arm64')

    def test_downloads_only_the_four_expected_assets_through_verified_https(self):
        base = f'https://github.com/openpass1/custos/releases/download/helper-v{VERSION}/'
        fetched = []

        def fixture(url, timeout):
            self.assertTrue(url.startswith(base))
            self.assertGreater(timeout, 0)
            fetched.append(url[len(base):])
            return io.BytesIO(Path(fetched[-1]).read_bytes())

        with patch('urllib.request.build_opener') as opener:
            opener.return_value.open.side_effect = fixture
            self.verify(mode='github')
        self.assertEqual(fetched, [self.prefix + ext for ext in ('pub', 'meta', 'sig', 'tar')])
        handler = code['ReleaseRedirect']()
        for bad in ('http://github.com/a', 'https://github.com.invalid', 'https://github.com@other.invalid/'):
            with self.assertRaises(SystemExit):
                handler.redirect_request(None, None, 302, '', {}, bad)

    def test_pin_signature_metadata_and_archive_checked_before_parsing_tar(self):
        with patch('tarfile.open', side_effect=AssertionError('unverified archive opened')):
            with self.assertRaises(SystemExit):
                self.verify(pin='0' * 64)
            for ext in ('pub', 'meta', 'sig', 'tar'):
                asset = Path(self.prefix + ext)
                original = asset.read_bytes()
                for bad in (original + b'x', original[:-1], bytes([original[0] ^ 1]) + original[1:]):
                    asset.write_bytes(bad)
                    with self.assertRaises(SystemExit):
                        self.verify()
                asset.write_bytes(original)

    def test_refuse_symlink_offline_and_signed_file_with_incorrect_arch_or_release(self):
        for ext in ('meta', 'pub', 'sig', 'tar'):
            original = Path(self.prefix + ext)
            Path(self.prefix.replace('x64', 'arm64') + ext).write_bytes(original.read_bytes())
            Path(self.prefix.replace(VERSION, '2.0.1') + ext).write_bytes(original.read_bytes())
        with self.assertRaises(SystemExit):
            self.verify('arm64')
        with self.assertRaises(SystemExit):
            self.verify(release='2.0.1')
        archive = Path(self.prefix + 'tar')
        archive.rename('moved')
        archive.symlink_to('moved')
        with self.assertRaises(OSError):
            self.verify()

    def test_safe_members_even_for_a_signed_malformed_archive(self):
        for member, kind in (('../outside', tarfile.REGTYPE), ('custos-helper', tarfile.SYMTYPE),
                             ('other', tarfile.REGTYPE), ('custos-helper', tarfile.LNKTYPE)):
            archive = self.root / 'bad.tar'
            with tarfile.open(archive, 'w:') as tar:
                info = tarfile.TarInfo(member)
                info.type = kind
                info.linkname = '../outside' if kind != tarfile.REGTYPE else ''
                info.size = 1
                tar.addfile(info, io.BytesIO(b'x'))
            with tempfile.TemporaryDirectory(dir=self.root) as name, self.assertRaises(SystemExit):
                code['unpack'](Path(name), archive, 'x64')
            self.assertFalse((self.root / 'outside').exists())

    def test_existing_install_pins_publisher_and_version_floor_across_grants(self):
        prior = ('2.0.10', self.pin, 'a' * 64)
        code['check_update'](prior, prior)
        code['check_update'](prior, ('2.1.0', self.pin, 'b' * 64))
        for bad in (('2.0.9', self.pin, 'b' * 64), ('2.0.10', self.pin, 'c' * 64),
                    ('2.1.0', '0' * 64, 'b' * 64), ('3.1.1', self.pin, 'a' * 64)):
            with self.assertRaises(SystemExit):
                code['check_update'](prior, bad)


if __name__ == '__main__':
    unittest.main()
