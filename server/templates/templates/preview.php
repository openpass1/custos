<?php
/**
 * @var array $tpl @var list<array> $accounts @var list<array> $rows @var ?string $token
 * The reviewed scope stays on the server. Only the review token, revision and fresh password inputs are posted.
 */
use Custos\Domain\Agents;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;

$back = '/templates/' . $tpl['id'];
$eligible = static fn(array $row): bool => $row['error'] === null && is_array($row['after']);
$ready = array_filter($rows, $eligible);
$nameCounts = array_count_values(array_map(Agents::name(...), array_column($rows, 'agent')));
$machine = static function (array $agent) use ($nameCounts): string {
    $name = Agents::name($agent);
    return $nameCounts[$name] > 1 ? $name . ' · ID ' . substr($agent['id'], -8) : $name;
};
$required = [];
foreach ($ready as $row) {
    foreach ($row['required'] as $ref) {
        $required[$ref][] = $machine($row['agent']);
    }
}
$accounts = array_values(array_filter($accounts,
    static fn(array $c): bool => in_array($c['kind'], TaskForm::ACCOUNT_KINDS, true)));
$uses = [];
foreach (['sources' => 'task_form.source', 'destinations' => 'task_form.destination', 'db_servers' => 'templates.preview.database'] as $list => $key) {
    foreach (array_values((array) ($tpl['task'][$list] ?? [])) as $i => $item) {
        if (is_string($item['credential_id'] ?? null)) {
            $uses[$item['credential_id']][] = t($key, ['n' => $i + 1]);
        }
    }
}
$events = $tpl['task']['events'] ?? [];

