param([ValidateSet("installer", "zip", "clean")]$Mode)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $env:GITHUB_ACTIONS -ne 'true') { throw 'Hosted runner only' }
if (Get-Service CustosService -ErrorAction SilentlyContinue) { throw 'Expected a clean runner' }
$key = "$env:ProgramData/CUSTOS/config/agent.key"
$target = "$env:ProgramFiles/CUSTOS"
if ((Test-Path $key) -or (Test-Path $target)) { throw 'Existing state' }
function Invoke-CustosRequest($pipe, $id, $method, $data) {
  $json = @{kind='request'; id=$id; method=$method; data=$data} | ConvertTo-Json -Compress
  $bytes = [Text.Encoding]::UTF8.GetBytes($json)
  $pipe.Write([BitConverter]::GetBytes([int]$bytes.Length), 0, 4)
  $pipe.Write($bytes, 0, $bytes.Length)
  $reader = [IO.BinaryReader]::new($pipe, [Text.Encoding]::UTF8, $true)
  try {
    do {
      $length = $reader.ReadInt32()
      if ($length -lt 1 -or $length -gt (16 * 1024 * 1024)) { throw 'Invalid service response length.' }
      $reply = [Text.Encoding]::UTF8.GetString($reader.ReadBytes($length)) | ConvertFrom-Json
    } while ($reply.kind -eq 'event')
    if ($reply.kind -ne 'response' -or $reply.id -ne $id -or $reply.error) { throw "Failed: $method" }
    return $reply.data
  } finally { $reader.Dispose() }
}

function Install-Custos($version) {
  $setup = Join-Path $PWD "CUSTOS-Setup-$version.exe"
  $result = Start-Process $setup -ArgumentList '/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART' -Wait -PassThru
  if ($result.ExitCode -ne 0) { throw "Setup $version failed with code $($result.ExitCode)." }
}

function Read-Identity($version) {
  (Get-Service CustosService).WaitForStatus('Running', [TimeSpan]::FromSeconds(60))
  # Use the same access rights and impersonation level as the desktop client.
  $pipe = [IO.Pipes.NamedPipeClientStream]::new('.', 'custos', [IO.Pipes.PipeAccessRights]::ReadWrite,
    [IO.Pipes.PipeOptions]::Asynchronous, [Security.Principal.TokenImpersonationLevel]::Identification, [IO.HandleInheritability]::None)
  try {
    $pipe.Connect(60000)
    $hello = Invoke-CustosRequest $pipe 1 'hello' @{protocol=1; client_version=$version}
    if ($hello.state -ne 'running' -or $hello.service_version -ne $version) { throw "Expected service $version." }
    # agent.snapshot waits for LinkStore.Load, even on a standalone installation.
    $snapshot = Invoke-CustosRequest $pipe 2 'agent.snapshot' @{}
    $fingerprint = $snapshot.server.agent_fingerprint
    if (!$fingerprint) { throw "No active agent key on $version." }
    Write-Host "Service $version is running and has loaded its key."
    return $fingerprint
  } finally { $pipe.Dispose() }
}


function Test-Window($label, $process) {
    $samples = @(./checkout/client/tools/Measure-CustosIdle.ps1 -AsObject -Samples 3 -IntervalSeconds 5)
    $rows = @($samples | Where-Object { $_.Id -eq $process.Id -and $_.State -eq 'ok' })
    if ($rows.Count -ne 3 -or ($rows.HasDwmRenderTimerLoop -contains $true) -or
        @($rows | Where-Object { $false -eq $_.HasDwmRenderTimerLoop }).Count -lt 2) { throw 'Render thread present or not observable' }
    $rates = ($rows.CpuOnePercent | ForEach-Object { '{0:F2}' -f $_ }) -join ','
    Write-Host "WINDOW $Mode $label ANGLE=$(@($process.Modules | Where-Object ModuleName -eq 'av_libGLESv2.dll').Count) CPU=$rates DWM=$($rows.HasDwmRenderTimerLoop -join ',')"
    if (@($rows | Where-Object CpuOnePercent -ge 50).Count -ge 2) { throw 'Idle CPU high' }
}
if ($Mode -ne 'clean') {
    Install-Custos '1.7.4'
    $before = Read-Identity '1.7.4'
    $hashBefore = (Get-FileHash $key).Hash
}
$stage = Join-Path $env:RUNNER_TEMP 'client-update'
[IO.Compression.ZipFile]::ExtractToDirectory("$PWD/custos-1.7.5.zip", $stage)
if ($Mode -eq 'zip') {
    $resultFile = Join-Path $env:RUNNER_TEMP 'client-update.json'
    & "$stage/Custos.Updater.exe" --install $stage --target $target --result $resultFile --from 1.7.4 --to 1.7.5
    if ($LASTEXITCODE -ne 0) { throw 'Update failed' }
    $report = Get-Content $resultFile -Raw | ConvertFrom-Json
    if (!$report.ok -or $report.rolled_back -or $report.from_version -ne '1.7.4' -or $report.to_version -ne '1.7.5') {
        throw 'Unexpected updater result'
    }
} else {
    Install-Custos '1.7.5'
}
$after = Read-Identity '1.7.5'
if ($Mode -ne 'clean') {
    if ($before -ne $after -or $hashBefore -ne (Get-FileHash $key).Hash) { throw 'Agent identity changed' }
    Write-Host "PRESERVED $Mode active agent identity and encrypted key"
}
foreach ($name in 'Custos.exe', 'Custos.dll', 'CustosService.dll', 'Custos.Core.dll', 'Avalonia.Win32.dll') {
    if ((Get-FileHash "$target/$name").Hash -ne (Get-FileHash "$stage/$name").Hash) { throw "File mismatch: $name" }
}
$deps = Get-Content "$target/Custos.deps.json" -Raw | ConvertFrom-Json
$packages = $deps.libraries.psobject.Properties.Name
if ($packages -notcontains 'Avalonia/12.2.1' -or $packages -notcontains 'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/11.0.1') { throw 'Unexpected dependencies' }
if (Get-Process Custos -ErrorAction SilentlyContinue) { throw 'Unexpected existing window on silent install' }
$ui = Start-Process "$target/Custos.exe" -PassThru
try {
    Start-Sleep 16
    $ui.Refresh()
    if ($ui.HasExited -or $ui.MainWindowHandle -eq 0) { throw 'Window not visible' }
    Test-Window 'visible' $ui
    if (!$ui.CloseMainWindow()) { throw 'Could not hide window' }
    Start-Sleep 5
    $ui.Refresh()
    if ($ui.HasExited -or $ui.MainWindowHandle -ne 0) { throw 'Window not in tray' }
    Test-Window 'tray' $ui
    $second = Start-Process "$target/Custos.exe" -PassThru
    if (!$second.WaitForExit(15000)) { throw 'Second instance did not exit' }
    Start-Sleep 5
    $ui.Refresh()
    if ($ui.HasExited -or $ui.MainWindowHandle -eq 0) { throw 'Window did not reopen' }
    if (Test-Path "$env:APPDATA\CUSTOS\desktop-errors.log") { throw 'GUI errors' }
    if ((Read-Identity '1.7.5') -ne $after) { throw 'Identity changed when reopening' }
    Write-Host "VERIFIED $Mode 1.7.5 service, installed files, GUI, tray and activation"
} finally {
    if (!$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
}
