<?php
/** @var string $login @var ?string $error */
$view = \Custos\Http\Web\View::$current;
$warnHttp = !\Custos\Http\Web\Session::secureCookie($view->request, $view->app->config->url());
?>
<section class="login">
    <h1><?= e(t('login.title')) ?></h1>
    <?php if ($warnHttp): ?>
        <p id="login-http-warning" class="alert alert-warn" role="alert"><?= e(t('login.http_warning')) ?></p>
    <?php endif ?>
    <?php if ($error !== null): ?>
        <div class="flash flash-error"><?= e($error) ?></div>
    <?php endif ?>
    <form method="post" action="<?= e(url('/login')) ?>" class="stack">
        <?= csrf_field() ?>
        <label><?= e(t('login.login')) ?>
            <input type="text" name="login" value="<?= e($login) ?>" autocomplete="username" required
                   <?= $warnHttp ? 'aria-describedby="login-http-warning"' : 'autofocus' ?>>
        </label>
        <label><?= e(t('login.password')) ?>
            <input type="password" name="password" autocomplete="current-password" required<?= $warnHttp ? ' aria-describedby="login-http-warning"' : '' ?>>
        </label>
        <button type="submit"><?= e(t('login.submit')) ?></button>
    </form>
</section>
