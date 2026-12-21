# Exercise two installed services over the desktop client's IPC protocol on a disposable runner.
$ErrorActionPreference = 'Stop'

function Invoke-CustosRequest($Connection, $Method, $Data = @{}) {
    $pipe = $Connection.Pipe
    $id = ++$Connection.Sequence
    $request = @{kind='request'; id=$id; method=$Method; data=$Data}
    $bytes = [Text.Encoding]::UTF8.GetBytes(($request | ConvertTo-Json -Depth 16 -Compress -WarningAction Stop))
    $timeout = [Threading.CancellationTokenSource]::new(60000)
    try {
        $token = $timeout.Token
        [void]$pipe.WriteAsync([BitConverter]::GetBytes($bytes.Length), 0, 4, $token).GetAwaiter().GetResult()
        [void]$pipe.WriteAsync($bytes, 0, $bytes.Length, $token).GetAwaiter().GetResult()
        $size = [byte[]]::new(4)
        do {
            [void]$pipe.ReadExactlyAsync($size, 0, 4, $token).AsTask().GetAwaiter().GetResult()
            $length = [BitConverter]::ToInt32($size, 0)
            if ($length -lt 1 -or $length -gt 16MB) { throw 'Invalid frame size.' }
            $buffer = [byte[]]::new($length)
            [void]$pipe.ReadExactlyAsync($buffer, 0, $length, $token).AsTask().GetAwaiter().GetResult()
            $reply = [Text.Encoding]::UTF8.GetString($buffer) | ConvertFrom-Json -AsHashtable
        } while ($reply.kind -eq 'event')
    } catch {
        # Neither JSON nor service error messages belong in the log.
        throw "IPC transport or decoding failed for $Method."
    } finally { $timeout.Dispose() }
    if ($reply.kind -ne 'response' -or $reply.id -ne $id -or $reply.error -or $null -eq $reply.data) {
        throw "Invalid or unsuccessful reply to $Method."
    }
    return $reply.data
}

function Assert-LegacyInstall($Version) {
    # Both editions use the same service name, pipe and installer AppId.
    $dir = Join-Path ${env:ProgramFiles(x86)} 'CUSTOS'
    $service = Get-CimInstance Win32_Service -Filter "Name = 'CustosService'"
    if ($service.PathName.Trim('"') -ne (Join-Path $dir 'CustosService.exe') -or
        (Test-Path -LiteralPath "$dir/custos-snapshot-parser.exe")) {
        throw "Expected the Legacy installation for $Version."
    }
    foreach ($name in 'CustosService.exe', 'Custos.exe', '7z.dll', 'e_sqlite3.dll') {
        $bytes = [IO.File]::ReadAllBytes((Join-Path $dir $name))
        $offset = [BitConverter]::ToInt32($bytes, 0x3C)
        if ([BitConverter]::ToUInt32($bytes, $offset) -ne 0x4550 -or
            [BitConverter]::ToUInt16($bytes, $offset + 4) -ne 0x014C) {
            throw "Expected an x86 binary for $name in $Version."
        }
    }
    Write-Host "Verified the Legacy x86 service path and binaries for $Version."
    if ($Version -ne $env:VERSION) { return }

    # Compare the upgraded tree to the manifest already verified against this build's ZIP.
    $zip = Join-Path $PWD "client/artifacts-legacy/update/custos-legacy-$Version.zip"
    $package = [IO.Compression.ZipFile]::OpenRead($zip)
    try {
        $reader = [IO.StreamReader]::new($package.GetEntry('manifest.json').Open())
        try { $files = ($reader.ReadToEnd() | ConvertFrom-Json).files } finally { $reader.Dispose() }
        foreach ($file in $files) {
            if ((Get-FileHash -LiteralPath (Join-Path $dir $file.path)).Hash -ne $file.sha256) {
                throw "Installed $($file.path) differs from the Legacy update ZIP."
            }
        }
        Write-Host "Verified $($files.Count) installed files against the Legacy update ZIP."
    } finally { $package.Dispose() }
}

