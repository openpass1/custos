<?php
/**
 * @var array $agent @var array $values @var array<string, string> $errors @var ?array $pending
 * @var ?string $refusal @var int $panelLogs @var int $panelHistory
 */
use Custos\Domain\Agents;
use Custos\Domain\ServiceSettings;

$error = fn(string $name) => isset($errors[$name]) ? '<div class="field-error">' . e($errors[$name]) . '</div>' : '';
$reported = json_decode((string) $agent['settings'], true) ?: [];
$debug = $reported['debug_logging'] ?? null;
$action = $values['password_action'] ?? 'keep';
$locked = $refusal !== null || $pending !== null;
?>
<p class="crumbs"><a href="<?= e(url('/agents')) ?>"><?= e(t('agents.title')) ?></a> ›
    <a href="<?= e(url('/agents/' . $agent['id'])) ?>"><?= e(Agents::name($agent)) ?></a></p>
<h1><?= e(t('agent_settings.title', ['name' => Agents::name($agent)])) ?></h1>
<p class="hint"><?= e(t('agent_settings.hint')) ?></p>
<div data-part="state">
<?php if ($refusal !== null): ?>
    <div class="alert alert-warn"><?= e($refusal) ?></div>
<?php endif ?>
<?php if ($pending !== null): ?>
    <div class="alert alert-info"><?= e(t('agent_settings.pending', ['time' => fmt_time($pending['created_at']), 'by' => (string) $pending['created_by_login']])) ?>
        <?= badge($pending['status']) ?></div>
<?php endif ?>
</div>
<?= $error('agent') ?>

