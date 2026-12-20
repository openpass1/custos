<?php

declare(strict_types=1);

namespace Custos\Tests\Unit;

use Custos\Domain\TaskDiff;
use Custos\Domain\TaskEdits;
use Custos\Domain\TaskForm;
use PHPUnit\Framework\TestCase;

/** The task editor's parser (7.5): the checks of the client, unknown fields kept, passwords collected. */
final class TaskFormTest extends TestCase
{
    private const CRED = '11111111-1111-4111-8111-111111111111';
    private const ARCHIVE = '22222222-2222-4222-8222-222222222222';
    private const CLOUD = '33333333-3333-4333-8333-333333333333';

    public function testFormOfATaskGivesTheSameTaskBack(): void
    {
        $task = $this->task();
        $form = TaskForm::parse($task, self::formFor($task), $this->credentials());
        $this->assertSame([], $form->errors);
        $this->assertSame([], TaskDiff::compare($task, $form->task()), 'an unchanged form changes nothing, unknown fields included');
        $this->assertSame('kept', $form->task()['future_field']);
        $this->assertSame(['x' => 1], $form->task()['destinations'][0]['future']);
        $this->assertSame(TaskEdits::EMPTY_OBJECT, $form->task()['events']['future_object']);
    }

    public function testFilterLinesPreserveUnicodeAndSplitPastedListsWithoutChangingMasks(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['filters']['include'] = " Архив/*.xlsx \r\n\r\nФото\\?.jpg\n*.pdf\r0";
        $post['filters']['exclude'] = "*.tmp\u{85}счёт*.txt\u{2028}*.bak\u{2029}a;b";
        $post['filters']['exclude_dirs'] = "черновики\n  \nпапка/исходники/";
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $filters = $form->task()['filters'];
        $this->assertSame(['Архив/*.xlsx', 'Фото\\?.jpg', '*.pdf', '0'], $filters['include']);
        $this->assertSame(['*.tmp', 'счёт*.txt', '*.bak', 'a;b'], $filters['exclude']);
        $this->assertSame(['черновики', 'папка/исходники/'], $filters['exclude_dirs']);

        $post['filters']['exclude'] = "a\n\xff";
        $bad = TaskForm::parse($task, $post, $this->credentials());
        $this->assertContains('task_form.error.filters_encoding', array_column($bad->errors, 'key'));
        $this->assertSame($task['filters'], $bad->task()['filters']);
    }

    public function testShorteningSupportFollowsEditionVersionOrHeartbeat(): void
    {
        foreach (['', 'macos', 'linux'] as $edition) {
            $this->assertFalse(TaskForm::supportsPathShortening(['edition' => $edition, 'agent_version' => '1.7.1']));
            $this->assertTrue(TaskForm::supportsPathShortening(['edition' => $edition, 'agent_version' => '1.7.2']));
        }
        $this->assertFalse(TaskForm::supportsPathShortening(['edition' => 'legacy', 'agent_version' => '1.1.2']));
        $this->assertTrue(TaskForm::supportsPathShortening(['edition' => 'legacy', 'agent_version' => '1.1.3']));
        $this->assertFalse(TaskForm::supportsPathShortening(['task_path_checks' => null]));
        $this->assertTrue(TaskForm::supportsPathShortening(['task_path_checks' => '[]', 'agent_version' => '0.5.205']));
    }

    public function testShorteningIsOptInForTasksAndTemplatesAndAnOmittedFieldKeepsTheSetting(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['layout']['shorten_incompatible_paths'] = '0';
        $this->assertArrayNotHasKey('shorten_incompatible_paths',
            TaskForm::parse($task, $post, $this->credentials(), pathShortening: true)->task()['layout']);
        $post['layout']['shorten_incompatible_paths'] = '1';
        $this->assertArrayNotHasKey('shorten_incompatible_paths', TaskForm::parse($task, $post, $this->credentials())->task()['layout']);
        $this->assertTrue(TaskForm::parse($task, $post, $this->credentials(), template: true)->task()['layout']['shorten_incompatible_paths']);
        $enabled = TaskForm::parse($task, $post, $this->credentials(), pathShortening: true)->task();
        $this->assertTrue($enabled['layout']['shorten_incompatible_paths']);
        unset($post['layout']['shorten_incompatible_paths']);
        $this->assertTrue(TaskForm::parse($enabled, $post, $this->credentials(), pathShortening: true)->task()['layout']['shorten_incompatible_paths']);
        $post['layout']['shorten_incompatible_paths'] = '0';
        $this->assertFalse(TaskForm::parse($enabled, $post, $this->credentials(), pathShortening: true)->task()['layout']['shorten_incompatible_paths']);
        $this->assertTrue(TaskForm::parse($enabled, $post, $this->credentials())->task()['layout']['shorten_incompatible_paths']);
        $post['archive']['format'] = 'zip';
        $this->assertTrue(TaskForm::parse($enabled, $post, $this->credentials(), pathShortening: true)->task()['layout']['shorten_incompatible_paths']);
    }