function Open-CustosService($Version, [switch]$Legacy) {
    $prefix = if ($Legacy) { 'CUSTOS-Legacy-Setup' } else { 'CUSTOS-Setup' }
    $setup = Join-Path $PWD "packages/$prefix-$Version.exe"
    $result = Start-Process $setup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
    if ($result.ExitCode -ne 0) { throw "Setup $Version failed with code $($result.ExitCode)." }
    (Get-Service CustosService).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
    if ($Legacy) { Assert-LegacyInstall $Version }
    # Use the same access rights and impersonation level as the desktop client.
    $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'custos', [IO.Pipes.PipeAccessRights]::ReadWrite,
        [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification,
        [IO.HandleInheritability]::None)
    try {
        $pipe.Connect(60000)
        $connection = @{Pipe=$pipe; Sequence=0}
        $hello = Invoke-CustosRequest $connection hello @{protocol=1; client_version=$Version}
        if ($hello.protocol -ne 1 -or $hello.state -ne 'running' -or $hello.service_version -ne $Version -or !$hello.is_admin) {
            throw "Expected an administrator connection to service $Version."
        }
        # agent.snapshot waits for LinkStore.Load, even on a standalone installation.
        $connection.Snapshot = Invoke-CustosRequest $connection agent.snapshot
        if (!$connection.Snapshot.server.agent_fingerprint) { throw "No active agent key on $Version." }
        Write-Host "Service $Version is running and has loaded its key."
        return $connection
    } catch {
        $pipe.Dispose()
        throw
    }
}

function Assert-BackupState($Connection, $Snapshot, $Expected) {
    $task = $Snapshot.tasks[0]
    $state = $Snapshot.states[0]
    $credential = $Snapshot.credentials[0]
    if ($Snapshot.tasks.Count -ne 1 -or $Snapshot.states.Count -ne 1 -or $Snapshot.credentials.Count -ne 1 -or
        $task.id -ne $Expected.TaskId -or $task.revision -ne $Expected.Revision -or $task.name -ne 'Windows upgrade' -or
        !$task.enabled -or $task.schedule.type -ne 'manual' -or $task.backup_type -ne 'full' -or
        $task.sources.Count -ne 1 -or $task.sources[0].path -ne $Expected.Source -or $task.sources[0].kind -ne 'folder' -or
        $task.filters.include.Count -ne 1 -or $task.filters.include[0] -ne '*.bin' -or
        $task.destinations.Count -ne 1 -or $task.destinations[0].id -ne $Expected.DestinationId -or
        $task.destinations[0].kind -ne 'local' -or $task.destinations[0].path -ne $Expected.Copies -or
        $task.layout.keep_top_dir -or $task.vss.enabled -or $task.verify.every_runs -ne 1) {
        throw 'The saved task does not match the original definition.'
    }
    if ($task.archive.format -ne 'zip' -or !$task.archive.encrypt -or
        $task.archive.password_credential_id -ne $Expected.CredentialId -or $credential.id -ne $Expected.CredentialId -or
        $credential.kind -ne 'archive_password' -or $credential.user -ne 'Windows lab' -or !$credential.has_secret) {
        throw 'The encrypted task lost its password reference.'
    }

    $history = Invoke-CustosRequest $Connection history.get @{task_id=$Expected.TaskId}
    $run = $history.runs[0]
    if ($history.runs.Count -ne 1 -or $history.more -or $state.running -or $state.queued -or
        $state.task_id -ne $Expected.TaskId -or $state.last_run.run_id -ne $Expected.RunId -or
        $state.last_run.status -ne 'success' -or $run.task_id -ne $Expected.TaskId -or $run.run_id -ne $Expected.RunId -or
        $run.trigger -ne 'manual' -or $run.backup_type -ne 'full' -or $run.bytes_written -ne $Expected.ArchiveBytes -or
        !$run.finished_at -or $run.status -ne 'success' -or $run.errors -ne 0 -or $run.warnings -ne 0 -or
        $run.destinations.Count -ne 1 -or $run.destinations[0].destination_id -ne $Expected.DestinationId -or
        $run.destinations[0].status -ne 'success' -or $run.destinations[0].bytes -ne $Expected.ArchiveBytes -or
        !$run.verify.ok -or $run.verify.sets_checked -ne 1 -or $run.verify.failed_sets.Count) {
        throw 'Expected the original successful, verified backup in the task state and history.'
    }
}

