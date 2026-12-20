<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Crypto;
use Custos\Infra\Db;
use Custos\Infra\ServerKeys;
use Custos\Infra\Time;
use Custos\Infra\ZipReader;

/**
 * Files the server hands out to agents (section 8, A.10):
 *   - agent: CUSTOS update packages, zip with manifest.json {version, min_protocol, files};
 *   - legacy: the same for the edition for Windows 7 and 8.1, whose manifest.json says "edition": "legacy". Such a
 *     machine (Agents::isLegacy) gets only these and the standard ones never; each edition has its own current version;
 *   - macos: the same for CUSTOS for macOS ("edition": "macos", Agents::isMac);
 *   - linux: the same for CUSTOS for Linux ("edition": "linux", Agents::isLinux): the archive of the program for each
 *     processor, from which the site also installs the program on a new server (Install);
 *   - 7zip: the 64-bit 7-Zip installer from which agents take 7z.dll (sevenzip.update); only for the standard edition.
 *
 * Each file is checked, its SHA-256 is computed and signed with the server key, and it is kept in var/packages/<kind>/.
 * The signature goes into the command, so an agent can check the downloaded file without trusting the transport.
 */
final class Packages
{
    public const MAX_MANIFEST_PROTOCOL = 1;
    public const VERSION = '/^\d{1,5}(\.\d{1,5}){1,3}([-+][0-9A-Za-z.-]{1,20})?$/';
    public const SEVENZIP_VERSION = '/^\d{1,3}\.\d{2}$/';
    /** The kinds of program packages: the standard edition and the others (Windows 7 and 8.1, macOS, Linux). */
    public const PROGRAM_KINDS = ['agent', Agents::LEGACY, Agents::MACOS, Agents::LINUX];
    /** The agent version stored by the fake agent and real agents before the first heartbeat: no version known. */
    private const UNKNOWN = '';
    private const DESKTOP_DESCRIPTOR = 'linux-desktop-packages.json';

    public function __construct(
        private readonly Db $db,
        private readonly ServerKeys $keys,
        private readonly Commands $commands,
        private readonly string $dir
    ) {
    }

    /**
     * The string the server signs for a package (A.10 and the 7-Zip addition of A.4). The kind leads for every kind
     * but the standard program, so a signature of one kind is never taken for another.
     */
    public static function signedString(string $kind, string $version, string $sha256): string
    {
        return ($kind === 'agent' ? '' : "$kind\n") . "$version\n$sha256";
    }

    /** The kind of program packages this machine takes: its edition (legacy, macos, linux), agent for the standard one. */
    public static function agentKind(array $agent): string
    {
        $edition = Agents::edition((string) ($agent['edition'] ?? ''));
        return $edition === '' ? 'agent' : $edition;
    }

    /** Without a specific ZIP this selects the edition only, including older agents that never reported a variant. */
    public static function fits(string $kind, array $agent, ?array $package = null): bool
    {
        return self::targets($kind, $package)($agent);
    }

    /** Read the stored manifest once per batch. Only a native desktop install needs the DEB/RPM descriptor. */
    private static function targets(string $kind, ?array $package): \Closure
    {
        $edition = $kind === '7zip' ? 'agent' : $kind;
        $desktop = $kind !== Agents::LINUX || $package === null || self::hasDesktopInstallers($package);
        return static fn(array $agent): bool => self::agentKind($agent) === $edition
            && ($desktop || ($agent['linux_client'] ?? null) !== 'desktop');
    }

    /**
     * The machines a package of this kind is for.
     *
     * @param list<array> $agents
     * @return list<array>
     */
    public static function fitting(string $kind, array $agents, ?array $package = null): array
    {
        return array_values(array_filter($agents, self::targets($kind, $package)));
    }

    public function all(string $kind): array
    {
        $rows = $this->db->all('SELECT * FROM agent_updates WHERE kind = ?', [$kind]);
        usort($rows, fn($a, $b) => version_compare($b['version'], $a['version']));
        return $rows;
    }

