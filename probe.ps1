param($Folder, $Service, [switch]$Software)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only' }
if (Get-Service CustosService -ErrorAction SilentlyContinue) { throw 'Unexpected service' }
$exe = Join-Path $PWD "$Folder\Custos.exe"
$agent = Join-Path $PWD "$Service\CustosService.exe"
$ui = $null
$conf = "$env:ProgramData\CUSTOS\config"
if (!$Software) {
    New-Item -ItemType Directory -Path $conf -Force | Out-Null
    $src = 'C:\IdleTest\source'
    New-Item -ItemType Directory -Path $src | Out-Null
    [IO.File]::WriteAllBytes("$src\small.txt",[byte[]]::new(444416))
    $tasks = @(1..3 | ForEach-Object {
        @{ id=[guid]::NewGuid().ToString('N'); revision=1; name="Idle $_"; enabled=$false; backup_type='full'
           sources=@(@{id=[guid]::NewGuid().ToString('N'); kind='folder'; path=$src})
           destinations=@(@{id=[guid]::NewGuid().ToString('N'); kind='usb'; usb_label='UBUNTU 26_0'; path='Backup'}) }
    })
    @{config_revision=1; tasks=$tasks} | ConvertTo-Json -Depth 10 | Set-Content "$conf\tasks.json"
}
Write-Host "Fixture: $(@((Get-Content "$conf\tasks.json" -Raw | ConvertFrom-Json).tasks).Count) tasks"
(Get-Content "$Folder\Custos.deps.json" -Raw | ConvertFrom-Json).libraries.psobject.Properties.Name | Where-Object { $_ -match '^(Avalonia/|runtimepack.*Core.App)' }
function Read-Cpu([string]$Label) {
    $ui.Refresh()
    if ($ui.HasExited) { throw 'Process exited' }
    $ui.Modules | Where-Object ModuleName -match 'av_libgles|av_libegl|dcomp.dll|d3d11.dll|Win32.dll' | Select-Object -ExpandProperty ModuleName
    Write-Host "PROBE $Label software=$Software PID=$($ui.Id) HWND=$($ui.MainWindowHandle)"
    powershell -NoProfile -File ./client/tools/Measure-CustosIdle.ps1 -Samples 1 -IntervalSeconds 5
    if ($LASTEXITCODE -ne 0) { throw 'Probe failed' }
    $rows = @(./client/tools/Measure-CustosIdle.ps1 -Samples 1 -IntervalSeconds 4 -AsObject)
    $rows | Format-Table ProcessName, Id, CpuOnePercent, TopId, TopKind | Out-Host
    if (@($rows | Where-Object State -eq ok).Count -ne 2) { throw 'Missing processes' }
}
New-Service -Name CustosService -DisplayName CUSTOS -StartupType Manual -BinaryPathName ('"' + $agent + '"') | Out-Null
try {
    $arguments = @('--tray')
    if ($Software) { $arguments += '--software-rendering' }
    $ui = Start-Process $exe -ArgumentList $arguments -PassThru
    Start-Sleep -Seconds 5
    Start-Service CustosService
    function Test-Pipe { [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\custos' }
    for ($i=0; $i -lt 40 -and !(Test-Pipe); $i++) { Start-Sleep -Seconds 1 }
    if (!(Test-Pipe)) { throw 'Service not ready' }
    Start-Sleep -Seconds 11
    Read-Cpu trayStartup
    if ($ui.MainWindowHandle -ne 0) { throw 'Window not hidden' }
    Start-Process $exe -Wait
    Start-Sleep -Seconds 6
    Read-Cpu open
    if (!$ui.CloseMainWindow()) { throw 'No visible main window' }
    Restart-Service CustosService
    Start-Sleep -Seconds 15
    Read-Cpu hiddenReconnect
    if ($ui.MainWindowHandle -ne 0) { throw 'Window not hidden' }
    Start-Process $exe -Wait
    Start-Sleep -Seconds 5
    Read-Cpu restored
    if ($ui.MainWindowHandle -eq 0) { throw 'Window not restored' }
} finally {
    if ($ui -and !$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
    Stop-Service CustosService
    Remove-Service CustosService
}