    public function testShorteningRequiresFileSourcesAndAtLeastOneFilesystemCopy(): void
    {
        $task = $this->task();
        foreach (['local', 'unc', 'usb'] as $kind) {
            $task['destinations'] = [['kind' => 'sftp'], ['kind' => $kind]];
            $this->assertTrue(TaskForm::canShortenPaths($task));
        }
        foreach (['zip', '7z'] as $format) {
            $task['archive']['format'] = $format;
            $this->assertFalse(TaskForm::canShortenPaths($task));
            $this->assertSame('archive', TaskForm::pathShorteningRequirement($task));
        }
        $task['archive']['format'] = 'none';
        $task['backup_type'] = 'mirror';
        $this->assertFalse(TaskForm::canShortenPaths($task));
        $task['backup_type'] = 'full';
        $task['sources'][] = ['kind' => 'ssh'];
        $this->assertFalse(TaskForm::canShortenPaths($task));
        $task['sources'] = [];
        $this->assertFalse(TaskForm::canShortenPaths($task), 'database-only source');
        $task['sources'] = [['kind' => 'unc']];
        $task['destinations'] = [['kind' => 'sftp'], ['kind' => 's3']];
        $this->assertFalse(TaskForm::canShortenPaths($task));
    }

    public function testMirrorDisablesTheArchiveAndKeepsTheUnusedNameTemplate(): void
    {
        $task = $this->task();
        $task['layout']['name_template'] = '{computer} {task}';
        $task['archive'] = array_replace($task['archive'], [
            'format' => '7z', 'encrypt' => true, 'encrypt_names' => true, 'split_mb' => 700,
            'password_credential_id' => self::ARCHIVE,
        ]);
        $post = self::formFor($task);
        $post['backup_type'] = 'mirror';
        $post['mirror_mode'] = 'safe';
        unset($post['layout']['name_template']);
        $form = TaskForm::parse($task, $post, $this->credentials());

        $this->assertSame([], $form->errors);
        $this->assertSame('none', $form->task()['archive']['format']);
        $this->assertFalse($form->task()['archive']['encrypt']);
        $this->assertFalse($form->task()['archive']['encrypt_names']);
        $this->assertSame(0, $form->task()['archive']['split_mb']);
        $this->assertSame(self::ARCHIVE, $form->task()['archive']['password_credential_id']);
        $this->assertSame('{computer} {task}', $form->task()['layout']['name_template']);
    }

    public function testChecksOfTheClient(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['name'] = ' ';
        $post['sources'] = [];
        $post['destinations'][0]['kind'] = 'ftp';
        $post['destinations'][0]['host'] = 'backup.example.org';
        $post['archive']['format'] = '7z';
        $post['schedule']['times'] = '25:00, 07:30';
        $post['retention']['keep_full'] = '0';
        $post['events']['pre'][] = ['kind' => 'run', 'command' => '', 'args' => '', 'timeout_s' => '60'];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $keys = array_column($form->errors, 'key');
        foreach (['task_form.error.name', 'task_form.error.no_sources', 'task_form.error.7z', 'task_form.error.time',
                  'task_form.error.range', 'task_form.error.event_command'] as $key) {
            $this->assertContains($key, $keys);
        }
        $this->assertSame(['07:30'], $form->view['schedule']['times'], 'valid times stay in the form');
        $this->assertSame(['key' => 'task_form.event.pre', 'params' => ['n' => 2]],
            $form->errors[array_search('task_form.error.event_command', $keys, true)]['params']['what']);
    }

