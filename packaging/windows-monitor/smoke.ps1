param([Parameter(Mandatory)][string]$Installer)
$ErrorActionPreference = 'Stop'
$app = "$env:ProgramFiles\CUSTOS Monitor"
$php = "$app\php\php.exe"
$env:PHPRC = "$app\php\php.ini"
$env:OPENSSL_CONF = "$app\php\extras\ssl\openssl.cnf"
function Install($file, $extra = '') {
    $setupLog = Join-Path $env:RUNNER_TEMP ("custos-setup-{0}.log" -f [guid]::NewGuid())
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="{0}" {1}' -f $setupLog, $extra
    $result = Start-Process $file -ArgumentList $arguments -Wait -PassThru
    if (!(Test-Path -LiteralPath $setupLog -PathType Leaf)) {
        throw "Setup did not write its log: $file (exit code $($result.ExitCode))"
    }
    # Inno can continue and exit successfully after an exception when message boxes are suppressed.
    $exception = Select-String -LiteralPath $setupLog -Pattern 'Exception message:' -SimpleMatch -Context 1,3
    if ($result.ExitCode -ne 0 -or $exception) {
        $exception | Out-Host
        Get-Content -LiteralPath $setupLog -Tail 40 | Out-Host
        throw "Setup failed: $file (exit code $($result.ExitCode), log $setupLog)"
    }
}
function Check($action) {
    $result = & $php "$PSScriptRoot\smoke-check.php" "$app\site" $action
    if ($LASTEXITCODE -ne 0) { throw "Check failed: $action" }
    return $result
}
function Wait-Health {
    for ($i = 0; $i -lt 35; $i++) {
        try {
            if ((Invoke-RestMethod 'http://127.0.0.1:8088/api/health' -TimeoutSec 4).status -eq 'ok') { return }
        } catch { }
        Start-Sleep 2
    }
    throw 'Monitor did not report healthy database and scheduled maintenance'
}
if (!$env:RUNNER_TEMP -or (Test-Path $app) -or (Get-Service CustosService -ErrorAction SilentlyContinue)) {
    throw 'This installation test requires a clean CI runner.'
}
try {
    $client = "$env:TEMP\CUSTOS-Setup-1.6.0.exe"
    curl.exe --fail --silent --show-error --location --retry 3 'https://github.com/openpass1/custos/releases/download/client-v1.6.0/CUSTOS-Setup-1.6.0.exe' -o $client
    if ($LASTEXITCODE -ne 0 -or (Get-FileHash $client).Hash -ne '58ddeba99a4fb64434a3e88af4e2cd5da410bbef560913f92a135f7a0bc6a676') { throw 'Client download failed' }
    Install $client

    $env:SMOKE_ADMIN_PASSWORD = [guid]::NewGuid().ToString()
    $env:CUSTOS_ADMIN_PASSWORD = $env:SMOKE_ADMIN_PASSWORD
    Install $Installer
    $env:CUSTOS_ADMIN_PASSWORD = $null
    Check runtime
    Wait-Health
    $base = 'http://127.0.0.1:8088'
    $login = Invoke-WebRequest "$base/login" -SessionVariable browser
    $pattern = 'name="_csrf" value="([a-f0-9]{64})"'
    $token = [regex]::Match($login.Content, $pattern).Groups[1].Value
    if (!$token) { throw 'Missing login form token' }
    if (!$browser.Cookies.GetCookies([uri]"$base/login")['CUSTOSSID']) {
        $scope = $browser.Cookies.GetAllCookies() | Select-Object Name,Domain,Path,Secure
        throw "The login session cookie does not cover /login. Cookie attributes: $($scope | ConvertTo-Json -Compress)"
    }
    $again = Invoke-WebRequest "$base/login" -WebSession $browser
    if ([regex]::Match($again.Content, $pattern).Groups[1].Value -ne $token) { throw 'Session did not persist across two login page requests' }
    $form = @{_csrf=$token; login='admin'; password=$env:SMOKE_ADMIN_PASSWORD}
    Invoke-WebRequest "$base/login" -WebSession $browser -Method Post -ContentType 'application/x-www-form-urlencoded' -Body $form | Out-Null
    $updates = Invoke-WebRequest "$base/updates" -WebSession $browser
    if ($updates.Content -notmatch 'Windows installer' -or $updates.Content -match 'action="[^"]*/updates/site/upload"') {
        throw 'Authenticated updates page did not show the Windows installation instructions'
    }
    $taskKey = Check analytics-fixture
    $calendar = Invoke-WebRequest "$base/analytics" -WebSession $browser
    $planner = Invoke-WebRequest "$base/analytics?view=planner" -WebSession $browser
    if ($calendar.Content -notmatch 'class="analytics-month"' -or
        $planner.Content -notmatch 'data-page-size' -or
        $planner.Content -notmatch 'value="50"' -or $planner.Content -notmatch 'value="all"') {
        throw 'Monitor Setup did not serve the calendar and planner'
    }
    $asset = [regex]::Match($planner.Content, 'src="(/assets/storage-planner\.js[^"]*)"').Groups[1].Value
    if (!$asset) { throw 'Planner script reference is missing' }
    $script = Invoke-WebRequest "$base$asset" -WebSession $browser
    if ($script.Content -notmatch 'data-planner') { throw 'Apache did not serve the planner script' }
    $group = [regex]::Match($planner.Content, 'data-group="([^"]+)"').Groups[1].Value
    $draft = @{}
    $draft[$taskKey] = @{times=@('02:00'); revision=1}
    $previewForm = @{
        _csrf=[regex]::Match($planner.Content, $pattern).Groups[1].Value
        group=$group; from='23:00'; to='07:00'; draft=($draft | ConvertTo-Json -Compress -Depth 4); targets='[]'
    }
    $preview = Invoke-RestMethod "$base/analytics/plan/preview" -WebSession $browser -Method Post `
        -ContentType 'application/x-www-form-urlencoded' -Body $previewForm
    if (($preview.changes.$taskKey -join ',') -ne '02:00' -or @($preview.issues.PSObject.Properties).Count -ne 0) {
        throw "The packaged planner could not validate a start time: $($preview | ConvertTo-Json -Compress -Depth 4)"
    }

    $connection = Check connection
    $url, $code = $connection -split '#', 2
    Stop-Service CustosService
    @{server_url=$url; registration_code=$code} | ConvertTo-Json | Set-Content "$env:ProgramData\CUSTOS\config\server-setup.json"
    Start-Service CustosService
    for ($i = 0; $i -lt 30 -and (Check agent) -ne '1'; $i++) { Start-Sleep 2 }
    if ((Check agent) -ne '1') { throw 'The Windows client did not register' }

    Install $Installer
    Wait-Health
    Check runtime
    if ((Check connection) -ne $connection -or (Check agent) -ne '1') { throw 'Upgrade lost server identity or agent registration' }
    $uninstall = (Get-ChildItem "$app\unins*.exe" | Select-Object -First 1).FullName
    Install $uninstall
    if ((Get-Service CustosService).Status -ne 'Running') { throw 'Uninstall affected the Windows client' }
    if (Get-Service CustosMonitorWeb,CustosMonitorDB -ErrorAction SilentlyContinue) { throw 'Monitor services still registered' }
    if (Get-ScheduledTask -TaskName 'CUSTOS Monitor maintenance' -ErrorAction SilentlyContinue) { throw 'Maintenance task still registered' }
    if (!(Test-Path "$app\data\keys\server.key")) { throw 'Uninstall removed the Monitor key' }

    # Exercise the other first-install choice on the same disposable runner.
    Move-Item "$app\data" "$env:RUNNER_TEMP\monitor-local-data"
    $env:CUSTOS_ADMIN_PASSWORD = $env:SMOKE_ADMIN_PASSWORD
    Install $Installer '/TASKS=lan'
    $env:CUSTOS_ADMIN_PASSWORD = $null
    Wait-Health
    $address = "http://" + $env:COMPUTERNAME + ":8088"
    if (!(Check connection).StartsWith("$address#")) { throw 'Incorrect LAN connection string' }
    $health = Invoke-RestMethod "$address/api/health" -NoProxy
    $rule = Get-NetFirewallRule -Name 'CustosMonitorPrivate'
    if ($health.status -ne 'ok' -or $rule.Enabled -ne 'True' -or
        (Get-NetTCPConnection -LocalPort 33317 -State Listen).LocalAddress -ne '127.0.0.1') { throw 'Incorrect LAN listeners or firewall rule' }
    Install $uninstall
    if (Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue) { throw 'Uninstall left the firewall rule' }
} catch {
    Get-Content "$app\monitor-setup.log","$app\data\var\apache\error.log","$app\data\var\php-error.log" -Tail 15 -ErrorAction SilentlyContinue | Out-Host
    Get-ChildItem "$app\data\db\*.err" -ErrorAction SilentlyContinue | Get-Content -Tail 12
    throw
}