// Compare whole sections, including hidden fields, but never render a diff of raw settings, scripts or credentials.
$ordered = static function (mixed $value) use (&$ordered): mixed {
    if (!is_array($value)) {
        return $value;
    }
    if (!array_is_list($value)) {
        ksort($value);
    }
    return array_map($ordered, $value);
};
$comparable = static function (array $task) use ($ordered): array {
    // A.6 writes these TaskDefinition defaults even when the template omitted them.
    // Fill absent keys for display only. Preserve explicit values, unknown fields and list order.
    $task += ['db_servers' => []];
    foreach ((array) ($task['destinations'] ?? []) as $i => $destination) {
        if (is_array($destination)) {
            $task['destinations'][$i] += [
                'object_lock_days' => 0, 'object_lock_mode' => null, 'worm_days' => 0, 'worm_lock_hours' => 0,
                'part_mb' => 0, 'server_fingerprint' => null,
            ];
        }
    }
    return $ordered($task);
};
$changes = static function (array $before, array $after) use ($comparable): array {
    $before = $comparable($before);
    $after = $comparable($after);
    $labels = [];
    foreach ([
        'task_form.section.general' => ['name', 'comment', 'priority', 'profile_sid'],
        'tasks.col.status' => ['enabled'],
        'task_form.section.schedule' => ['schedule'],
        'task_form.section.type' => ['backup_type', 'mirror_mode', 'force_full'],
        'task_form.section.sources' => ['sources', 'db_servers'],
        'task_form.filters' => ['filters'],
        'task_form.section.destinations' => ['destinations'],
        'task_form.layout' => ['layout'],
        'task_form.section.archive' => ['archive', 'verify'],
        'task_form.section.retention' => ['retention'],
        'task_form.section.reliability' => ['vss', 'copy', 'log_level'],
        'task_form.section.events' => ['events'],
    ] as $key => $fields) {
        $mask = array_flip($fields);
        if (array_intersect_key($before, $mask) !== array_intersect_key($after, $mask)) {
            $labels[] = t($key);
        }
        $before = array_diff_key($before, $mask);
        $after = array_diff_key($after, $mask);
    }
    $metadata = array_flip(['id', 'revision', 'updated_at', 'updated_by']);
    if (array_diff_key($before, $metadata) !== array_diff_key($after, $metadata)) {
        $labels[] = t('templates.preview.other');
    }
    return $labels;
};
?>
<div data-template-preview>
    <p class="crumbs"><a href="<?= e(url('/templates')) ?>"><?= e(t('templates.title')) ?></a> ›
        <a href="<?= e(url($back)) ?>"><?= e($tpl['name']) ?></a></p>
    <div class="page-head">
        <h1><?= e(t('templates.preview.title')) ?></h1>
        <a class="button-link" href="<?= e(url($back)) ?>"><?= e(t('templates.preview.back')) ?></a>
        <p class="page-meta">
            <span><?= e(t('templates.col.revision')) ?> <?= (int) $tpl['revision'] ?></span>
            <span><?= e(t('templates.preview.total', ['n' => count($rows)])) ?></span>
            <span><?= e(t('templates.preview.ready', ['n' => count($ready)])) ?></span>
            <span><?= e(t('templates.preview.skipped', ['n' => count($rows) - count($ready)])) ?></span>
        </p>
    </div>
    <?php if ($ready === []): ?>
        <p class="alert alert-warn"><?= e(t('templates.preview.none')) ?></p>
    <?php else: ?>
        <p><?= e(t('templates.preview.queue')) ?></p>
        <p class="hint"><?= e(t('task_form.schedule.hint')) ?>
            <?php if (TaskForm::cloudKinds($tpl['task']) !== []): ?><?= e(t('templates.preview.cloud')) ?><?php endif ?></p>
        <?php if (!empty($events['pre']) || !empty($events['post'])): ?>
            <p class="alert alert-warn"><?= e(t('templates.preview.commands')) ?>
                <a href="<?= e(url($back . '/edit')) ?>"><?= e(t('templates.action.edit')) ?></a></p>
        <?php endif ?>
    <?php endif ?>

    <?php foreach ($rows as $row):
        $agent = $row['agent'];
        $action = !$eligible($row) ? 'blocked' : ($row['before'] === null ? 'create' : 'update');
        ?>
        <article class="panel" data-template-action="<?= e($action) ?>">
            <h2><?= e($machine($agent)) ?> <?= badge($action === 'blocked' ? 'warning' : 'ok', t('templates.preview.' . $action)) ?></h2>
            <p class="page-meta">
                <?php if (!empty($agent['display_name'])): ?><span><?= e($agent['hostname']) ?></span><?php endif ?>
                <?php if (!empty($agent['group_name'])): ?><span><?= e($agent['group_name']) ?></span><?php endif ?>
                <?php if (!empty($agent['time_zone'])): ?><span><?= e($agent['time_zone']) ?></span><?php endif ?>
                <?php if (isset($agent['online'])): ?><span><?= e(t($agent['online'] ? 'status.online' : 'status.offline')) ?></span><?php endif ?>
            </p>
            <?php if ($action === 'blocked'): ?>
                <p class="bad-text gap-top"><?= e($row['reason'] ?? t_msg($row['error'])) ?></p>
            <?php else: ?>
                <?php $credentials = TaskEdits::credentials($agent); ?>
                <div class="columns gap-top">
                    <?php foreach (['before', 'after'] as $side): ?>
                        <div data-template-state="<?= e($side) ?>">
                            <h3><?= e(t('templates.preview.' . $side)) ?></h3>
                            <?php $task = $row[$side]; ?>
                            <?php if ($task === null): ?>
                                <p class="empty"><?= e(t('templates.preview.absent')) ?></p>
                            <?php else: ?>
                                <?php include __DIR__ . '/_preview_task.php' ?>
                            <?php endif ?>
                        </div>
                    <?php endforeach ?>
                </div>
                <?php if ($action === 'update'):
                    $sections = $changes($row['before'], $row['after']); ?>
                    <p class="gap-top"><?php if ($sections === []): ?><?= e(t('templates.preview.same')) ?>
                        <?php else: ?><strong><?= e(t('templates.preview.changed')) ?></strong> · <?= e(implode(' · ', $sections)) ?><?php endif ?></p>
                <?php endif ?>
            <?php endif ?>
        </article>
    <?php endforeach ?>

    <?php if ($ready !== [] && !empty($token)): ?>
        <form class="panel stack" method="post" action="<?= e(url($back . '/apply')) ?>" autocomplete="off">
            <?= csrf_field() ?>
            <input type="hidden" name="template_revision" value="<?= (int) $tpl['revision'] ?>">
            <input type="hidden" name="review_token" value="<?= e($token) ?>">
            <?php if ($accounts !== []): ?>
                <h2><?= e(t('templates.passwords')) ?></h2>
                <div class="hint"><?= e(t('templates.passwords.hint')) ?></div>
                <?php foreach ($accounts as $i => $account):
                    $ref = $account['id'];
                    $needed = $required[$ref] ?? [];
                    // The S3 user field is an access key ID.
                    $label = $account['kind'] === 's3' ? t('credential.kind.s3') : account_label($account);
                    if (isset($uses[$ref])) {
                        $label .= ' · ' . implode(', ', $uses[$ref]);
                    } ?>
                    <label><?= e($label) ?>
                        <input type="password" name="passwords[<?= e($ref) ?>]" value="" autocomplete="new-password"
                               aria-describedby="account-hint-<?= $i ?>"<?= $needed === [] ? '' : ' required' ?>>
                        <span class="note" id="account-hint-<?= $i ?>"><?= e($needed === []
                            ? t($account['kind'] === 'db' ? 'templates.preview.optional_db' : 'templates.preview.optional')
                            : t('templates.preview.required', ['machines' => implode(', ', $needed)])) ?></span>
                    </label>
                <?php endforeach ?>
            <?php endif ?>
            <div><?= e(t('templates.preview.lifetime')) ?></div>
            <div class="buttons">
                <button type="submit"><?= e(t('templates.preview.confirm', ['n' => count($ready)])) ?></button>
                <a class="button-link" href="<?= e(url($back)) ?>"><?= e(t('common.cancel')) ?></a>
            </div>
        </form>
    <?php endif ?>
    <p class="hint"><?= e(t('templates.preview.portable')) ?></p>
</div>
