param($Folder, $Service)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only' }
if (Get-Service CustosService -ErrorAction SilentlyContinue) { throw 'Unexpected service' }
$exe = Join-Path $PWD "$Folder\Custos.exe"
$agent = Join-Path $PWD "$Service\CustosService.exe"
$ui = $null
$conf = "$env:ProgramData\CUSTOS\config"
$src = 'C:\IdleTest\source'
$dest = 'C:\IdleTest\destination'
New-Item -ItemType Directory -Path $conf,$src,$dest | Out-Null
$bytes = [byte[]]::new(32768)
[Random]::new(171).NextBytes($bytes)
1..4096 | ForEach-Object { [IO.File]::WriteAllBytes("$src\f$_.bin",$bytes) }
@{config_revision=1; tasks=@(@{id=[guid]::NewGuid().ToString(); revision=1; name='IdleLabBackup'; enabled=$true; backup_type='full'; schedule=@{type='manual'}; vss=@{enabled=$false}; sources=@(@{id=[guid]::NewGuid().ToString(); kind='folder'; path=$src}); destinations=@(@{id=[guid]::NewGuid().ToString(); kind='local'; path=$dest})})} | ConvertTo-Json -Depth 10 | Set-Content -Encoding utf8NoBOM "$conf\tasks.json"
(Get-Content "$Folder\Custos.deps.json" -Raw | ConvertFrom-Json).libraries.psobject.Properties.Name | Where-Object { $_ -match '^(Avalonia/|runtimepack.*Core.App)' }
New-Service -Name CustosService -DisplayName CUSTOS -StartupType Manual -BinaryPathName ('"' + $agent + '"') | Out-Null
try {
    Start-Service CustosService
    function Test-Pipe { [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\custos' }
    for ($i=0; $i -lt 40 -and !(Test-Pipe); $i++) { Start-Sleep -Seconds 1 }
    if (!(Test-Pipe)) { throw 'Service not ready' }
    $ui = Start-Process $exe -PassThru
    Start-Sleep -Seconds 12
    $ui.Refresh()
    Write-Host "Before: PID=$($ui.Id) HWND=$($ui.MainWindowHandle)"
    if ($ui.MainWindowHandle -eq 0) { throw 'No window' }
    $work = Start-Process dotnet -ArgumentList '.\ipc\Activity.dll' -PassThru -RedirectStandardOutput 'activity.log' -RedirectStandardError 'error.log'
    for ($i=0; $i -lt 300 -and !$work.HasExited; $i++) {
      if (Test-Path activity.log) {
        if ((Get-Content activity.log) -contains 'ACTIVE') { Write-Host 'Closing to tray during active backup'; break }
      }
      Start-Sleep -Milliseconds 100
    }
    if (!$ui.CloseMainWindow()) { throw 'Cannot hide in tray' }
    if (!$work.WaitForExit(150000)) { throw 'Service client timed out' }
    Get-Content activity.log
    Get-Content error.log
    if ($work.ExitCode -ne 0) { throw 'Client could not verify backup' }
    Write-Host "Files: $(@(Get-ChildItem $dest -Recurse -File).Count)"
    Start-Sleep -Seconds 5
    $ui.Refresh()
    if ($ui.HasExited -or $ui.MainWindowHandle -ne 0) { throw 'Window not in tray' }
    if ($Service -eq 'original') {
        $meter = Start-Process .\CustosIdle.exe -ArgumentList '--batch' -PassThru -RedirectStandardOutput 'meter.log'
    }
    $rows = @(./client/tools/Measure-CustosIdle.ps1 -Samples 30 -IntervalSeconds 10 -AsObject)
    if ($Service -eq 'original') {
        if (!$meter.WaitForExit(1000) -or $meter.ExitCode -ne 0) { throw 'Independent measurement failed' }
        Get-Content meter.log
    }
    foreach ($name in 'Custos','CustosService') {
        $samples = @($rows | Where-Object { $_.ProcessName -eq $name -and $_.State -eq 'ok' })
        if ($samples.Count -ne 30) { throw 'Incomplete samples' }
        $stats = $samples.CpuOnePercent | Measure-Object -Average -Maximum
        Write-Host "SUMMARY $name n=$($samples.Count) avg=$($stats.Average) peak=$($stats.Maximum)"
        $samples | Sort-Object CpuOnePercent -Descending | Select-Object -First 4 | Format-Table ProcessName,Id,Sample,CpuOnePercent,TopKind | Out-Host
    }
    Start-Process $exe -Wait
    Start-Sleep -Seconds 8
    $ui.Refresh()
    if ($ui.MainWindowHandle -eq 0) { throw 'Window not restored' }
    ./client/tools/Measure-CustosIdle.ps1 -Samples 2 -IntervalSeconds 5
} finally {
    if ($ui -and !$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
    Stop-Service CustosService
    Remove-Service CustosService
}
