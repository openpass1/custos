<?php
/** The browser submits an index or task ID from discovery. Source paths and the approval token stay out of forms. */
use Custos\Infra\Time;

$parent = ['parent' => $operation['id']];
$appName = static fn(string $kind): string => match ($kind) {
    'wordpress' => 'WordPress', 'dovecot' => 'Dovecot', 'nextcloud' => 'Nextcloud', 'carbonio' => 'Carbonio CE',
    default => $kind,
};
$step = match ($action) { 'appdiscover' => 1, 'appplan' => 2, 'appsave' => 3 };
?>
<ol class="workspace-db-steps">
    <?php for ($i = 1; $i <= 3; $i++): ?>
        <li<?= $i === $step ? ' aria-current="step"' : '' ?>><?= $i ?>. <?= e(t('workspace.app_step.' . $i)) ?></li>
    <?php endfor ?>
</ol>
<?php if ($fresh && ($action === 'appdiscover' || !empty($reply['plan']['confirmation']))): ?>
    <p class="alert alert-warn" role="alert" hidden data-app-seconds="<?= Time::unix($operation['expires_at']) - time() ?>"
       data-name-error="<?= e(t('workspace.app_name_error')) ?>"><?= e(t($action === 'appdiscover' ? 'workspace.app_expired' : 'workspace.consumed')) ?></p>
<?php endif ?>
<?php if ($action === 'appdiscover'): ?>
    <?php
    $discovery = $reply['discovery'];
    $templates = array_column($discovery['templates'], null, 'id');
    $existing = array_column($discovery['tasks'], null, 'id');
    if (isset($existing[$focusTask])) {
        $existing = [$focusTask => $existing[$focusTask]] + $existing;
    }
    ?>
    <?php if ($discovery['partial']): ?><p class="alert alert-warn"><?= e(t('workspace.app_partial')) ?></p><?php endif ?>
    <?php if (!$fresh): ?><p class="alert alert-warn"><?= e(t('workspace.app_expired')) ?></p><?php endif ?>
    <?php if ($focusTask !== '' && !isset($existing[$focusTask])): ?>
        <p class="alert alert-warn"><?= e(t('workspace.app_unlisted')) ?></p>
    <?php endif ?>
    <?php if ($existing): ?>
        <h3><?= e(t('workspace.app_existing')) ?> · <?= count($existing) ?></h3>
        <?php foreach ($existing as $task): ?>
            <details class="workspace-app-task"<?= $task['id'] === $focusTask ? ' open' : '' ?>>
                <summary><?= e($task['name']) ?> · <?= e($appName($task['kind'])) ?> · <code><?= e($task['root']) ?></code></summary>
                <p class="hint"><?= e(t('workspace.app_compare_hint')) ?></p>
                <?php if (isset($templates[$task['template_id']])): ?>
                    <p><?= e(t('workspace.app_template')) ?> · <?= e($templates[$task['template_id']]['name']) ?></p>
                <?php endif ?>
                <?php if ($fresh): ?>
                    <?= $start('appplan', $parent + ['replace_id' => $task['id']]) ?>
                    <label><?= e(t('workspace.name')) ?>
                        <input type="text" name="name" required maxlength="160" value="<?= e(($draft['replace_id'] ?? null) === $task['id'] ? $draft['name'] : $task['name']) ?>">
                    </label>
                    <?= $submit('appplan', 'secondary', t('workspace.app_compare')) ?>
                <?php endif ?>
            </details>
        <?php endforeach ?>
    <?php endif ?>
    <h3><?= e(t('workspace.app_create')) ?></h3>
    <p class="hint"><?= e(t('workspace.app_probe')) ?></p>
    <?php if ($discovery['roots']): ?>
        <p class="workspace-app-roots"><?= e(t('workspace.app_roots')) ?>
            <?php foreach ($discovery['roots'] as $root): ?><code><?= e($root) ?></code><?php endforeach ?>
        </p>
    <?php endif ?>
    <?php if (!$discovery['sites']): ?><p class="hint"><?= e(t('workspace.app_empty')) ?></p><?php endif ?>
    <?php if (!$templates): ?><p class="alert alert-warn"><?= e(t('workspace.app_no_templates')) ?></p><?php endif ?>
    <?php if ($discovery['sites']): ?>
        <?php $canPlan = $fresh && $templates; ?>
        <?php if ($canPlan): ?><?= $start('appplan', $parent, 'workspace-grid workspace-app-picker') ?><?php endif ?>
            <fieldset class="workspace-app-sites">
                <legend><?= e(t('workspace.app_sites')) ?> · <?= count($discovery['sites']) ?></legend>
                <div>
                    <?php foreach ($discovery['sites'] as $i => $site): ?>
                        <?php $selected = $draft && !isset($draft['replace_id'])
                            ? $draft['kind'] === $site['kind'] && $draft['root'] === $site['root'] : count($discovery['sites']) === 1; ?>
                        <label class="check">
                            <input type="radio" name="site" value="<?= $i ?>" required<?= $selected ? ' checked' : '' ?><?= $canPlan ? '' : ' disabled' ?>>
                            <span>
                                <strong><?= e($appName($site['kind'])) ?></strong>
                                <span class="note"><?= e(t($site['external'] ? 'workspace.app_external' : 'workspace.app_builtin',
                                    ['version' => $site['profile_revision']])) ?></span>
                                <code><?= e($site['root']) ?></code>
                                <?php if (!$site['ready']): ?><?= badge('warning', t('workspace.app_attention')) ?><?php endif ?>
                            </span>
                        </label>
                    <?php endforeach ?>
                </div>
            </fieldset>
            <?php if ($canPlan): ?>
                <div class="workspace-db-settings">
                    <label><?= e(t('workspace.name')) ?>
                        <input name="name" required type="text" maxlength="160" value="<?= e(isset($draft['replace_id']) ? '' : ($draft['name'] ?? '')) ?>">
                    </label>
                    <label><?= e(t('workspace.app_template')) ?>
                        <select name="template_id" required>
                            <option value=""><?= e(t('workspace.app_choose')) ?></option>
                            <?php foreach ($templates as $template): ?>
                                <option value="<?= e($template['id']) ?>"<?= ($draft['template_id'] ?? '') === $template['id'] && !isset($draft['replace_id']) ? ' selected' : '' ?>>
                                    <?= e($template['name']) ?> · <?= e(t('workspace.app_revision', ['version' => $template['revision']])) ?>
                                </option>
                            <?php endforeach ?>
                        </select>
                    </label>
                    <span class="hint"><?= e(t('workspace.app_template_hint')) ?></span>
                    <button type="submit"><?= e(t('workspace.action.appplan')) ?></button>
                </div>
            </form>
            <?php endif ?>
    <?php endif ?>