    public function find(string $kind, string $version): ?array
    {
        return $this->db->one('SELECT * FROM agent_updates WHERE kind = ? AND version = ?', [$kind, $version]);
    }

    /** The program version marked current for an edition (agent, legacy, macos or linux), or null. */
    public function current(string $kind = 'agent'): ?array
    {
        return $this->db->one('SELECT * FROM agent_updates WHERE kind = ? AND is_current = 1', [$kind]);
    }

    public function currentFor(array $agent): ?array
    {
        $kind = self::agentKind($agent);
        $current = $this->current($kind);
        return $current !== null && self::fits($kind, $agent, $current) ? $current : null;
    }

    /** The newest 7-Zip installer the server has. */
    public function latestSevenZip(): ?array
    {
        return $this->all('7zip')[0] ?? null;
    }

    /** Whether this stored Linux ZIP advertises signed checksums for the desktop installers. */
    public static function hasDesktopInstallers(array $package): bool
    {
        $json = (string) ($package['manifest'] ?? '');
        return strlen($json) <= 256 * 1024
            && self::desktopHash(json_decode($json, true), (string) ($package['version'] ?? '')) !== null;
    }

    private static function desktopHash(mixed $manifest, string $version): ?string
    {
        if (($manifest['edition'] ?? null) !== Agents::LINUX || ($manifest['version'] ?? null) !== $version
            || !preg_match('/^\d{1,5}(?:\.\d{1,5}){2}$/D', $version) || ($manifest['min_protocol'] ?? null) !== 1
            || !is_array($manifest['files'] ?? null) || !array_is_list($manifest['files'])) {
            return null;
        }
        $hash = null;
        foreach ($manifest['files'] as $entry) {
            $path = $entry['path'] ?? null;
            if (is_string($path) && strcasecmp($path, self::DESKTOP_DESCRIPTOR) === 0) {
                if ($hash !== null || $path !== self::DESKTOP_DESCRIPTOR || !is_string($entry['sha256'] ?? null)
                    || !preg_match('/^[a-f0-9]{64}$/iD', $entry['sha256'])) {
                    return null;
                }
                $hash = strtolower($entry['sha256']);
            }
        }
        return $hash;
    }

    /** Check the advertised descriptor once, before signing. DesktopUpdatePackage checks the actual download. */
    private static function validDesktopDescriptor(ZipReader $zip, string $version, string $hash): bool
    {
        try {
            $json = $zip->size(self::DESKTOP_DESCRIPTOR) <= 16 * 1024 ? $zip->read(self::DESKTOP_DESCRIPTOR) : null;
        } catch (\RuntimeException) {
            return false;
        }
        if ($json === null || !hash_equals($hash, hash('sha256', $json))) {
            return false;
        }
        $data = json_decode($json, true);
        $files = $data['packages'] ?? null;
        if (($data['version'] ?? null) !== $version || count($data) !== 2
            || !is_array($files) || count($files) !== count(Installers::PARTS['desktop'])) {
            return false;
        }
        foreach (Installers::PARTS['desktop'] as $variant) {
            $file = $files[sprintf(Installers::FILES[$variant], $version)] ?? null;
            if (!is_array($file) || count($file) !== 2 || !is_int($file['size'] ?? null)
                || $file['size'] < 1 || $file['size'] > 500 * 1024 * 1024
                || !is_string($file['sha256'] ?? null) || !preg_match('/^[a-f0-9]{64}$/D', $file['sha256'])) {
                return false;
            }
        }
        return true;
    }

    /** Path of the stored file, or null when the package or its file is missing. */
    public function file(string $kind, string $version, ?array $agent = null): ?string
    {
        $row = $this->find($kind, $version);
        if ($row === null || ($agent !== null && !self::fits($kind, $agent, $row))) {
            return null;
        }
        $path = $this->dir . '/' . $kind . '/' . $row['file_name'];
        return is_file($path) ? $path : null;
    }

