<?php /** @var array $tpl */ ?>
<p class="crumbs"><a href="<?= e(url('/templates')) ?>"><?= e(t('templates.title')) ?></a></p>
<h1><?= e($tpl['name']) ?></h1>
<p role="alert"><?= e(t('templates.error.stale')) ?></p>
<a href="<?= e(url('/templates/' . $tpl['id'])) ?>"><?= e(t('templates.action.open_current')) ?></a>