function New-LabBackup($Connection, $Root) {
    if ($Connection.Snapshot.tasks.Count -or $Connection.Snapshot.credentials.Count) {
        throw 'Expected an empty installation.'
    }
    $source = Join-Path $Root 'source'
    $copies = Join-Path $Root 'copies'
    [void][IO.Directory]::CreateDirectory("$source/nested")
    [void][IO.Directory]::CreateDirectory($copies)
    [IO.File]::WriteAllBytes("$source/original.bin", [byte[]](0..255))
    [IO.File]::WriteAllText("$source/nested/Отчёт.bin", 'Данные до обновления')
    [IO.File]::WriteAllText("$source/excluded.csv", 'excluded')
    $expected = @{
        Source=$source; Copies=$copies
        Original=(Get-FileHash -LiteralPath "$source/original.bin").Hash
        Nested=(Get-FileHash -LiteralPath "$source/nested/Отчёт.bin").Hash
        Bytes=(Get-Item -LiteralPath "$source/original.bin").Length + (Get-Item -LiteralPath "$source/nested/Отчёт.bin").Length
    }

    # Only the old service receives a password, once. Keep it out of the expected results.
    $secret = (Invoke-CustosRequest $Connection credentials.save @{
        credential=@{kind='archive_password'; user='Windows lab'}
        password=[Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
    }).credential
    if (!$secret.id) { throw 'No credential ID.' }
    $task = (Invoke-CustosRequest $Connection tasks.save @{task=@{
        name='Windows upgrade'; backup_type='full'; schedule=@{type='manual'}
        sources=@(@{kind='folder'; path=$source}); filters=@{include=@('*.bin')}
        destinations=@(@{kind='local'; path=$copies})
        archive=@{format='zip'; encrypt=$true; password_credential_id=$secret.id}
        vss=@{enabled=$false}; layout=@{keep_top_dir=$false}; verify=@{every_runs=1}
    }}).task
    if (!$task.id -or !$task.destinations[0].id -or !(Invoke-CustosRequest $Connection tasks.run @{task_id=$task.id}).ok) {
        throw 'Could not start the original backup.'
    }

    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($timer.Elapsed.TotalSeconds -ge 90) { throw 'Timed out waiting for the original backup.' }
        Start-Sleep -Milliseconds 250
        $snapshot = Invoke-CustosRequest $Connection agent.snapshot
        $state = $snapshot.states[0]
        # A run ID can be persisted before the service marks the task as running.
    } while ($state.running -or $state.queued -or !$state.last_run.finished_at)

    if (!$state.last_run.run_id -or $state.last_run.status -ne 'success') { throw 'Original backup failed.' }
    $expected.TaskId = $task.id
    $expected.Revision = $task.revision
    $expected.CredentialId = $secret.id
    $expected.DestinationId = $task.destinations[0].id
    $expected.RunId = $state.last_run.run_id
    $archives = @(Get-ChildItem -LiteralPath $copies -Recurse -File -Filter '*.zip')
    if ($archives.Count -ne 1) { throw 'Expected one ZIP.' }
    $expected.Archive = $archives[0].FullName
    $expected.ArchiveBytes = $archives[0].Length
    $expected.Digest = (Get-FileHash -LiteralPath $expected.Archive).Hash
    Assert-BackupState $Connection $snapshot $expected
    $zip = [IO.Compression.ZipFile]::OpenRead($expected.Archive)
    try {
        # Directory entries have no payload and may be unencrypted.
        $files = @($zip.Entries | Where-Object Name)
        if ($files.Count -ne 3 -or $files.Name -notcontains 'custos-set.json' -or
            $files.Name -notcontains 'original.bin' -or $files.Name -notcontains 'Отчёт.bin' -or
            ($files | Where-Object { !$_.IsEncrypted })) {
            throw 'Expected two encrypted files and an encrypted manifest.'
        }
    } finally { $zip.Dispose() }
    [IO.File]::WriteAllText("$source/original.bin", 'changed after backup')
    Write-Host 'Created and verified an encrypted ZIP with two files and one successful run.'
    return $expected
}

