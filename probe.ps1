param($Variant, [switch]$LongRun)
$Service = 'original'
$Folder = if ($Variant -eq 'released') { 'original' } else { 'ui' }
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only' }
if (Get-Service CustosService -ErrorAction SilentlyContinue) { throw 'Unexpected service' }
$exe = Join-Path $PWD "$Folder\Custos.exe"
$agent = Join-Path $PWD "$Service\CustosService.exe"
$ui = $null
$conf = "$env:ProgramData\CUSTOS\config"
if (!$LongRun) {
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
function Read-Cpu([string]$Label, [int]$Samples=2, [int]$Interval=4) {
    $ui.Refresh()
    if ($ui.HasExited) { throw 'Window process exited' }
    $angle = @($ui.Modules | Where-Object ModuleName -eq 'av_libGLESv2.dll').Count
    $all = @(./client/tools/Measure-CustosIdle.ps1 -Samples $Samples -IntervalSeconds $Interval -AsObject)
    $rows = @($all | Where-Object { $_.Id -eq $ui.Id -and $_.State -eq 'ok' })
    if ($rows.Count -ne $Samples) { throw 'Missing process samples' }
    $yes = @($rows | Where-Object { $true -eq $_.HasDwmRenderTimerLoop }).Count
    $no = @($rows | Where-Object { $false -eq $_.HasDwmRenderTimerLoop }).Count
    $cpu = $rows.CpuOnePercent | Measure-Object -Average -Maximum
    $line = "RENDER $Variant $Label pid=$($ui.Id) hwnd=$($ui.MainWindowHandle) angles=$angle cpu-avg=$($cpu.Average) peak=$($cpu.Maximum) dwm_present=$yes absent=$no samples=$Samples"
    Write-Host $line
    "$line  " >> $env:GITHUB_STEP_SUMMARY
    if ($Variant -in @('redirected','candidate') -and ($yes -gt 0 -or $no -lt 1)) { throw 'Unexpected DWM render thread or no usable sample' }
    if ($Variant -in @('redirected','candidate') -and $cpu.Average -ge 50) { throw 'High idle CPU usage' }
}
New-Service -Name CustosService -DisplayName CUSTOS -StartupType Manual -BinaryPathName ('"' + $agent + '"') | Out-Null
try {
    Start-Service CustosService
    function Test-Pipe { [IO.Directory]::GetFiles('\\.\pipe\') -contains '\\.\pipe\custos' }
    for ($i=0; $i -lt 40 -and !(Test-Pipe); $i++) { Start-Sleep -Seconds 1 }
    if (!(Test-Pipe)) { throw 'Service not ready' }
    $ui = Start-Process $exe -PassThru
    Start-Sleep -Seconds 13
    $ui.Refresh()
    if ($ui.MainWindowHandle -eq 0) { throw 'No main window' }
    if ($LongRun) {
        Read-Cpu openTenMinutes 60 10
    } else {
        Add-Type -AssemblyName System.Windows.Forms,System.Drawing
        $bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
        $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $bitmap.Save((Join-Path $PWD 'screen.png'), [System.Drawing.Imaging.ImageFormat]::Png)
        $graphics.Dispose()
        $bitmap.Dispose()
        Read-Cpu open
    }
    if (!$ui.CloseMainWindow()) { throw 'No visible main window' }
    Start-Sleep -Seconds 5
    Read-Cpu hidden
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