<?php elseif ($action === 'appplan'): ?>
    <?php
    $plan = $reply['plan'];
    $blocked = isset($plan['blocked']);
    $input = $operation['payload']['application'];
    $replace = isset($input['replace_id']);
    $removed = array_diff($plan['previous_sources'] ?? [], $plan['sources']);
    $added = isset($plan['previous_sources']) ? array_diff($plan['sources'], $plan['previous_sources']) : [];
    $dbLabel = static function (string $prefix) use ($plan): string {
        $engine = $plan[$prefix . 'engine'] ?? '';
        $database = $plan[$prefix . 'database'] ?? '';
        $label = ['mysql' => 'MySQL', 'postgresql' => 'PostgreSQL', 'mariadb' => 'MariaDB'][$engine] ?? '';
        return implode(' · ', array_filter([$label, $database], static fn($s) => $s !== ''));
    };
    ?>
    <h3><?= e($plan['name']) ?> · <?= e($appName($plan['kind'])) ?></h3>
    <?php if ($previousName !== null && $previousName !== $plan['name']): ?>
        <p><?= e(t('workspace.app_before')) ?> · <?= e($previousName) ?></p>
    <?php endif ?>
    <p><code><?= e($plan['root']) ?></code> · <?= e(t($plan['external'] ? 'workspace.app_external' : 'workspace.app_builtin',
        ['version' => $plan['profile_revision']])) ?></p>
    <?php if ($blocked): ?>
        <p role="alert" class="alert alert-warn"><strong><?= e(t('workspace.app_blocked')) ?></strong>
            <?= e(t('workspace.app_block.' . $plan['blocked'])) ?></p>
    <?php endif ?>
    <?php if ($plan['changes']): ?>
        <div class="workspace-rights">
            <strong><?= e(t('workspace.app_changes')) ?></strong>
            <?php foreach ($plan['changes'] as $change): ?>
                <?= badge($blocked ? 'warning' : 'muted', t('workspace.app_change.' . $change)) ?>
            <?php endforeach ?>
        </div>
    <?php endif ?>
    <div class="workspace-scope-list workspace-app-plan">
        <div>
            <strong><?= e(t('workspace.app_sources')) ?> · <?= count($plan['sources']) ?></strong>
            <?php foreach ($removed as $source): ?>
                <span>
                    <?php if ($blocked): ?><?= badge('muted', t('workspace.app_before')) ?> <code><?= e($source) ?></code>
                    <?php else: ?><?= badge('warning', t('workspace.app_removed')) ?> <del><code><?= e($source) ?></code></del><?php endif ?>
                </span>
            <?php endforeach ?>
            <?php foreach ($plan['sources'] as $source): ?>
                <span><?php if (in_array($source, $added, true)): ?><?= badge('ok', t('workspace.app_added')) ?> <?php endif ?><code><?= e($source) ?></code></span>
            <?php endforeach ?>
            <?php if (!$plan['sources']): ?><span class="note"><?= e(t('workspace.app_no_sources')) ?></span><?php endif ?>
        </div>
        <div>
            <strong><?= e(t('workspace.app_db')) ?></strong>
            <?php if ($dbLabel('previous_') !== '' && $dbLabel('previous_') !== $dbLabel('')): ?>
                <span><?= badge('muted', t('workspace.app_before')) ?> <code><?= e($dbLabel('previous_')) ?></code></span>
            <?php endif ?>
            <?php if ($dbLabel('') !== ''): ?>
                <span>
                    <?php if ($dbLabel('previous_') !== '' && $dbLabel('previous_') !== $dbLabel('')): ?><?= badge('ok', t('workspace.app_after')) ?><?php endif ?>
                    <code><?= e($dbLabel('')) ?></code>
                </span>
            <?php else: ?><span class="note"><?= e(t('workspace.app_no_db')) ?></span><?php endif ?>
        </div>
        <div>
            <strong><?= e(t('workspace.app_destinations')) ?> · <?= count($plan['destinations']) ?></strong>
            <?php foreach ($plan['destinations'] as $path): ?><code><?= e($path) ?></code><?php endforeach ?>
            <?php if ($applicationTemplate !== null): ?><span><?= e(t('workspace.app_template')) ?> · <?= e($applicationTemplate) ?></span><?php endif ?>
            <span class="note"><?= e(t('workspace.app_fixed')) ?></span>
        </div>
    </div>
    <p><?= e(t($plan['enabled'] ? 'workspace.app_enabled' : 'workspace.app_disabled')) ?> ·
        <?= e(t($plan['manual'] ? 'workspace.app_local' : ($plan['schedule'] === 'scheduled' ? 'workspace.app_scheduled' : 'workspace.manual'))) ?>
    </p>
    <details>
        <summary><?= e(t('workspace.app_details')) ?></summary>
        <p><?= e(t('workspace.app_template')) ?> · <code><?= e($input['template_id']) ?></code>
            · <?= e(t('workspace.app_revision', ['version' => $input['template_revision']])) ?></p>
        <p><?= e(t('workspace.app_hash')) ?> · <code><?= e($plan['profile_sha256']) ?></code></p>
        <?php if (isset($plan['previous_profile_revision'])): ?>
            <p><?= e(t('workspace.app_before')) ?> · <?= e(t('workspace.app_revision', ['version' => $plan['previous_profile_revision']])) ?>
                <code><?= e($plan['previous_profile_sha256'] ?? '') ?></code></p>
        <?php endif ?>
        <?php if ($replace): ?>
            <p><?= e(t('workspace.app_existing_task')) ?> · <code><?= e($input['replace_id']) ?></code>
                · <?= e(t('workspace.app_revision', ['version' => $input['replace_revision']])) ?></p>
        <?php endif ?>
    </details>
    <?php if ($fresh && !empty($plan['confirmation']) && !$blocked): ?>
        <?php if ($plan['kind'] !== 'carbonio'): ?>
            <p class="alert alert-warn"><?= e(t('workspace.app_logical_warning')) ?></p>
        <?php endif ?>
        <p class="hint"><?= e(t($replace ? 'workspace.app_update_hint' : 'workspace.app_save_hint',
            ['time' => fmt_time($operation['expires_at'], true)])) ?></p>
        <?= $start('appsave', $parent) ?><?= $submit('appsave', '', t($replace ? 'workspace.app_update' : 'workspace.app_confirm')) ?>
    <?php elseif (!$blocked): ?>
        <p class="hint"><?= e(t('workspace.consumed')) ?></p>
    <?php endif ?>
<?php elseif ($action === 'appsave'): ?>
    <p class="good-text"><?= e(t('workspace.app_saved')) ?></p>
    <?php if ($applicationTask && !$applicationTask['deleted']): ?>
        <a class="button-link" href="<?= e(url($machine . '/tasks/' . $reply['task_id'])) ?>"><?= e(t('workspace.open_task')) ?> · <?= e($applicationTask['name']) ?></a>
    <?php elseif (!$applicationTask): ?><p class="hint"><?= e(t('workspace.db_config_wait')) ?></p><?php endif ?>
    <p><a href="<?= e(url($base, ['operation' => $operation['workspace_parent']])) ?>"><?= e(t('workspace.db_saved_plan')) ?></a></p>
<?php endif ?>
