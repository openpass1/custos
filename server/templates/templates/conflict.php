<?php /** @var array $tpl @var string $message */ ?>
<p class="crumbs"><a href="<?= e(url('/templates')) ?>"><?= e(t('templates.title')) ?></a></p>
<h1><?= e($tpl['name']) ?></h1>
<p role="alert"><?= e(t($message)) ?></p>
<a href="<?= e(url('/templates/' . $tpl['id'])) ?>"><?= e(t('templates.action.open_current')) ?></a>
