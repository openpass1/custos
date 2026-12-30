<?php

declare(strict_types=1);

namespace Custos\Infra;

/**
 * HTTP GET with a size limit, for GitHub: the list of releases and release files. Callers take it as a closure
 * (url, byte limit) => [status, body, error], so tests can put a fake GitHub in its place.
 */
final class HttpGet
{
    public function __construct(private readonly string $userAgent)
    {
    }

    /**
     * @param resource|null $output Write large assets directly to this stream.
     * @return array{int, string, string, int} HTTP status, body (empty for a stream), cURL message and error number
     */
    public function __invoke(string $url, int $limit, $output = null): array
    {
        $body = '';
        $received = 0;
        $curl = curl_init($url);
        curl_setopt_array($curl, [
            CURLOPT_FOLLOWLOCATION => true,
            CURLOPT_MAXREDIRS => 5,
            CURLOPT_CONNECTTIMEOUT => 10,
            CURLOPT_TIMEOUT => 120,
            CURLOPT_HTTPHEADER => ['Accept: application/vnd.github+json', 'User-Agent: ' . $this->userAgent],
            CURLOPT_WRITEFUNCTION => function ($curl, string $chunk) use (&$body, &$received, $limit, $output): int {
                $received += strlen($chunk);
                if ($received > $limit) {
                    return 0;
                }
                if ($output !== null) {
                    return (int) fwrite($output, $chunk);
                }
                $body .= $chunk;
                return strlen($chunk);
            },
        ]);
        $ok = curl_exec($curl);
        $status = (int) curl_getinfo($curl, CURLINFO_RESPONSE_CODE);
        // The per-request error may embed a proxy URL. Keep the error number and its generic explanation.
        $code = curl_errno($curl);
        $error = $ok === false ? (curl_strerror($code) ?? 'cURL error') : '';
        return [$ok === false ? 0 : $status, $body, $error, $code];
    }
}
