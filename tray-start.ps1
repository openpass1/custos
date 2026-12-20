param($Folder, [switch]$Software)
$ErrorActionPreference = 'Stop'
if ($env:RUNNER_ENVIRONMENT -ne 'github-hosted') { throw 'Hosted runner only' }
$exe = Join-Path $PWD "$Folder\Custos.exe"
$argsList = @('--tray')
if ($Folder -eq 'ui') {
    $argsList += '--demo'
    $env:CUSTOS_MENU_PROBE = "$env:RUNNER_TEMP\menus-$Software.txt"
    if ($Software) { $argsList += '--software-rendering' }
}
$ui = Start-Process $exe -ArgumentList $argsList -PassThru
try {
    Start-Sleep 5
    $ui.Refresh()
    if ($ui.HasExited -or $ui.MainWindowHandle -ne 0) { throw 'Expected initial tray window' }
    Write-Host "COLD TRAY $Folder software=$Software"
    ./client/tools/Measure-CustosIdle.ps1 -Samples 2 -IntervalSeconds 3
    if ($Folder -eq 'original') {
        Start-Process $exe -Wait
        Start-Sleep 5
        $ui.Refresh()
        if ($ui.MainWindowHandle -eq 0) { throw 'No window' }
        ./client/tools/Measure-CustosIdle.ps1 -Samples 2 -IntervalSeconds 3
    } else {
        for ($i=0; $i -lt 50 -and !(Test-Path $env:CUSTOS_MENU_PROBE); $i++) {
            Start-Sleep 1
            if ($ui.HasExited) { throw 'UI exited' }
        }
        $status = Get-Content -Raw $env:CUSTOS_MENU_PROBE
        Write-Host $status
        if (!$status.StartsWith('PASS')) { throw 'Unexpected native menu behavior' }
        $ui.Refresh()
        if ($ui.MainWindowHandle -eq 0) { throw 'No HWND' }
        $ui.Modules | Where-Object ModuleName -match 'av_libgles|av_libegl|dcomp.dll|d3d11.dll|Win32.dll' | Select-Object -ExpandProperty ModuleName
        ./client/tools/Measure-CustosIdle.ps1 -Samples 1 -IntervalSeconds 4
    }
} finally {
    if (!$ui.HasExited) { $ui.Kill(); $ui.WaitForExit() }
}
