<?php
/** Two views of the same fleet. The task list can include a machine with no tasks in the creation menu. */
use Custos\Domain\TaskEdits;

/** @var bool $taskView @var array $agents available in task view */
?>
<div class="page-head fleet-head">
    <nav class="tabs fleet-views" aria-label="<?= e(t('agents.views')) ?>">
        <?php foreach (['/agents' => 'agents.title', '/tasks' => 'tasks.list.title'] as $path => $label): ?>
            <?php $current = ($path === '/tasks') === $taskView ?>
            <a href="<?= e(url($path)) ?>"<?= $current ? ' class="active" aria-current="page"' : ' data-list-return' ?>>
                <?php if ($current): ?><h1><?= e(t($label)) ?></h1><?php else: ?><?= e(t($label)) ?><?php endif ?>
            </a>
        <?php endforeach ?>
    </nav>
    <?php if (!$taskView): ?>
        <a class="button-link primary" href="<?= e(url('/install')) ?>"><?= icon('plus') ?><?= e(t('agents.action.add')) ?></a>
    <?php else: ?>
        <div data-part="create-task">
            <?php
            $editable = array_filter($agents, static fn($a) => $a['status'] === 'approved' && ordinary_controls($a) && !TaskEdits::remoteEditOff($a));
            usort($editable, static fn($a, $b) => strnatcasecmp($a['name'], $b['name']));
            ?>
            <?php if ($editable !== []): ?>
                <details class="dropdown fleet-picker">
                    <summary><?= icon('plus') ?><?= e(t('agent.action.add_task')) ?><?= icon('chevron') ?></summary>
                    <div class="dropdown-menu">
                        <strong><?= e(t('tasks.choose_machine')) ?></strong>
                        <?php foreach ($editable as $candidate): ?>
                            <a class="menu-item" href="<?= e(url('/agents/' . $candidate['id'] . '/tasks/new')) ?>">
                                <?= e($candidate['name']) ?>
                                <?php if ($candidate['name'] !== $candidate['hostname']): ?><small><?= e($candidate['hostname']) ?></small><?php endif ?>
                                <?php if (!$candidate['online']): ?><?= badge('offline') ?><?php endif ?>
                            </a>
                        <?php endforeach ?>
                    </div>
                </details>
            <?php elseif (array_filter($agents, static fn($a) => $a['status'] === 'approved')): ?>
                <span class="note"><?= e(t('tasks.read_only')) ?></span>
            <?php else: ?>
                <a class="button-link primary" href="<?= e(url('/install')) ?>"><?= icon('plus') ?><?= e(t('agents.action.add')) ?></a>
            <?php endif ?>
        </div>
    <?php endif ?>
</div>
