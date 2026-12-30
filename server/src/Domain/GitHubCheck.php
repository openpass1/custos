<?php

declare(strict_types=1);

namespace Custos\Domain;

use Custos\Infra\Time;

/** Independent cron schedules for metadata only. A manual check never waits for cron. */
enum GitHubCheck: string
{
    case Custos = 'releases';
    case SevenZip = 'sevenzip';

    public const DAILY = 86400;
    private const RETRIES = [1 => 300, 2 => 1800, 3 => 7200];

    public function due(Settings $settings, int $now): bool
    {
        return $settings->get($this->value . '_check') !== '0' && $now >= $this->nextAt($settings);
    }

    /** The next eligible cron pass, in UTC. Zero means the first check is due. */
    public function nextAt(Settings $settings): int
    {
        $last = $settings->get($this->value . '_checked_at');
        $step = $settings->int($this->value . '_check_retry');
        return $last === '' ? 0 : Time::unix($last) + (self::RETRIES[$step] ?? self::DAILY);
    }

    public function record(Settings $settings, int $now, string $error = ''): void
    {
        $step = 0;
        if (in_array(self::problem($error), ['dns', 'connection', 'timeout', 'unavailable'], true)) {
            $step = $settings->int($this->value . '_check_retry') + 1;
            // Do not keep polling a disconnected server. Start a fresh cycle after a daily check.
            if (!isset(self::RETRIES[$step])) {
                $step = 0;
            }
        }
        $settings->set($this->value . '_checked_at', Time::db($now));
        $settings->set($this->value . '_check_error', self::diagnostic($error));
        $settings->set($this->value . '_check_retry', (string) $step);
    }

    /** Preserve HTTP status and cURL's numeric error even when its description is localized. */
    public static function error(array $response): string
    {
        [$status, , $error] = $response;
        if (($response[3] ?? 0) > 0) {
            return 'cURL ' . $response[3] . ': ' . $error;
        }
        return $error !== '' ? $error : ($status === 200 ? 'invalid response' : "HTTP $status");
    }

    /** A stored or legacy transport error may include a URL with credentials. Keep only the status and category. */
    public static function diagnostic(string $error): string
    {
        if ($error === '' || preg_match('/^(?:(?:Git refs|server-v\d+\.\d+\.\d+): )?(?:HTTP [0-9]{3}|invalid response)$/D', $error)) {
            return $error;
        }
        if (preg_match('/^((?:(?:Git refs|server-v\d+\.\d+\.\d+): )?cURL (\d{1,3}):)/', $error, $match)) {
            return $match[1] . ' ' . (curl_strerror((int) $match[2]) ?? 'cURL error');
        }
        return match (self::problem($error)) {
            'dns' => 'Could not resolve host',
            'timeout' => 'Operation timed out',
            'connection' => 'Failed to connect',
            default => 'HTTP request failed',
        };
    }

    /** Also recognize diagnostics saved by older installations, including partial tag lookups. */
    public static function problem(string $error): ?string
    {
        $detail = preg_replace('/^(?:Git refs|server-v\d+\.\d+\.\d+): /', '', $error);
        if (preg_match('/^cURL (\d+):/', $detail, $m)) {
            return match ((int) $m[1]) {
                CURLE_COULDNT_RESOLVE_HOST, CURLE_COULDNT_RESOLVE_PROXY => 'dns',
                CURLE_OPERATION_TIMEDOUT => 'timeout',
                CURLE_COULDNT_CONNECT, CURLE_SEND_ERROR, CURLE_RECV_ERROR, CURLE_GOT_NOTHING,
                    CURLE_PARTIAL_FILE => 'connection',
                default => null,
            };
        }
        return match (true) {
            str_starts_with($detail, 'Could not resolve host'), str_starts_with($detail, 'Could not resolve proxy') => 'dns',
            str_starts_with($detail, 'Failed to connect') => 'connection',
            str_starts_with($detail, 'Operation timed out'), str_starts_with($detail, 'Connection timed out'),
                $detail === 'HTTP 408' => 'timeout',
            in_array($detail, ['HTTP 500', 'HTTP 502', 'HTTP 503', 'HTTP 504'], true) => 'unavailable',
            $detail === 'HTTP 429' => 'rate_limit',
            $detail === 'invalid response' => 'invalid',
            default => null,
        };
    }
}