    /**
     * Adds an agent update package. The zip must have manifest.json with the version, min_protocol not newer than
     * the server speaks, and the list of files, all present in the archive. "edition": "legacy" makes it a package
     * of the edition for Windows 7 and 8.1 (kind legacy), "edition": "macos" one of CUSTOS for macOS (kind macos),
     * "edition": "linux" one of CUSTOS for Linux (kind linux); an edition the server does not know is refused.
     *
     * @throws \InvalidArgumentException with a lang key; the message parameters are in $params
     * @return array the stored row
     */
    public function addAgent(string $tmpFile, string $login, ?array &$params = null): array
    {
        $params = [];
        try {
            $zip = ZipReader::open($tmpFile);
            $json = $zip->read('manifest.json');
        } catch (\RuntimeException $e) {
            $params = ['error' => $e->getMessage()];
            throw new \InvalidArgumentException('updates.error.zip');
        }
        $manifest = $json === null ? null : json_decode($json, true);
        if (!is_array($manifest)) {
            throw new \InvalidArgumentException('updates.error.manifest');
        }
        $version = $manifest['version'] ?? null;
        if (!is_string($version) || !preg_match(self::VERSION, $version)) {
            throw new \InvalidArgumentException('updates.error.version');
        }
        $protocol = $manifest['min_protocol'] ?? null;
        if (!is_int($protocol) || $protocol < 1) {
            throw new \InvalidArgumentException('updates.error.protocol');
        }
        if ($protocol > self::MAX_MANIFEST_PROTOCOL) {
            $params = ['protocol' => $protocol, 'server' => self::MAX_MANIFEST_PROTOCOL];
            throw new \InvalidArgumentException('updates.error.protocol_new');
        }
        $edition = $manifest['edition'] ?? null;
        if ($edition !== null && !in_array($edition, Agents::EDITIONS, true)) {
            $params = ['edition' => is_scalar($edition) ? (string) $edition : gettype($edition)];
            throw new \InvalidArgumentException('updates.error.edition');
        }
        $kind = $edition ?? 'agent';
        $files = $manifest['files'] ?? null;
        if (!is_array($files) || $files === []) {
            throw new \InvalidArgumentException('updates.error.files');
        }
        foreach ($files as $file) {
            $name = is_string($file) ? $file : ($file['path'] ?? $file['name'] ?? null);
            if (is_string($name) && !$zip->has(str_replace('\\', '/', $name))) {
                $params = ['file' => $name];
                throw new \InvalidArgumentException('updates.error.file_missing');
            }
        }
        // CUSTOS for Linux installs from the archive of its processor (Install, the update script of the agent).
        if ($kind === Agents::LINUX && Install::archiveSums(['manifest' => $json]) === []) {
            throw new \InvalidArgumentException('updates.error.linux_archive');
        }
        if ($kind === Agents::LINUX && ($hash = self::desktopHash($manifest, $version)) !== null
            && !self::validDesktopDescriptor($zip, $version, $hash)) {
            throw new \InvalidArgumentException('updates.error.manifest');
        }
        // A download can finish while another request is saving the same version.
        $lock = hash('sha256', 'custos-package:' . $this->db->value('SELECT DATABASE()') . ":$kind:$version");
        if ((int) $this->db->value('SELECT GET_LOCK(?, 10)', [$lock]) !== 1) {
            throw new \InvalidArgumentException('updates.error.package_busy');
        }
        try {
            if ($this->find($kind, $version) !== null) {
                $params = ['version' => $version];
                throw new \InvalidArgumentException($kind === 'agent' ? 'updates.error.exists' : "updates.error.exists_$kind");
            }
            $fileName = $kind === 'agent' ? "custos-$version.zip" : "custos-$kind-$version.zip";
            return $this->store($kind, $version, $tmpFile, $fileName, $json, 'upload', $login);
        } finally {
            $this->db->value('SELECT RELEASE_LOCK(?)', [$lock]);
        }
    }