function Test-LabRecovery($Connection, $Root, $Expected) {
    Assert-BackupState $Connection $Connection.Snapshot $Expected
    Write-Host 'The saved task, credential reference and original run survived the upgrade.'

    # A folder lookup cannot borrow the task password. Neither lookup supplies a password.
    $anonymous = Invoke-CustosRequest $Connection restore.list @{folder=$Expected.Copies}
    if ($anonymous.sets.Count -ne 0 -or $anonymous.problems.Count -ne 1 -or
        !$anonymous.problems[0].Contains($Expected.Archive, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Expected the service to skip this ZIP without its password.'
    }
    $listing = Invoke-CustosRequest $Connection restore.list @{task_id=$Expected.TaskId}
    $set = $listing.sets[0]
    if ($listing.problems.Count -or $listing.sets.Count -ne 1 -or $set.storage -ne 'zip' -or
        $set.location -ne $Expected.Archive -or $set.destination_id -ne $Expected.DestinationId -or
        $set.header.task_id -ne $Expected.TaskId -or $set.header.run_id -ne $Expected.RunId -or
        $set.header.backup_type -ne 'full' -or $set.header.set_file_count -ne 2 -or $set.header.set_bytes -ne $Expected.Bytes) {
        throw 'The original ZIP was not found through the saved task.'
    }
    Write-Host 'The encrypted ZIP was unreadable by folder alone and opened through its task.'

    $target = Join-Path $Root 'restored'
    [void](New-Item -Path $target -ItemType Directory)
    $job = Invoke-CustosRequest $Connection restore.start @{
        task_id=$Expected.TaskId; destination_id=$Expected.DestinationId; set_run_id=$Expected.RunId
        location=$set.location; where=$set.where; target_folder=$target
    }
    if (!$job.ok -or !$job.job_id -or !$job.log_file) { throw 'Restore was not accepted.' }
    $timer = [Diagnostics.Stopwatch]::StartNew()
    do {
        if ($timer.Elapsed.TotalSeconds -ge 90) { throw 'Restore timed out.' }
        Start-Sleep -Milliseconds 250
        $status = Invoke-CustosRequest $Connection restore.status
        if ($status.job_id -ne $job.job_id -or $status.log_file -ne $job.log_file -or
            $status.target -ne $target -or $status.set_name -ne $set.header.set_name) {
            throw 'Unexpected restore job.'
        }
    } while ($status.running)
    $result = $status.result
    if (!$status.finished_at -or $result.status -ne 'success' -or $result.files_restored -ne 2 -or
        $result.files_skipped -ne 0 -or $result.files_failed -ne 0 -or $result.warnings -ne 0 -or
        $result.bytes -ne $Expected.Bytes) {
        throw 'The restore did not finish cleanly.'
    }
    $source = $Expected.Source
    if (@(Get-ChildItem -LiteralPath $target -Recurse -File -Force).Count -ne 2 -or
        (Get-FileHash -LiteralPath "$target/original.bin").Hash -ne $Expected.Original -or
        (Get-FileHash -LiteralPath "$target/nested/Отчёт.bin").Hash -ne $Expected.Nested -or
        [IO.File]::ReadAllText("$source/original.bin") -cne 'changed after backup' -or
        [IO.File]::ReadAllText("$source/excluded.csv") -cne 'excluded' -or
        (Get-FileHash -LiteralPath "$source/nested/Отчёт.bin").Hash -ne $Expected.Nested -or
        (Get-FileHash -LiteralPath $Expected.Archive).Hash -ne $Expected.Digest) {
        throw 'Recovered files, source or archive did not match.'
    }
    Write-Host 'Restored both original files to a new folder without password input. Source and ZIP unchanged.'
}

function Test-WindowsUpgrade {
    param([switch]$Legacy)
    if (!$IsWindows -or $env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
        throw 'This installer test requires a disposable GitHub-hosted Windows runner.'
    }
    $key = "$env:ProgramData/CUSTOS/config/agent.key"
    if ((Test-Path -LiteralPath "$env:ProgramData/CUSTOS") -or
        (Test-Path -LiteralPath "$env:ProgramFiles/CUSTOS") -or
        (Test-Path -LiteralPath "${env:ProgramFiles(x86)}/CUSTOS") -or
        (Get-Service CustosService -ErrorAction SilentlyContinue) -or
        (Get-Process -Name Custos, CustosService -ErrorAction SilentlyContinue)) {
        throw 'Expected a clean Windows runner.'
    }
    $root = (New-Item -ItemType Directory -Path (Join-Path $env:RUNNER_TEMP ([Guid]::NewGuid().ToString('N')))).FullName
    $before = Open-CustosService $env:STABLE -Legacy:$Legacy
    try {
        $expected = New-LabBackup $before $root
        $digest = (Get-FileHash -LiteralPath $key).Hash
    } finally { $before.Pipe.Dispose() }

    $after = Open-CustosService $env:VERSION -Legacy:$Legacy
    try {
        # Keep both the protected file digest and the public fingerprint in memory.
        if ($before.Snapshot.server.agent_fingerprint -ne $after.Snapshot.server.agent_fingerprint -or
            $digest -ne (Get-FileHash -LiteralPath $key).Hash) {
            throw 'The Windows agent key changed during the upgrade.'
        }
        Write-Host 'The active agent identity and the encrypted key file were preserved.'
        Test-LabRecovery $after $root $expected
    } finally { $after.Pipe.Dispose() }
}
