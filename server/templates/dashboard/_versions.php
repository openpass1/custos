<?php
/**
 * @var list<array{version: ?string, edition: string, linux_client: ?string, n: int}> $versions @var list<array{version: string, n: int}> $sevenZipVersions
 * @var array<string, ?array> $currentPackages current package for each edition
 * @var ?string $latestSevenZip
 */
use Custos\Domain\Packages;
$old = fn(?string $have, ?string $want) => $want !== null && (string) $have !== '' && version_compare((string) $have, $want, '<');
?>
<?php if ($versions !== []): ?>
<details class="panel" id="dashboard-versions">
    <summary><?= e(t('dashboard.versions')) ?></summary>
    <a class="h2-link" href="<?= e(url('/updates')) ?>"><?= e(t('nav.updates')) ?></a>
    <table class="compact">
        <tbody>
        <?php foreach ($versions as $v): ?>
            <?php
            $kind = Packages::agentKind($v);
            $current = $currentPackages[$kind] ?? null;
            $want = $current !== null && Packages::fits($kind, $v, $current) ? $current['version'] : null;
            ?>
            <tr>
                <td>CUSTOS <?= e((string) $v['version'] === '' ? '?' : $v['version']) ?> <?= edition_badge($v) ?>
                    <?php if ($want !== null && $v['version'] === $want): ?><?= badge('ok', t('updates.is_current')) ?>
                    <?php elseif ($old($v['version'], $want)): ?><?= badge('warning', t('updates.old')) ?><?php endif ?></td>
                <td class="num"><?= e(t('dashboard.versions.machines', ['n' => (int) $v['n']])) ?></td>
            </tr>
        <?php endforeach ?>
        <?php foreach ($sevenZipVersions as $v): ?>
            <tr>
                <td>7-Zip <?= e($v['version']) ?>
                    <?php if ($old($v['version'], $latestSevenZip)): ?><?= badge('warning', t('updates.old')) ?><?php endif ?></td>
                <td class="num"><?= e(t('dashboard.versions.machines', ['n' => (int) $v['n']])) ?></td>
            </tr>
        <?php endforeach ?>
        </tbody>
    </table>
</details>
<?php endif ?>