    public function testNewAccountsAndPasswords(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['destinations'][] = ['id' => '', 'kind' => 'unc', 'path' => '\\\\nas\\backup', 'credential' => 'new',
                                   'cred_user' => 'OFFICE\\backup2', 'cred_password' => 'p@ss', 'speed_limit_mbps' => '0'];
        $post['destinations'][] = ['id' => '', 'kind' => 'usb', 'path' => 'E:\\Backups\\PC', 'usb_label' => 'BACKUP', 'speed_limit_mbps' => ''];
        $post['replace_secret'] = [self::CRED => 'new-password', 'unknown-id' => 'ignored'];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $this->assertCount(1, $form->newCredentials);
        $new = array_values($form->newCredentials)[0];
        $this->assertSame(['kind' => 'windows', 'user' => 'backup2', 'domain' => 'OFFICE', 'password' => 'p@ss'],
            array_intersect_key($new, ['kind' => 1, 'user' => 1, 'domain' => 1, 'password' => 1]));
        $destinations = $form->task()['destinations'];
        $this->assertSame($new['id'], $destinations[1]['credential_id']);
        $this->assertMatchesRegularExpression('/^[0-9a-f-]{36}$/', $destinations[1]['id'], 'new items get an id');
        $this->assertSame('Backups\\PC', $destinations[2]['path'], 'a USB disk is found by label: the drive letter goes');
        $this->assertSame([self::CRED => 'new-password'], $form->replacedSecrets);
        $this->assertArrayNotHasKey('_cred', $destinations[1], 'form-only fields never reach the task');

        $post['destinations'][1]['cred_password'] = '';
        $this->assertContains('task_form.error.cred_password', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));
        $template = TaskForm::parse($task, $post, $this->credentials(), true);
        $this->assertNotContains('task_form.error.cred_password', array_column($template->errors, 'key'), 'templates keep no passwords');
        $this->assertSame([], $template->replacedSecrets);
    }

    public function testArchivePassword(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['archive'] = ['format' => 'zip', 'level' => '5', 'encrypt' => '1', 'password_credential' => ''];
        $this->assertContains('task_form.error.archive_password', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));

        $post['archive']['password_credential'] = 'new';
        $post['archive']['password'] = 'archive-secret';
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $id = $form->task()['archive']['password_credential_id'];
        $this->assertSame('archive_password', $form->newCredentials[$id]['kind']);

        $post['archive']['encrypt'] = '';
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->newCredentials, 'without encryption a typed password is not needed');
        $this->assertSame([], array_diff(TaskForm::credentialRefs($form->task()), [self::CRED]));
    }

    public function testSevenZipOptionsKeepManualValuesUntilSetToAuto(): void
    {
        $task = $this->task();
        $task['archive']['format'] = '7z';
        $post = self::formFor($task);
        $options = ['seven_zip_dictionary_bytes' => 33_554_432, 'seven_zip_threads' => 4];
        $archive = TaskForm::parse($task, $post, $this->credentials())->task()['archive'];
        $this->assertSame([], array_intersect_key($archive, $options), 'a task without tuning stays automatic');

        $post['archive'] += array_map('strval', $options);
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $task = $form->task();
        $this->assertSame($options, array_intersect_key($task['archive'], $options));
        $this->assertSame($task['archive'], TaskForm::parse($task, self::formFor($task), $this->credentials())->task()['archive'],
            'a form opened before these controls existed keeps the settings');

        $post['archive'] = array_replace($post['archive'], array_fill_keys(array_keys($options), ''));
        foreach ([['zip', '5'], ['none', '5'], ['7z', '0']] as [$format, $level]) {
            $post['archive']['format'] = $format;
            $post['archive']['level'] = $level;
            $form = TaskForm::parse($task, $post, $this->credentials());
            $this->assertSame([], $form->errors);
            $this->assertSame($options, array_intersect_key($form->task()['archive'], $options), 'hidden values do not replace saved tuning');
        }

        $post['archive']['level'] = '5';
        $form = TaskForm::parse($task, $post, $this->credentials(), template: true);
        $this->assertSame([], $form->errors);
        $this->assertSame([], array_intersect_key($form->task()['archive'], $options), 'Auto clears the overrides');
    }

    public function testSevenZipOptionsUseTheClientsLimits(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['archive']['format'] = '7z';
        foreach ([[4096, 1], [1_073_741_824, 256]] as [$dictionary, $threads]) {
            $post['archive']['seven_zip_dictionary_bytes'] = (string) $dictionary;
            $post['archive']['seven_zip_threads'] = (string) $threads;
            $form = TaskForm::parse($task, $post, $this->credentials(), template: true);
            $this->assertSame([], $form->errors);
            $this->assertSame($dictionary, $form->task()['archive']['seven_zip_dictionary_bytes']);
            $this->assertSame($threads, $form->task()['archive']['seven_zip_threads']);
        }

        foreach ([['2048', '0'], ['6144', '257'], ['2147483648', '2.5'], [['4096'], ['4']]] as [$dictionary, $threads]) {
            $post['archive']['seven_zip_dictionary_bytes'] = $dictionary;
            $post['archive']['seven_zip_threads'] = $threads;
            $form = TaskForm::parse($task, $post, $this->credentials());
            $this->assertSame(['task_form.error.seven_zip_dictionary', 'task_form.error.range'], array_column($form->errors, 'key'));
        }
    }

    public function testUnknownSourceKindIsKeptAsItWas(): void
    {
        $task = $this->task();
        $remote = ['id' => '33333333-3333-4333-8333-333333333333', 'kind' => 'remote_ssh', 'host' => 'vps.example.org', 'presets' => ['sites']];
        $task['sources'][] = $remote;
        $post = self::formFor($task);
        $post['sources'][1] = ['id' => $remote['id'], 'kind' => 'folder', 'path' => 'ignored'];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $this->assertSame($remote, $form->task()['sources'][1]);
    }

    public function testTaskWithDatabasesNeedsNoFileSources(): void
    {
        $db = '66666666-6666-4666-8666-666666666666';
        $task = $this->task();
        $task['sources'] = [];
        $task['db_servers'] = [['id' => '77777777-7777-4777-8777-777777777777', 'engine' => 'mariadb', 'host' => '127.0.0.1',
                                'port' => 3306, 'credential_id' => $db, 'databases' => ['*']]];
        $credentials = $this->credentials() + [$db => ['id' => $db, 'kind' => 'db', 'user' => 'backup', 'domain' => null, 'has_secret' => false]];
        $form = TaskForm::parse($task, self::formFor($task), $credentials);
        $this->assertSame([], $form->errors, 'database servers are enough to have something to copy');
        $this->assertSame($task['db_servers'], $form->task()['db_servers'], 'the editor keeps database servers as they are');
        $this->assertContains($db, TaskForm::credentialRefs($form->task()), 'accounts of database servers are references too');

        $task['db_servers'] = [];
        $form = TaskForm::parse($task, self::formFor($task), $credentials);
        $this->assertContains('task_form.error.no_sources', array_column($form->errors, 'key'));
    }

    public function testDatabaseSourcesSurviveAnEditAndLegacyOnlyTakesTheOriginalEngines(): void
    {
        $task = $this->task();
        $task['sources'] = [];
        $task['db_servers'] = [
            ['engine' => 'mssql', 'backup_directory' => 'C:\\staging', 'all_databases' => false, 'include' => ['accounting']],
            ['engine' => 'sqlite', 'database_path' => '/var/lib/apps/notes.db'],
            ['engine' => 'firebird', 'database_path' => 'warehouse'],
            ['engine' => 'oracle', 'service_name' => 'TESTPDB', 'directory_object' => 'EXPORTS', 'backup_directory' => '/srv/exports'],
            ['engine' => 'mongodb', 'all_databases' => true, 'exclude' => ['test']],
            ['engine' => 'future_provider', 'options' => ['opt' => 'kept']],
        ];
        $post = self::formFor($task);
        $post['db_servers'] = [['engine' => 'mysql']];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $this->assertSame($task['db_servers'], $form->task()['db_servers']);
        foreach (['', 'linux', 'macos'] as $edition) {
            $this->assertNull(TaskForm::databaseError($task, $edition));
        }
        $old = [['engine' => 'postgresql'], ['engine' => 'mysql'], ['engine' => 'mariadb']];
        $this->assertNull(TaskForm::databaseError(['db_servers' => $old], 'legacy'));
        foreach ($task['db_servers'] as $database) {
            $this->assertSame('db.unsupported_legacy', TaskForm::databaseError(['db_servers' => [...$old, $database]], 'legacy'));
        }
    }

    public function testCloudDriveTakesOnlyAnAccountConnectedOnTheMachine(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['destinations'][] = ['id' => '', 'kind' => 'yadisk', 'path' => '/office/pc01/', 'credential' => self::CLOUD, 'part_mb' => '900',
                                   'speed_limit_mbps' => '0'];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $cloud = $form->task()['destinations'][1];
        $this->assertSame(['yadisk', 'office/pc01', 900, self::CLOUD], [$cloud['kind'], $cloud['path'], $cloud['part_mb'], $cloud['credential_id']]);
        $this->assertSame([], $form->newCredentials);

        // No account, a new one typed in, or an account of another service: connect it on the machine.
        foreach (['', 'new', self::CRED] as $choice) {
            $post['destinations'][1]['credential'] = $choice;
            $post['destinations'][1]['cred_user'] = 'someone';
            $post['destinations'][1]['cred_password'] = 'secret';
            $form = TaskForm::parse($task, $post, $this->credentials());
            $this->assertSame(['task_form.error.cloud_account'], array_column($form->errors, 'key'), "choice '$choice'");
            $this->assertSame([], $form->newCredentials);
        }

        // 7z cannot go there, and neither can a mirror.
        $post['destinations'][1]['credential'] = self::CLOUD;
        $post['archive']['format'] = '7z';
        $keys = array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key');
        $this->assertSame(['task_form.error.7z'], $keys);
        $post['backup_type'] = 'mirror';
        $post['mirror_mode'] = 'exact';
        $keys = array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key');
        $this->assertSame(['task_form.error.cloud_mirror'], $keys);
    }

    public function testWormOfANasTakesOnlySetsThatAreNeverOverwritten(): void
    {
        $task = $this->task();
        $task['layout']['separate_folders'] = true;
        $post = self::formFor($task);
        $post['destinations'][0]['worm_days'] = '7';
        $post['destinations'][0]['worm_lock_hours'] = '3';
        $post['destinations'][] = ['id' => '', 'kind' => 'sftp', 'host' => 'backup.example.org', 'path' => 'pc01', 'credential' => '',
                                   'worm_days' => '7', 'worm_lock_hours' => '3', 'speed_limit_mbps' => '0'];
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertNotContains('task_form.error.worm_needs_sets', array_column($form->errors, 'key'));
        $destinations = $form->task()['destinations'];
        $this->assertSame([7, 3], [$destinations[0]['worm_days'], $destinations[0]['worm_lock_hours']]);
        $this->assertArrayNotHasKey('worm_days', $destinations[1], 'only folders, shares and USB disks state WORM');

        // Saved without WORM again: the fields stay, set to nothing.
        $post['destinations'][0]['worm_days'] = '0';
        $again = TaskForm::parse($form->task(), $post, $this->credentials())->task()['destinations'][0];
        $this->assertSame([0, 0], [$again['worm_days'], $again['worm_lock_hours']]);

        // A shared folder and a mirror replace files; archives do not.
        $post['destinations'][0]['worm_days'] = '7';
        $post['layout']['separate_folders'] = '';
        $error = array_values(array_filter(TaskForm::parse($task, $post, $this->credentials())->errors,
            fn($e) => $e['key'] === 'task_form.error.worm_needs_sets'));
        $this->assertCount(1, $error);
        $this->assertSame(['what' => ['key' => 'task_form.destination', 'params' => ['n' => 1]], 'days' => 7], $error[0]['params']);
        $post['archive']['format'] = 'zip';
        $this->assertNotContains('task_form.error.worm_needs_sets', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));
        $post['archive']['format'] = 'none';
        $post['layout']['separate_folders'] = '1';
        $post['backup_type'] = 'mirror';
        $post['mirror_mode'] = 'exact';
        $this->assertContains('task_form.error.worm_needs_sets', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));
    }

    public function testObjectLockIsEditableOnlyForS3AndRequiresSeparateCopies(): void
    {
        $task = $this->task();
        $task['layout']['separate_folders'] = true;
        $task['retention']['mode'] = 'none';
        $post = self::formFor($task);
        $post['destinations'][0] = array_replace($post['destinations'][0], [
            'kind' => 's3', 'path' => 'backups', 'bucket' => 'custos-backups',
            'object_lock_days' => '7', 'object_lock_mode' => 'compliance',
        ]);
        $form = TaskForm::parse($task, $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $saved = $form->task();
        $this->assertSame(7, $saved['destinations'][0]['object_lock_days']);
        $this->assertSame('compliance', $saved['destinations'][0]['object_lock_mode']);

        $legacy = $post;
        unset($legacy['destinations'][0]['object_lock_days'], $legacy['destinations'][0]['object_lock_mode']);
        $this->assertSame($saved['destinations'], TaskForm::parse($saved, $legacy, $this->credentials())->task()['destinations']);

        $errorKeys = fn(array $post) => array_column(TaskForm::parse($saved, $post, $this->credentials())->errors, 'key');
        $post['layout']['separate_folders'] = '0';
        $this->assertContains('task_form.error.lock_needs_sets', $errorKeys($post));
        $post['archive']['format'] = 'zip';
        $this->assertNotContains('task_form.error.lock_needs_sets', $errorKeys($post));
        $this->assertContains('task_form.error.lock_needs_sets', $errorKeys(array_replace($post, ['backup_type' => 'mirror'])));
        $post['retention'] = ['mode' => 'age', 'max_age_days' => '6'];
        $this->assertContains('task_form.error.lock_retention', $errorKeys($post));
        $post['destinations'][0]['object_lock_days'] = '36501';
        $post['destinations'][0]['object_lock_mode'] = 'unknown';
        $invalid = $errorKeys($post);
        $this->assertContains('task_form.error.range', $invalid);
        $this->assertContains('task_form.error.object_lock_mode', $invalid);

        $post['destinations'][0]['object_lock_days'] = '0';
        $off = TaskForm::parse($saved, $post, $this->credentials())->task()['destinations'][0];
        $this->assertSame(0, $off['object_lock_days']);
        $this->assertNull($off['object_lock_mode']);

        $post['destinations'][0]['kind'] = 'local';
        $post['destinations'][0]['path'] = '/mnt/backup';
        $post['destinations'][0]['object_lock_days'] = '7';
        $local = TaskForm::parse($saved, $post, $this->credentials())->task()['destinations'][0];
        $this->assertArrayNotHasKey('object_lock_days', $local);
        $this->assertArrayNotHasKey('object_lock_mode', $local);
    }

    public function testWebDavAddressAndPortStayInTheirOriginalFields(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['destinations'][0]['kind'] = 'webdav';
        foreach ([['https://cloud.example.org:8443/remote.php/dav/files/backup', '443', 443],
                  ['nas.example.org', '80', 80], ['http://[::1]:8080/dav', '', null]] as [$address, $port, $savedPort]) {
            $post['destinations'][0]['host'] = $address;
            $post['destinations'][0]['port'] = $port;
            $form = TaskForm::parse($task, $post, $this->credentials());
            $this->assertSame([], $form->errors, $address);
            $saved = $form->task()['destinations'][0];
            $this->assertSame($address, $saved['host']);
            $this->assertSame($savedPort, $saved['port']);
        }

        foreach (['', 'ftp://nas.example.org/dav', 'https://', 'https://wrong host/dav'] as $address) {
            $post['destinations'][0]['host'] = $address;
            $this->assertContains('task_form.error.webdav_address', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));
        }

        // An existing address that the PHP URL parser cannot verify remains editable on other fields.
        $task['destinations'][0]['kind'] = 'webdav';
        $task['destinations'][0]['host'] = 'https:///nas.example.org/dav';
        $legacy = TaskForm::parse($task, self::formFor($task), $this->credentials());
        $this->assertSame([], $legacy->errors);
        $this->assertSame('https:///nas.example.org/dav', $legacy->task()['destinations'][0]['host']);
    }

    public function testRetentionShorterThanWormIsNotSaved(): void
    {
        $task = $this->task();
        $task['layout']['separate_folders'] = true;
        $task['backup_type'] = 'full';
        $task['schedule'] = array_replace($task['schedule'], ['type' => 'daily', 'times' => ['21:00'], 'days_of_week' => [1, 2, 3, 4, 5, 6, 7]]);
        $task['retention'] = array_replace($task['retention'], ['mode' => 'count', 'keep_full' => 3]);
        $post = self::formFor($task);
        $post['destinations'][0]['worm_days'] = '7';
        $post['destinations'][0]['worm_lock_hours'] = '3';
        $keys = fn(array $post) => array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key');
        $this->assertContains('task_form.error.worm_retention', $keys($post));

        $post['retention']['keep_full'] = '8';
        $this->assertNotContains('task_form.error.worm_retention', $keys($post));
    }

    public function testSpeedIsTypedInMegabytesAndKeptInKilobytes(): void
    {
        $task = $this->task();
        $task['destinations'][0]['speed_limit_kbps'] = 500;
        $this->assertSame('0.5', TaskForm::speedMbps(500));
        $this->assertSame('2', TaskForm::speedMbps(2048));
        $this->assertSame('0.1', TaskForm::speedMbps(20), 'a small limit does not show as "no limit"');
        $this->assertSame('0', TaskForm::speedMbps(0));

        // Left as shown, the stored limit stays: 0.5 MB/s would be 512 KB/s.
        $post = self::formFor($task);
        $this->assertSame('0.5', $post['destinations'][0]['speed_limit_mbps']);
        $speed = fn(array $post) => TaskForm::parse($task, $post, $this->credentials())->task()['destinations'][0]['speed_limit_kbps'];
        $this->assertSame(500, $speed($post));

        $post['destinations'][0]['speed_limit_mbps'] = '1,5';
        $this->assertSame(1536, $speed($post));
        $post['destinations'][0]['speed_limit_mbps'] = '0';
        $this->assertSame(0, $speed($post));
        $post['destinations'][0]['speed_limit_mbps'] = '';
        $this->assertSame(0, $speed($post));

        // A page opened before the update still sends KB/s.
        unset($post['destinations'][0]['speed_limit_mbps']);
        $post['destinations'][0]['speed_limit_kbps'] = '300';
        $this->assertSame(300, $speed($post));

        unset($post['destinations'][0]['speed_limit_kbps']);
        foreach (['-1', 'fast', '10000'] as $bad) {
            $post['destinations'][0]['speed_limit_mbps'] = $bad;
            $this->assertContains('task_form.error.speed', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'), $bad);
        }
    }

    public function testIntervalSchedulesKeepSelectedWeekdaysAndDefaultToEveryDay(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['schedule']['type'] = 'interval';
        $post['schedule']['interval_minutes'] = '30';
        $post['schedule']['days_of_week'] = ['5', '1', '5'];

        $form = TaskForm::parse($task, $post, $this->credentials());

        $this->assertSame([], $form->errors);
        $this->assertSame([1, 5], $form->task()['schedule']['days_of_week']);
        $this->assertSame(30, $form->task()['schedule']['interval_minutes']);

        unset($post['schedule']['days_of_week']);
        $post['schedule']['weekdays_shown'] = '1';
        $empty = TaskForm::parse($form->task(), $post, $this->credentials());
        $this->assertContains('task_form.error.no_weekdays', array_column($empty->errors, 'key'));
        $this->assertTrue($empty->view['schedule']['_empty_selection']);
        unset($post['schedule']['weekdays_shown']);
        $form = TaskForm::parse($form->task(), $post, $this->credentials());

        $this->assertSame([], $form->errors);
        $this->assertSame([], $form->task()['schedule']['days_of_week']);

        $post['schedule']['days_of_week'] = array_map('strval', range(1, 7));
        $form = TaskForm::parse($form->task(), $post, $this->credentials());
        $this->assertSame([], $form->errors);
        $this->assertSame([], $form->task()['schedule']['days_of_week']);
    }

    public function testTheThirtyFirstIsTheLastDayOfTheMonth(): void
    {
        // A month without the chosen day runs on its last day, so 31 and "last day" are one choice.
        $task = $this->task();
        $post = self::formFor($task);
        $post['schedule']['type'] = 'monthly';
        $post['schedule']['days_of_month'] = ['31', '15', '-1', '29', '32', '0'];
        $post['force_full']['month_day'] = '31';

        $form = TaskForm::parse($task, $post, $this->credentials());

        $this->assertSame([], $form->errors);
        $this->assertSame([15, 29, -1], $form->task()['schedule']['days_of_month']);
        $this->assertSame(-1, $form->task()['force_full']['month_day']);

        $post['schedule']['days_of_month'] = [];
        $this->assertContains('task_form.error.no_month_days', array_column(TaskForm::parse($task, $post, $this->credentials())->errors, 'key'));
    }

    public function testDisconnectAfterIsNotInTheEditorAndStaysAsItWas(): void
    {
        $task = $this->task();
        $task['destinations'][0]['disconnect_after'] = false;
        $post = self::formFor($task);
        $post['destinations'][] = ['id' => '', 'kind' => 'local', 'path' => 'D:\\Backup', 'credential' => '', 'speed_limit_mbps' => '0'];

        $form = TaskForm::parse($task, $post, $this->credentials());

        $this->assertSame([], $form->errors);
        $this->assertFalse($form->task()['destinations'][0]['disconnect_after'], 'an old value is kept, the box is gone');
        $this->assertTrue($form->task()['destinations'][1]['disconnect_after'], 'a new destination gets the default');
    }

    public function testMachineWithTheEditionForWindows7HasNoCloudDrives(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['destinations'][] = ['id' => '', 'kind' => 'yadisk', 'path' => 'office', 'credential' => self::CLOUD, 'part_mb' => '0', 'speed_limit_mbps' => '0'];
        $this->assertSame([], TaskForm::parse($task, $post, $this->credentials())->errors);
        $form = TaskForm::parse($task, $post, $this->credentials(), withoutCloud: 'legacy');
        $this->assertContains('task_form.error.cloud_legacy', array_column($form->errors, 'key'));
        $this->assertSame([], TaskForm::parse($task, self::formFor($task), $this->credentials(), withoutCloud: 'legacy')->errors, 'other destinations stay');
        // CUSTOS for Linux has none either, and says so in its own words.
        $form = TaskForm::parse($task, $post, $this->credentials(), withoutCloud: 'linux');
        $this->assertContains('task_form.error.cloud_linux', array_column($form->errors, 'key'));

        $this->assertSame(TaskForm::DESTINATION_KINDS, TaskForm::destinationKinds(null));
        $this->assertSame(['local', 'unc', 'usb', 'ftp', 'ftps', 'sftp', 's3', 'webdav'], TaskForm::destinationKinds('legacy'));
        $this->assertSame(TaskForm::destinationKinds('legacy'), TaskForm::destinationKinds('linux'));
        $this->assertSame(['yadisk'], TaskForm::cloudKinds($form->view));
        $this->assertSame([], TaskForm::cloudKinds($task));
    }

    public function testCloudDriveInATemplateNamesNoAccount(): void
    {
        $task = $this->task();
        $post = self::formFor($task);
        $post['destinations'][] = ['id' => '', 'kind' => 'gdrive', 'path' => 'office', 'credential' => '', 'part_mb' => '0', 'speed_limit_mbps' => '0'];
        $form = TaskForm::parse($task, $post, $this->credentials(), template: true);
        $this->assertSame([], $form->errors);
        $this->assertNull($form->task()['destinations'][1]['credential_id'], 'each machine takes its own connected account');
    }

    public function testDiffMatchesListItemsById(): void
    {
        $old = $this->task();
        $new = $old;
        array_unshift($new['sources'], ['id' => '44444444-4444-4444-8444-444444444444', 'kind' => 'folder', 'path' => 'C:\\New', 'credential_id' => null, 'recursive' => true]);
        $new['schedule']['times'] = ['01:00'];
        $new['revision'] = 99;
        $diff = TaskDiff::compare($old, $new);
        $paths = array_column($diff, 'path');
        $this->assertContains('schedule.times', $paths);
        $this->assertContains('sources[44444444].path', $paths);
        $this->assertNotContains('revision', $paths);
        $this->assertSame([], array_values(array_filter($paths, fn($p) => str_starts_with($p, 'sources[aaaaaaaa]'))),
            'the source that was first before is not reported as changed');
    }

    // ---- helpers ----

    private function credentials(): array
    {
        return [
            self::CRED => ['id' => self::CRED, 'kind' => 'windows', 'user' => 'svc-backup', 'domain' => '.', 'has_secret' => true],
            self::ARCHIVE => ['id' => self::ARCHIVE, 'kind' => 'archive_password', 'user' => '', 'domain' => null, 'has_secret' => true],
            self::CLOUD => ['id' => self::CLOUD, 'kind' => 'yadisk', 'user' => 'backup.office', 'domain' => null, 'has_secret' => true],
        ];
    }

    public function testSshSourceRemainsEditableWithoutAllowingUnsupportedCombinations(): void
    {
        $task = $this->task();
        $task['sources'] = [['id' => '33333333-3333-4333-8333-333333333333', 'kind' => 'ssh', 'host' => 'example.org']];
        $post = self::formFor($task);
        $errors = fn($data, $form) => array_column(TaskForm::parse($data, $form, $this->credentials())->errors, 'key');
        $this->assertSame([], $errors($task, $post));
        $this->assertSame(['task_form.error.ssh_mirror'],
            $errors($task, array_replace($post, ['backup_type' => 'mirror', 'mirror_mode' => 'safe'])));
        $this->assertSame(['task_form.error.ssh_only'], $errors(array_replace($task, ['db_servers' => [['kind' => 'mysql']]]), $post));
        $post['sources'][] = ['kind' => 'folder', 'path' => '/var/local'];
        $this->assertSame(['task_form.error.ssh_only'], $errors($task, $post));
    }

    private function task(): array
    {
        $task = TaskForm::defaults();
        $task['id'] = '55555555-5555-4555-8555-555555555555';
        $task['revision'] = 3;
        $task['updated_at'] = '2026-10-12T10:00:00Z';
        $task['updated_by'] = 'local:OFFICE\\admin';
        $task['name'] = 'Documents';
        $task['sources'] = [['id' => 'aaaaaaaa-0000-4000-8000-000000000001', 'kind' => 'folder', 'path' => 'D:\\Data', 'credential_id' => null, 'recursive' => true]];
        $task['destinations'] = [[
            'id' => 'bbbbbbbb-0000-4000-8000-000000000002', 'kind' => 'unc', 'path' => '\\\\fileserver\\backup', 'usb_label' => null,
            'host' => null, 'port' => null, 'endpoint' => null, 'bucket' => null, 'region' => null, 'credential_id' => self::CRED,
            'disconnect_after' => true, 'speed_limit_kbps' => 0, 'future' => ['x' => 1],
        ]];
        $task['events']['pre'] = [['kind' => 'service_stop', 'command' => '', 'args' => '', 'timeout_s' => 600, 'service' => 'AccountingSrv']];
        $task['events']['future_object'] = TaskEdits::EMPTY_OBJECT;
        $task['future_field'] = 'kept';
        return $task;
    }

    /** What a browser sends for the editor showing $task (templates/tasks/_form.php). */
    public static function formFor(array $task): array
    {
        $bool = fn($v) => $v ? '1' : '';
        $post = [
            'name' => $task['name'], 'enabled' => $bool($task['enabled']), 'comment' => $task['comment'], 'priority' => (string) $task['priority'],
            'backup_type' => $task['backup_type'], 'mirror_mode' => (string) $task['mirror_mode'],
            'force_full' => ['every_runs' => (string) $task['force_full']['every_runs'], 'weekday' => (string) $task['force_full']['weekday'],
                             'month_day' => (string) $task['force_full']['month_day']],
            'filters' => ['include' => implode("\n", $task['filters']['include']), 'exclude' => implode("\n", $task['filters']['exclude']),
                          'exclude_dirs' => implode("\n", $task['filters']['exclude_dirs'])],
            'layout' => ['name_template' => $task['layout']['name_template']],
            'archive' => ['format' => $task['archive']['format'], 'level' => (string) $task['archive']['level'], 'split_mb' => (string) $task['archive']['split_mb'],
                          'encrypt' => $bool($task['archive']['encrypt']), 'encrypt_names' => $bool($task['archive']['encrypt_names']),
                          'password_credential' => (string) $task['archive']['password_credential_id']],
            'verify' => ['every_runs' => (string) $task['verify']['every_runs'], 'stored_every_days' => (string) $task['verify']['stored_every_days']],
            'retention' => ['mode' => $task['retention']['mode'], 'keep_full' => (string) $task['retention']['keep_full'],
                            'max_age_days' => (string) $task['retention']['max_age_days'], 'safe_mirror_days' => (string) $task['retention']['safe_mirror_days'],
                            'gfs' => array_map('strval', $task['retention']['gfs'])],
            'schedule' => ['type' => $task['schedule']['type'], 'times' => implode(', ', $task['schedule']['times']),
                           'days_of_week' => array_map('strval', $task['schedule']['days_of_week']),
                           'days_of_month' => array_map('strval', $task['schedule']['days_of_month']),
                           'interval_minutes' => (string) $task['schedule']['interval_minutes'], 'catch_up' => $bool($task['schedule']['catch_up'])],
            'vss' => ['enabled' => $bool($task['vss']['enabled']), 'on_failure' => $task['vss']['on_failure']],
            'copy' => ['preserve_acl' => $bool($task['copy']['preserve_acl']), 'read_retries' => (string) $task['copy']['read_retries']],
            'events' => ['abort_on_pre_failure' => $bool($task['events']['abort_on_pre_failure']), 'after' => $task['events']['after']],
            'log_level' => $task['log_level'],
        ];
        foreach (['skip_hidden', 'skip_system', 'skip_temp'] as $k) {
            $post['filters'][$k] = $bool($task['filters'][$k]);
        }
        foreach (['separate_folders', 'keep_top_dir', 'delete_empty_dirs'] as $k) {
            $post['layout'][$k] = $bool($task['layout'][$k]);
        }
        foreach ($task['sources'] as $s) {
            $post['sources'][] = ['id' => $s['id'], 'kind' => $s['kind'] ?? '', 'path' => $s['path'] ?? '', 'recursive' => $bool($s['recursive'] ?? false),
                                  'credential' => (string) ($s['credential_id'] ?? '')];
        }
        foreach ($task['destinations'] as $d) {
            $row = ['id' => $d['id'], 'kind' => $d['kind'], 'credential' => (string) $d['credential_id'],
                    'speed_limit_mbps' => TaskForm::speedMbps((int) $d['speed_limit_kbps'])];
            foreach (['path', 'usb_label', 'host', 'port', 'endpoint', 'bucket', 'region'] as $k) {
                $row[$k] = (string) $d[$k];
            }
            $row['worm_days'] = (string) ($d['worm_days'] ?? 0);
            $row['worm_lock_hours'] = (string) (($d['worm_days'] ?? 0) > 0 ? $d['worm_lock_hours'] : TaskForm::DEFAULT_WORM_LOCK_HOURS);
            $post['destinations'][] = $row;
        }
        foreach (['pre', 'post'] as $when) {
            foreach ($task['events'][$when] as $e) {
                $post['events'][$when][] = ['kind' => $e['kind'], 'command' => (string) $e['command'], 'args' => (string) $e['args'],
                                            'timeout_s' => (string) $e['timeout_s'], 'service' => (string) $e['service']];
            }
        }
        return $post;
    }
}