<?php /* Live part: refresh an untouched form when a configuration snapshot arrives. */ ?>
<div data-part="form">
<form method="post" action="<?= e(url('/agents/' . $agent['id'] . '/settings')) ?>" class="stack" autocomplete="off">
    <?= csrf_field() ?>
    <input type="hidden" name="base_revision" value="<?= e($agent['config_revision']) ?>">
    <fieldset class="editor service-settings" data-scope<?= $locked ? ' disabled' : '' ?>>
        <section class="panel stack">
            <h2><?= e(t('agent_settings.service')) ?></h2>
            <?php if ($agent['config_revision'] !== null): ?>
                <p class="note"><?= e(t('agent.config.revision', ['n' => $agent['config_revision'], 'time' => fmt_time($agent['config_received_at'])])) ?></p>
            <?php endif ?>
            <div class="field-grid">
                <?php foreach (['language', 'process_priority', 'default_log_level'] as $name): ?>
                    <?php if (isset($values[$name])): ?>
                        <label><?= e(t('agent_settings.' . $name)) ?>
                            <select name="<?= $name ?>">
                                <?php foreach (ServiceSettings::CHOICES[$name] as $choice): ?>
                                    <option value="<?= $choice ?>"<?= selected($choice, $values[$name]) ?>><?= e(t(
                                        ($name === 'default_log_level' ? 'task_form.log_level.' : 'agent_settings.' . $name . '.') . $choice
                                    )) ?></option>
                                <?php endforeach ?>
                            </select>
                        </label>
                    <?php endif ?>
                <?php endforeach ?>
            </div>
            <p class="note"><?= e(t('agent_settings.service.hint')) ?></p>
            <p><?= e(t('agent_settings.debug')) ?> · <strong><?= e(t(!is_bool($debug) ? 'agent_settings.debug.unknown'
                : ($debug ? 'agent_settings.debug.on' : 'agent_settings.debug.off'))) ?></strong></p>
            <p class="note"><?= e(t('agent_settings.debug.hint')) ?></p>
            <?php if (Agents::isLinux($agent) && in_array($agent['linux_client'], ['desktop', 'cli_gui'], true)): ?>
                <p class="note"><?= e(t('agent_settings.linux.local')) ?></p>
            <?php endif ?>
        </section>

        <section class="panel stack" id="service-retention">
            <h2><?= e(t('agent_settings.retention')) ?></h2>
            <div class="field-grid service-periods">
                <?php foreach (ServiceSettings::PERIODS as $name): ?>
                    <?php if (isset($values[$name])): ?>
                        <label><?= e(t('agent_settings.' . $name)) ?>
                            <input type="number" name="<?= $name ?>" value="<?= (int) $values[$name] ?>" min="1" max="3650" required class="short">
                            <?= $error($name) ?>
                        </label>
                    <?php endif ?>
                <?php endforeach ?>
            </div>
            <?php if (isset($values['log_retention_days']) && !array_key_exists('history_retention_days', $reported)): ?>
                <p class="note"><?= e(t('agent_settings.history_retention_days.old')) ?></p>
            <?php endif ?>
            <p class="note"><?= e(t('agent_settings.retention.hint')) ?></p>
            <p><?= e(t('agent_settings.retention.panel', ['days' => $panelLogs, 'months' => $panelHistory])) ?></p>
        </section>

        <?php if (isset($values['tray_mode']) || isset($values['theme']) || isset($values['allow_all_users_edit'])): ?>
        <section class="panel stack">
            <h2><?= e(t('agent_settings.program')) ?></h2>
            <div class="field-grid">
                <?php if (isset($values['theme'])): ?>
                <label><?= e(t('agent_settings.theme')) ?>
                    <select name="theme">
                        <?php foreach (ServiceSettings::CHOICES['theme'] as $k): ?>
                            <option value="<?= $k ?>"<?= selected($k, $values['theme']) ?>><?= e(t('agent_settings.theme.' . $k)) ?></option>
                        <?php endforeach ?>
                    </select>
                </label>
                <?php endif ?>
                <?php if (isset($values['tray_mode'])): ?>
                <label><?= e(t('agent_settings.tray_mode')) ?>
                    <select name="tray_mode">
                        <?php foreach (ServiceSettings::CHOICES['tray_mode'] as $k): ?>
                            <option value="<?= $k ?>"<?= selected($k, $values['tray_mode']) ?>><?= e(t('agent_settings.tray_mode.' . $k)) ?></option>
                        <?php endforeach ?>
                    </select>
                </label>
                <?php endif ?>
                <?php if (isset($values['allow_all_users_edit'])): ?>
                <label><?= e(t('agent_settings.allow_all_users_edit')) ?>
                    <select name="allow_all_users_edit">
                        <option value="0"<?= selected(0, (int) $values['allow_all_users_edit']) ?>><?= e(t('common.no')) ?></option>
                        <option value="1"<?= selected(1, (int) $values['allow_all_users_edit']) ?>><?= e(t('common.yes')) ?></option>
                    </select>
                </label>
                <?php endif ?>
            </div>
            <?php if (isset($values['allow_all_users_edit'])): ?>
            <p class="note"><?= e(t('agent_settings.allow_all_users_edit.hint')) ?></p>
            <?php endif ?>
        </section>
        <?php endif ?>

        <?php if (ServiceSettings::canChangePassword($agent)): ?>
        <section class="panel stack">
            <h2><?= e(t('agent_settings.password')) ?></h2>
            <p class="note"><?= e(t($agent['program_password_set'] ? 'agent_settings.password.state.set' : 'agent_settings.password.state.none')) ?></p>
            <div class="choices">
                <?php foreach (['keep', 'set', 'reset'] as $k): ?>
                    <label class="choice"><input type="radio" name="password_action" value="<?= $k ?>"<?= checked($action === $k) ?>>
                        <span><?= e(t('agent_settings.password.' . $k)) ?></span></label>
                <?php endforeach ?>
            </div>
            <div class="field-grid" data-show-if="password_action=set">
                <label><?= e(t('agent_settings.password.new')) ?>
                    <input type="password" name="program_password" value="" autocomplete="new-password"></label>
                <label><?= e(t('agent_settings.password.again')) ?>
                    <input type="password" name="program_password_again" value="" autocomplete="new-password"></label>
            </div>
            <?= $error('program_password') ?>
            <p class="note"><?= e(t('agent_settings.password.hint')) ?></p>
        </section>
        <?php endif ?>
        <?php if (!$locked): ?>
            <div class="buttons">
                <button type="submit"><?= e(t('agent_settings.submit')) ?></button>
                <a href="<?= e(url('/agents/' . $agent['id'])) ?>"><?= e(t('task_form.cancel')) ?></a>
                <span class="note"><?= e(t('agent_settings.submit.hint')) ?></span>
            </div>
        <?php endif ?>
    </fieldset>
</form>
</div>
