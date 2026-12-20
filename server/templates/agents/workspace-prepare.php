<?php
use Custos\Domain\Agents;
use Custos\Infra\Crypto;

$machine = '/agents/' . $agent['id'];
$base = $machine . '/workspace';
$value = static fn(string $key, string $default = ''): string => e($form[$key] ?? $default);
?>
<p class="crumbs"><a href="<?= e(url('/agents')) ?>"><?= e(t('agents.title')) ?></a> ›
    <a href="<?= e(url($machine)) ?>"><?= e(Agents::name($agent)) ?></a> ›
    <a href="<?= e(url($base)) ?>"><?= e(t('workspace.title')) ?></a></p>
<h1><?= e(t('workspace.add')) ?></h1>
<?php if ($error): ?><p class="alert alert-bad" role="alert"><?= e($error) ?></p><?php endif ?>
<form class="workspace workspace-scope-setup stack" method="post" action="<?= e(url($base . '/prepare')) ?>">
    <?= csrf_field() ?>
    <input type="hidden" name="revision" value="<?= e($revision) ?>">
    <input type="hidden" name="request_id" value="<?= e(Crypto::uuid4()) ?>">
    <section class="panel stack">
        <h2><?= e(t('workspace.scope_remote', ['agent' => Agents::name($agent)])) ?></h2>
        <div class="workspace-scope-pair">
            <label><?= e(t('workspace.host')) ?>
                <input type="text" name="host" required maxlength="253" placeholder="files.example.org" value="<?= $value('host') ?>" spellcheck="false">
            </label>
            <label><?= e(t('workspace.port')) ?> <input type="number" name="port" required min="1" max="65535" value="<?= $value('port', '22') ?>"></label>
        </div>
        <div class="workspace-grid">
            <label><?= e(t('workspace.scope_roots')) ?>
                <textarea class="mono" name="root" rows="3" required spellcheck="false" placeholder="/srv/data&#10;/srv/projects"><?= $value('root') ?></textarea>
                <span class="note"><?= e(t('workspace.scope_roots_hint')) ?></span>
            </label>
            <label><?= e(t('workspace.scope_excludes')) ?>
                <textarea class="mono" name="excludes" rows="3" spellcheck="false" placeholder="/srv/data/cache&#10;/srv/projects/*.tmp"><?= $value('excludes') ?></textarea>
                <span class="note"><?= e(t('workspace.scope_excludes_hint')) ?></span>
            </label>
        </div>
        <div class="workspace-grid">
            <div>
                <div class="workspace-scope-pair">
                    <label><?= e(t('workspace.scope_engine')) ?>
                        <select name="database_engine">
                            <option value=""><?= e(t('workspace.scope_none')) ?></option>
                            <?php foreach (['postgresql' => 'PostgreSQL', 'mariadb' => 'MariaDB', 'mysql' => 'MySQL', 'sqlite' => 'SQLite'] as $engine => $display): ?>
                                <option value="<?= e($engine) ?>"<?= ($form['database_engine'] ?? '') === $engine ? ' selected' : '' ?>><?= e($display) ?></option>
                            <?php endforeach ?>
                        </select>
                    </label>
                    <label data-server-db><?= e(t('workspace.scope_port')) ?>
                        <input type="number" name="database_port" min="1" max="65535" value="<?= $value('database_port') ?>">
                    </label>
                </div>
                <p class="note" data-server-db><?= e(t('workspace.scope_engine_hint')) ?></p>
                <p class="note" data-sqlite hidden><?= e(t('workspace.scope_sqlite_limit')) ?></p>
            </div>
            <label>
                <span data-server-db><?= e(t('workspace.scope_names')) ?></span>
                <span data-sqlite hidden><?= e(t('workspace.scope_sqlite_files')) ?></span>
                <textarea name="databases" rows="3" spellcheck="false" placeholder="<?= e(t('workspace.scope_example')) ?>"
                    data-sqlite-example="/srv/data/site.sqlite&#10;/srv/projects/index.db"><?= $value('databases') ?></textarea>
                <span class="note" data-server-db><?= e(t('workspace.scope_names_hint')) ?></span>
                <span class="note" data-sqlite hidden><?= e(t('workspace.scope_sqlite_files_hint')) ?></span>
            </label>
        </div>
        <p class="hint" data-scope-timing hidden><?= e(t('workspace.scope_timing')) ?></p>
        <p class="hint" data-sqlite hidden><?= e(t('workspace.scope_sqlite_timing')) ?></p>
        <noscript>
            <p>PostgreSQL, MariaDB, MySQL · <?= e(t('workspace.scope_timing')) ?></p>
            <p>SQLite · <?= e(t('workspace.scope_sqlite_files_hint')) ?> <?= e(t('workspace.scope_sqlite_limit')) ?> <?= e(t('workspace.scope_sqlite_timing')) ?></p>
        </noscript>
    </section>
    <section class="panel stack">
        <h2><?= e(t('workspace.scope_install')) ?></h2>
        <p class="hint"><?= e(t('workspace.prepare_hint')) ?></p>
        <div class="workspace-scope-options">
            <label><?= e(t('workspace.release')) ?> <input type="text" name="release" required value="<?= $value('release', '2.0.0') ?>" maxlength="16"></label>
            <label><?= e(t('workspace.reserve')) ?> <input type="number" name="reserve_mi_b" required min="16" max="1048576" value="<?= $value('reserve_mi_b', '1024') ?>"></label>
            <label><?= e(t('workspace.timeout')) ?> <input type="number" name="timeout_seconds" required min="10" max="3600" value="<?= $value('timeout_seconds', '1800') ?>"></label>
        </div>
        <label><?= e(t('workspace.signing')) ?>
            <input type="text" name="signing_key_sha256" required pattern="[A-Fa-f0-9]{64}" maxlength="64" spellcheck="false" value="<?= $value('signing_key_sha256') ?>">
        </label>
        <label class="check"><input type="checkbox" name="offline" value="1"<?= ($form['offline'] ?? '') === '1' ? ' checked' : '' ?>> <?= e(t('workspace.offline')) ?></label>
        <div class="workspace-scope-submit">
            <label><?= e(t('workspace.password')) ?> <input type="password" name="current" required autocomplete="current-password"></label>
            <button type="submit"><?= e(t('workspace.action.prepare')) ?></button>
        </div>
    </section>
</form>
