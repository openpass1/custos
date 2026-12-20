param($Folder, $Service)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only' }
if (Get-Service CustosService -ErrorAction SilentlyContinue) { throw 'Unexpected service' }
$exe = Join-Path $PWD "$Folder\Custos.exe"
$agent = Join-Path $PWD "$Service\CustosService.exe"
$ui = $null
$conf = "$env:ProgramData\CUSTOS\config"
if ($Folder -eq 'original') {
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
    $procs = @($ui, (Get-Process CustosService))
    $before = @{}
    $threads = @{}
    foreach ($p in $procs) {
        $p.Refresh()
        $before[$p.Id] = $p.TotalProcessorTime.TotalSeconds
        foreach ($t in $p.Threads) { try { $threads[$t.Id] = $t.TotalProcessorTime.TotalSeconds } catch {} }
    }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds 6
    $elapsed = $sw.Elapsed.TotalSeconds
    foreach ($p in $procs) {
        $p.Refresh()
        if ($p.HasExited) { throw "Process exited: $($p.Id)" }
        $cpu = [math]::Round(100*($p.TotalProcessorTime.TotalSeconds - $before[$p.Id])/$elapsed,2)
        $max = 0
        $tid = 0
        foreach ($t in $p.Threads) {
            if ($threads.ContainsKey($t.Id)) {
                try {
                    $delta = $t.TotalProcessorTime.TotalSeconds - $threads[$t.Id]
                    if ($delta -gt $max) { $max = $delta; $tid = $t.Id }
                } catch {}
            }
        }
        Write-Host "IDLE $Folder $Label $($p.ProcessName) PID=$($p.Id) one-core=$cpu% top=$tid/$([math]::Round(100*$max/$elapsed,2))% HWND=$($p.MainWindowHandle)"
    }
}
New-Service -Name CustosService -DisplayName CUSTOS -StartupType Manual -BinaryPathName ('"' + $agent + '"') | Out-Null
try {
    Start-Service CustosService
    function Test-Pipe { [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\custos' }
    for ($i=0; $i -lt 40 -and !(Test-Pipe); $i++) { Start-Sleep -Seconds 1 }
    if (!(Test-Pipe)) { throw 'Service not ready' }
    $ui = Start-Process $exe -PassThru
    Start-Sleep -Seconds 13
    Read-Cpu visible
    if (!$ui.CloseMainWindow()) { throw 'No visible main window' }
    Start-Sleep -Seconds 5
    Read-Cpu hidden
    Read-Cpu hidden2
    $ui.Refresh()
    if ($ui.MainWindowHandle -ne 0) { throw 'Window not hidden' }
    Start-Process $exe -Wait
    Start-Sleep -Seconds 4
    Read-Cpu restored
    if ($ui.MainWindowHandle -eq 0) { throw 'Window not restored' }
} finally {
    if ($ui -and !$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
    Stop-Service CustosService
    Remove-Service CustosService
}
