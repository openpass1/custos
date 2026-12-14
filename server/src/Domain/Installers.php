<?php

declare(strict_types=1);

namespace Custos\Domain;

/** First-install media, stored separately from the signed ZIPs used to update registered agents. */
final class Installers
{
    /** Each variant has exactly one official asset name per version. */
    public const FILES = [
        'windows' => 'CUSTOS-Setup-%s.exe',
        'legacy' => 'CUSTOS-Legacy-Setup-%s.exe',
        'macos' => 'Custos-%s.pkg',
        'deb-x64' => 'custos-desktop_%s_amd64.deb',
        'deb-arm64' => 'custos-desktop_%s_arm64.deb',
        'rpm-x64' => 'custos-desktop-%s-1.x86_64.rpm',
        'rpm-arm64' => 'custos-desktop-%s-1.aarch64.rpm',
    ];
    public const PARTS = [
        'client' => ['windows'], 'legacy' => ['legacy'], 'macos' => ['macos'],
        'desktop' => ['deb-x64', 'deb-arm64', 'rpm-x64', 'rpm-arm64'],
    ];

    public function __construct(private readonly string $dir)
    {
    }

    public static function identify(string $name): ?array
    {
        if (!preg_match('/\d{1,5}(?:\.\d{1,5}){2,3}/', $name, $match)) {
            return null;
        }
        foreach (self::FILES as $variant => $pattern) {
            if (sprintf($pattern, $match[0]) === $name) {
                return ['variant' => $variant, 'version' => $match[0], 'name' => $name];
            }
        }
        return null;
    }

    /** Files available offline, newest first. Only complete files are visible. */
    public function saved(): array
    {
        $saved = [];
        // The configured data directory is a literal path, even if it contains brackets.
        foreach (@scandir($this->dir, SCANDIR_SORT_NONE) ?: [] as $name) {
            $file = self::identify($name);
            if ($file !== null && is_file($this->dir . '/' . $name)) {
                $saved[$name] = $file;
            }
        }
        uasort($saved, static fn($a, $b) => version_compare($b['version'], $a['version']));
        return $saved;
    }

    public function path(string $name): ?string
    {
        $path = $this->dir . '/' . $name;
        return self::identify($name) !== null && is_file($path) ? $path : null;
    }

    /** Publish atomically. Simultaneous requests may supply the same file but never overwrite a different one. */
    public function save(string $name, string $source): void
    {
        $file = self::identify($name);
        $magic = match (pathinfo($name, PATHINFO_EXTENSION)) {
            'exe' => 'MZ', 'pkg' => 'xar!', 'deb' => "!<arch>\n", 'rpm' => "\xed\xab\xee\xdb", default => '',
        };
        if ($file === null || file_get_contents($source, false, null, 0, strlen($magic) ?: 1) !== $magic) {
            throw new \InvalidArgumentException('install.error.format');
        }
        if (!is_dir($this->dir) && !@mkdir($this->dir, 0750, true) && !is_dir($this->dir)) {
            throw new \InvalidArgumentException('install.error.write');
        }
        $tmp = tempnam($this->dir, '.incoming-');
        if ($tmp === false) {
            throw new \InvalidArgumentException('install.error.write');
        }
        try {
            if (!copy($source, $tmp)) {
                throw new \InvalidArgumentException('install.error.write');
            }
            $path = $this->dir . '/' . $name;
            if (!@link($tmp, $path)) {
                if (!is_file($path)) {
                    throw new \InvalidArgumentException('install.error.write');
                }
                if (hash_file('sha256', $tmp) !== hash_file('sha256', $path)) {
                    throw new \InvalidArgumentException('install.error.conflict');
                }
            }
        } finally {
            unlink($tmp);
        }
    }

    public function delete(string $name): bool
    {
        $path = $this->path($name);
        if ($path === null) {
            return false;
        }
        if (@unlink($path)) {
            return true;
        }
        clearstatcache(true, $path);
        if (is_file($path)) {
            throw new \InvalidArgumentException('install.error.write');
        }
        return false;
    }
}