    /**
     * Adds a 7-Zip installer. $expectedSha256, when given, must match (the digest GitHub publishes for the asset).
     *
     * @throws \InvalidArgumentException with a lang key
     */
    public function addSevenZip(string $tmpFile, string $version, ?string $expectedSha256, string $source, string $login, ?array &$params = null): array
    {
        $params = [];
        if (!preg_match(self::SEVENZIP_VERSION, $version)) {
            throw new \InvalidArgumentException('sevenzip.error.version');
        }
        $head = (string) @file_get_contents($tmpFile, false, null, 0, 2);
        if ($head !== 'MZ') {
            throw new \InvalidArgumentException('sevenzip.error.not_exe');
        }
        $sha = hash_file('sha256', $tmpFile);
        if ($expectedSha256 !== null && $expectedSha256 !== '' && !hash_equals(strtolower($expectedSha256), $sha)) {
            $params = ['expected' => strtolower($expectedSha256), 'actual' => $sha];
            throw new \InvalidArgumentException('sevenzip.error.checksum');
        }
        $existing = $this->find('7zip', $version);
        if ($existing !== null) {
            if (hash_equals($existing['sha256'], $sha)) {
                return $existing;
            }
            $params = ['version' => $version];
            throw new \InvalidArgumentException('sevenzip.error.exists');
        }
        return $this->store('7zip', $version, $tmpFile, '7z' . str_replace('.', '', $version) . '-x64.exe', null, $source, $login);
    }

    /** Makes $version the program version machines of the edition ($kind agent, legacy, macos or linux) should run. */
    public function setCurrent(string $version, string $kind = 'agent'): bool
    {
        return $this->db->transaction(function () use ($version, $kind): bool {
            // A cleanup can remove the version while a different administrator is assigning it.
            $versions = $this->db->column('SELECT version FROM agent_updates WHERE kind = ? FOR UPDATE', [$kind]);
            if (!in_array($version, $versions, true)) {
                return false;
            }
            $this->db->exec('UPDATE agent_updates SET is_current = (version = ?) WHERE kind = ?', [$version, $kind]);
            return true;
        });
    }

    /** Whether the site has anything of an edition ($kind legacy, macos or linux): such a machine or such a package. */
    public function inUse(string $kind): bool
    {
        return $this->db->one('SELECT 1 AS x FROM agents WHERE edition = ? LIMIT 1', [$kind]) !== null
            || $this->db->one('SELECT 1 AS x FROM agent_updates WHERE kind = ? LIMIT 1', [$kind]) !== null;
    }

    /** Deletes a package and withdraws the commands that would download it and have not been delivered. */
    public function delete(string $kind, string $version, bool $keepCurrent = false): bool
    {
        return $this->db->transaction(function () use ($kind, $version, $keepCurrent): bool {
            if ($keepCurrent && $kind === '7zip') {
                // 7-Zip has no current flag. Lock the edition while choosing the newest stored version.
                $rows = $this->db->all('SELECT * FROM agent_updates WHERE kind = ? FOR UPDATE', [$kind]);
                usort($rows, fn($a, $b) => version_compare($b['version'], $a['version']));
                $row = array_column(array_slice($rows, 1), null, 'version')[$version] ?? null;
            } else {
                $row = $this->db->one('SELECT * FROM agent_updates WHERE kind = ? AND version = ? FOR UPDATE', [$kind, $version]);
            }
            if ($row === null || ($keepCurrent && $row['is_current'])) {
                return false;
            }
            $version = $row['version'];
            $command = $kind === '7zip' ? 'sevenzip.update' : 'update.install';
            $queued = $this->db->all(
                "SELECT c.id, c.agent_id, c.payload, a.edition FROM commands c JOIN agents a ON a.id = c.agent_id
                 WHERE c.kind = ? AND c.status = 'queued'",
                [$command]
            );
            foreach ($queued as $c) {
                // The same version may exist in other editions. Withdraw it only for machines of this edition.
                if ((json_decode($c['payload'], true)['version'] ?? null) === $version && self::fits($kind, $c)) {
                    $this->commands->cancel($c['agent_id'], $c['id']);
                }
            }
            $this->db->exec('DELETE FROM agent_updates WHERE kind = ? AND version = ?', [$kind, $version]);
            $path = $this->dir . '/' . $kind . '/' . $row['file_name'];
            if (is_file($path) && !@unlink($path)) {
                throw new \InvalidArgumentException('catalog.saved.delete_error');
            }
            return true;
        });
    }

    /**
     * Approved machines whose agent is older than $version (or than the current version).
     *
     * @param list<array> $agents agent rows
     * @return list<array>
     */
    public static function outdated(array $agents, ?string $version, string $field = 'agent_version'): array
    {
        if ($version === null) {
            return [];
        }
        return array_values(array_filter($agents, fn($a) => $a['status'] === 'approved'
            && (string) ($a[$field] ?? self::UNKNOWN) !== self::UNKNOWN
            && version_compare((string) $a[$field], $version, '<')));
    }

    /**
     * Queues the update of the agent (update.install, kind agent, legacy, macos or linux) or of 7z.dll (sevenzip.update) on
     * machines. Machines that are not approved, already run this version or a newer one, or are of the other
     * edition (fits) are skipped.
     *
     * @param list<array> $agents
     * @param array{id: int, login: string} $user
     * @return array{queued: list<array>, skipped: list<array>}
     */
    public function install(string $kind, string $version, array $agents, array $user): array
    {
        $package = $this->find($kind, $version) ?? throw new \InvalidArgumentException('updates.error.unknown');
        $field = $kind === '7zip' ? 'sevenzip_version' : 'agent_version';
        $result = ['queued' => [], 'skipped' => []];
        $fits = self::targets($kind, $package);
        foreach ($agents as $agent) {
            $have = (string) ($agent[$field] ?? '');
            if ((!empty($agent['workspace_managed']) && empty($user['workspace_owner']))
                || $agent['status'] !== 'approved' || !$fits($agent) || ($have !== '' && version_compare($have, $version, '>='))) {
                $result['skipped'][] = $agent;
                continue;
            }
            $this->commands->queue($agent['id'], $kind === '7zip' ? 'sevenzip.update' : 'update.install', [
                'version' => $version,
                'sha256' => $package['sha256'],
                'signature' => $package['signature'],
            ], $user);
            $result['queued'][] = $agent;
        }
        return $result;
    }

    private function store(string $kind, string $version, string $tmpFile, string $fileName, ?string $manifest, string $source, string $login): array
    {
        $dir = $this->dir . '/' . $kind;
        if (!is_dir($dir) && !@mkdir($dir, 0750, true) && !is_dir($dir)) {
            throw new \RuntimeException("Cannot create $dir");
        }
        $sha = hash_file('sha256', $tmpFile);
        $target = $dir . '/' . $fileName;
        if (!(is_uploaded_file($tmpFile) ? move_uploaded_file($tmpFile, $target) : copy($tmpFile, $target))) {
            throw new \RuntimeException("Cannot write $target");
        }
        @chmod($target, 0640);
        $signature = Crypto::sign(self::signedString($kind, $version, $sha), $this->keys->privateKey());
        $this->db->exec(
            'INSERT INTO agent_updates (kind, version, file_name, size, sha256, signature, manifest, source, is_current, uploaded_at, uploaded_by)
             VALUES (?, ?, ?, ?, ?, ?, ?, ?, 0, ?, ?)',
            [$kind, $version, $fileName, filesize($target), $sha, $signature, $manifest, $source, Time::now(), $login]
        );
        return $this->find($kind, $version);
    }
}
