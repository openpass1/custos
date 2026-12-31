param([Parameter(Mandatory)][string]$Installer, [string]$PreviousInstaller)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or !$env:RUNNER_TEMP) {
    throw 'This installation test requires a clean GitHub-hosted CI runner.'
}
function Get-SetupVersion([string]$path) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf) -or
        (Split-Path $path -Leaf) -cnotmatch '^CUSTOS-Monitor-Setup-([0-9]+\.[0-9]+\.[0-9]+(?:\.[0-9]+)?)-x64\.exe$') {
        throw 'Expected an original CUSTOS Control Panel x64 Setup filename'
    }
    return [version]$Matches[1]
}
$currentVersion = Get-SetupVersion $Installer
$sameVersionUpgrade = $false
if ($PreviousInstaller) {
    # CI verifies the previous artifact's provenance and SHA-256 before invoking this script.
    $previousVersion = Get-SetupVersion $PreviousInstaller
    # The experimental builds with schemas 028 and 029 also identify themselves as 2.0.2.
    $sameVersionUpgrade = $previousVersion -eq [version]'2.0.2' -and $currentVersion -eq $previousVersion
    if ($previousVersion -lt [version]'2.0.1' -or ($previousVersion -ge $currentVersion -and !$sameVersionUpgrade)) {
        throw 'Expected an older test Setup (2.0.1 or later) or experimental 2.0.2 with schema 028 or 029'
    }
}
$app = "$env:ProgramFiles\CUSTOS Monitor"
$php = "$app\php\php.exe"
$monitorIcon = "$app\monitor.ico"
$monitorShortcut = "$app\Monitor.url"
$programs = [Environment]::GetFolderPath('CommonPrograms')
$monitorMenuLink = Join-Path $programs 'CUSTOS Control Panel\CUSTOS Control Panel.lnk'
$legacyMenuLink = Join-Path $programs 'CUSTOS Monitor\CUSTOS Monitor.lnk'
$monitorUninstallKey = 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{6FA92506-0EC8-4BBE-BC28-8BAB28D5AD19}_is1'
$env:PHPRC = "$app\php\php.ini"
$env:OPENSSL_CONF = "$app\php\extras\ssl\openssl.cnf"
function Install($file, $extra = '', [switch]$ExpectBusyDatabasePort) {
    $setupLog = Join-Path $env:RUNNER_TEMP ("custos-setup-{0}.log" -f [guid]::NewGuid())
    $arguments = '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /LOG="{0}" {1}' -f $setupLog, $extra
    $result = Start-Process $file -ArgumentList $arguments -Wait -PassThru
    if (!(Test-Path -LiteralPath $setupLog -PathType Leaf)) {
        throw "Setup did not write its log: $file (exit code $($result.ExitCode))"
    }
    if ($ExpectBusyDatabasePort) {
        if ($result.ExitCode -eq 0 -or
            (Get-Content -LiteralPath "$app\monitor-setup.log" -Raw) -notmatch '^Install failed at line \d+: Port 33317 is in use\s*$') {
            throw "Setup did not report the expected database port conflict (exit code $($result.ExitCode))"
        }
        return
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
    throw 'CUSTOS Control Panel did not report healthy database and scheduled maintenance'
}
function Check-MonitorIcons($url, $setup = $Installer) {
    $hash = (Get-FileHash -LiteralPath $monitorIcon).Hash
    if ($hash -ne (Get-FileHash -LiteralPath "$PSScriptRoot\monitor.ico").Hash -or
        $hash -eq (Get-FileHash -LiteralPath "$PSScriptRoot\..\..\client\src\Custos.Gui\Resources\custos.ico").Hash) {
        throw 'Setup did not install the distinct Control Panel icon'
    }
    if (!(Test-Path -LiteralPath $monitorMenuLink -PathType Leaf)) { throw 'Control Panel Start menu shortcut is missing' }
    if (Test-Path -LiteralPath $legacyMenuLink) { throw 'Upgrade left a duplicate Start menu shortcut' }
    $link = (New-Object -ComObject WScript.Shell).CreateShortcut($monitorMenuLink)
    if ($link.TargetPath -ne $monitorShortcut -or $link.IconLocation -notmatch ('^{0},\s*0$' -f [regex]::Escape($monitorIcon))) {
        throw 'Control Panel Start menu shortcut has an incorrect target or icon'
    }
    $shortcut = Get-Content -LiteralPath $monitorShortcut
    if ($shortcut -notcontains '[InternetShortcut]' -or $shortcut -notcontains "URL=$url" -or
        $shortcut -notcontains "IconFile=$monitorIcon" -or $shortcut -notcontains 'IconIndex=0') {
        throw 'Control Panel URL shortcut has an incorrect address or icon'
    }
    $entry = Get-ItemProperty -LiteralPath $monitorUninstallKey
    $version = Check version
    if ((Split-Path $setup -Leaf) -cne "CUSTOS-Monitor-Setup-$version-x64.exe" -or $entry.DisplayVersion -cne $version) {
        throw 'Setup filename, installed App version and uninstall entry must agree'
    }
    if ($entry.DisplayName -ne 'CUSTOS Control Panel' -or $entry.DisplayIcon -ne $monitorIcon) {
        throw 'Control Panel uninstall entry has an incorrect name or icon'
    }
}
function Check-MonitorIconsRemoved {
    foreach ($path in $monitorIcon,$monitorShortcut,$monitorMenuLink,$legacyMenuLink,$monitorUninstallKey) {
        if (Test-Path -LiteralPath $path) { throw "Uninstall left Control Panel icon or shortcut state at $path" }
    }
}
function Assert-MonitorStopped {
    if ((Get-Service CustosMonitorWeb,CustosMonitorDB | Where-Object Status -ne 'Stopped') -or
        (Get-ScheduledTask -TaskName 'CUSTOS Monitor maintenance').State -ne 'Disabled') {
        throw 'Cold recovery requires both Control Panel services stopped and maintenance disabled'
    }
}
function Get-MonitorState {
    $files = @{}
    foreach ($file in 'settings.json','root.txt','keys\server.key','keys\server.pub','installed') {
        $files[$file] = (Get-FileHash -LiteralPath "$app\data\$file").Hash
    }
    return @{ Files=$files; Connection=(Check connection); Records=(Check recovery-state) }
}
function Assert-MonitorState($before) {
    $after = Get-MonitorState
    foreach ($file in $before.Files.Keys) {
        if ($after.Files[$file] -ne $before.Files[$file]) { throw "Setup changed $file" }
    }
    if ($after.Connection -cne $before.Connection -or $after.Records -cne $before.Records) {
        throw 'Setup changed the connection, agent identity, task or backup history'
    }
}
function Test-MonitorRecovery([string]$url, [bool]$lan) {
    Write-Host "Testing offline recovery before database migrations for $url"
    $before = Get-MonitorState
    $data = "$app\data"
    $snapshot = "$app\data-before-upgrade"
    $log = "$app\monitor-setup.log"
    if (Test-Path $log) { throw 'Unexpected installation error before the recovery test' }

    & "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$app\manage.ps1" -Action Stop
    if ($LASTEXITCODE -ne 0) { throw 'Could not stop the Control Panel for a cold copy' }
    Assert-MonitorStopped
    # Keep secrets under the original protected ACL. Both renames stay on the same volume.
    New-Item -ItemType Directory -Path $snapshot | Out-Null
    Set-Acl -LiteralPath $snapshot -AclObject (Get-Acl -LiteralPath $data)
    $argsCopy = '"{0}" "{1}" /E /COPY:DATS /DCOPY:DAT /XJ /R:2 /W:1 /NFL /NDL /NJH /NJS' -f $data, $snapshot
    $copy = Start-Process robocopy.exe -ArgumentList $argsCopy -Wait -PassThru -NoNewWindow
    if ($copy.ExitCode -ne 1) { throw "Cold copy was incomplete (robocopy exit code $($copy.ExitCode))" }

    # Force the shipped Setup to fail in manage.ps1 before provisioning or applying migrations.
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 33317)
    try {
        $listener.Start()
        Install $Installer -ExpectBusyDatabasePort
    } finally { $listener.Stop() }
    Assert-MonitorStopped
    Rename-Item -LiteralPath $log -NewName ("monitor-expected-failure-{0}.log" -f [guid]::NewGuid())
    Rename-Item -LiteralPath $data -NewName ("data-interrupted-{0}" -f [guid]::NewGuid())
    Rename-Item -LiteralPath $snapshot -NewName 'data'
    Install $Installer
    Wait-Health
    Check runtime
    Check-MonitorIcons $url
    Assert-MonitorState $before
    if ((Get-ScheduledTask -TaskName 'CUSTOS Monitor maintenance').State -eq 'Disabled') {
        throw 'Recovery did not re-enable maintenance'
    }
    $webAddress = if ($lan) { '0.0.0.0' } else { '127.0.0.1' }
    if ((Get-NetTCPConnection -LocalPort 8088 -State Listen).LocalAddress -ne $webAddress -or
        (Get-NetTCPConnection -LocalPort 33317 -State Listen).LocalAddress -ne '127.0.0.1') {
        throw 'Recovery changed the web or database listener'
    }
    $rule = Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue
    if ($lan) {
        if (!$rule -or $rule.Enabled -ne 'True' -or $rule.Direction -ne 'Inbound' -or $rule.Action -ne 'Allow' -or
            [string]$rule.Profile -notmatch '^(Domain,\s*Private|Private,\s*Domain)$' -or
            ($rule | Get-NetFirewallAddressFilter).RemoteAddress -ne 'LocalSubnet' -or
            ($rule | Get-NetFirewallPortFilter).LocalPort -ne '8088' -or
            (Invoke-RestMethod "$url/api/health" -NoProxy -TimeoutSec 5).status -ne 'ok') {
            throw 'LAN recovery changed the firewall scope or broke the network address'
        }
    } elseif ($rule) { throw 'Recovery exposed a loopback installation to the network' }
}
if ((Test-Path $app) -or (Test-Path $monitorUninstallKey) -or
    (Get-Service CustosService,CustosMonitorWeb,CustosMonitorDB -ErrorAction SilentlyContinue) -or
    (Get-ScheduledTask -TaskName 'CUSTOS Monitor maintenance' -ErrorAction SilentlyContinue) -or
    (Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue)) {
    throw 'Refusing to run the installation test on an existing installation.'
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
    Check-MonitorIcons $base
    $login = Invoke-WebRequest "$base/login" -SessionVariable browser
    $warning = $login.Content.IndexOf('id="login-http-warning"')
    if ($warning -lt 0 -or $warning -ge $login.Content.IndexOf('type="password"')) {
        throw 'The packaged HTTP login page must warn before the password field'
    }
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
    $selection = Check pin-client-release
    $version = $selection.Split(':')[1]
    $exe = "CUSTOS-Setup-$version.exe"
    $updates = Invoke-WebRequest "$base/updates" -WebSession $browser
    if (!$updates.Content.Contains('action="/updates/releases/client"') -or !$updates.Content.Contains("value=`"$selection`"")) {
        throw 'The Updates page did not offer the pinned Windows client'
    }
    $packageForm = @{_csrf=[regex]::Match($updates.Content, $pattern).Groups[1].Value; release_selection=$selection; include_installers='1'}
    Invoke-WebRequest "$base/updates/releases/client" -WebSession $browser -Method Post -Body $packageForm -TimeoutSec 300 | Out-Null
    $expectedHash = Check check-client-download
    $updates = Invoke-WebRequest "$base/updates" -WebSession $browser
    if ($updates.Content.Contains('action="/updates/releases/client"') -or
        $updates.Content.Contains('action="/updates/installers/client"') -or
        !$updates.Content.Contains("action=`"/updates/agent/$version/current`"")) {
        throw 'A complete Windows release should offer assignment without another ZIP or EXE download'
    }
    $connect = Invoke-WebRequest "$base/install" -WebSession $browser
    if (!$connect.Content.Contains("href=`"/install/files/$exe`"")) { throw 'Connect did not offer the saved EXE' }
    $download = Join-Path $env:RUNNER_TEMP $exe
    Invoke-WebRequest "$base/install/files/$exe" -WebSession $browser -OutFile $download -TimeoutSec 120
    if ((Get-FileHash -LiteralPath $download).Hash -ne $expectedHash) { throw 'Connect served a different EXE' }

    $deleteForm = @{_csrf=[regex]::Match($updates.Content, $pattern).Groups[1].Value; file=$exe}
    Invoke-WebRequest "$base/updates/installers/delete" -WebSession $browser -Method Post -Body $deleteForm | Out-Null
    $updates = Invoke-WebRequest "$base/updates" -WebSession $browser
    if ($updates.Content.Contains('action="/updates/releases/client"') -or
        !$updates.Content.Contains('action="/updates/installers/client"') -or
        !$updates.Content.Contains("Download EXE $version")) {
        throw 'Removing the EXE should offer only the missing installer for download'
    }
    $packageForm.Remove('include_installers')
    Invoke-WebRequest "$base/updates/installers/client" -WebSession $browser -Method Post -Body $packageForm -TimeoutSec 300 | Out-Null
    $null = Check check-client-download
    $updates = Invoke-WebRequest "$base/updates" -WebSession $browser
    if ($updates.Content.Contains('action="/updates/installers/client"')) { throw 'Redundant EXE download after retry' }

    $taskKey = Check analytics-fixture
    $calendar = Invoke-WebRequest "$base/analytics" -WebSession $browser
    $planner = Invoke-WebRequest "$base/analytics?view=planner" -WebSession $browser
    if ($calendar.Content -notmatch 'class="analytics-month"' -or
        $planner.Content -notmatch 'data-page-size' -or
        $planner.Content -notmatch 'value="50"' -or $planner.Content -notmatch 'value="all"') {
        throw 'Control Panel setup did not serve the calendar and planner'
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

    # Recreate the previous installer's shortcut and remembered group before an in-place upgrade.
    New-Item -ItemType Directory -Path (Split-Path $legacyMenuLink) | Out-Null
    Move-Item -LiteralPath $monitorMenuLink -Destination $legacyMenuLink
    Set-ItemProperty -LiteralPath $monitorUninstallKey -Name 'Inno Setup: Icon Group' -Value 'CUSTOS Monitor'
    Set-ItemProperty -LiteralPath $monitorUninstallKey -Name DisplayName -Value 'CUSTOS Monitor'
    Install $Installer
    Wait-Health
    Check runtime
    Check-MonitorIcons $base
    if ((Check connection) -ne $connection -or (Check agent) -ne '1') { throw 'Upgrade lost server identity or agent registration' }
    Test-MonitorRecovery $base $false
    if ((Check agent) -ne '1') { throw 'Recovery lost the Windows client registration' }
    $null = Check check-client-download
    $uninstall = (Get-ChildItem "$app\unins*.exe" | Select-Object -First 1).FullName
    Install $uninstall
    Check-MonitorIconsRemoved
    if ((Get-Service CustosService).Status -ne 'Running') { throw 'Uninstall affected the Windows client' }
    if (Get-Service CustosMonitorWeb,CustosMonitorDB -ErrorAction SilentlyContinue) { throw 'Control Panel services still registered' }
    if (Get-ScheduledTask -TaskName 'CUSTOS Monitor maintenance' -ErrorAction SilentlyContinue) { throw 'Maintenance task still registered' }
    if (!(Test-Path "$app\data\keys\server.key")) { throw 'Uninstall removed the Control Panel key' }

    # Exercise the other first-install choice on the same disposable runner.
    # Keep the protected ACLs on the same volume and isolate generated files from the LAN install.
    Rename-Item -LiteralPath $app -NewName ("CUSTOS Monitor-local-{0}" -f [guid]::NewGuid())
    # Exercise the published preview with the exact EXE that Release will put in the draft.
    if (!$PreviousInstaller -and $currentVersion -eq [version]'2.0.2') {
        $PreviousInstaller = Join-Path $env:RUNNER_TEMP 'CUSTOS-Monitor-Setup-2.0.0-x64.exe'
        curl.exe --fail --silent --show-error --location --retry 3 'https://github.com/openpass1/custos/releases/download/server-v2.0.0/CUSTOS-Monitor-Setup-2.0.0-x64.exe' -o $PreviousInstaller
        if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $PreviousInstaller -Algorithm SHA256).Hash -ne 'ee44fd71051b8dfde6877fdae9ef5eea0b9290ea5aa9bbba7fbc698e6a9d82e4') {
            throw 'Unexpected Windows Setup for the published Control Panel 2.0.0'
        }
    }
    $lanInstaller = if ($PreviousInstaller) { $PreviousInstaller } else { $Installer }
    Write-Host "Testing LAN installation of $(Split-Path $lanInstaller -Leaf) and upgrade to $(Split-Path $Installer -Leaf)"
    $env:CUSTOS_ADMIN_PASSWORD = $env:SMOKE_ADMIN_PASSWORD
    Install $lanInstaller '/TASKS=lan'
    $env:CUSTOS_ADMIN_PASSWORD = $null
    Wait-Health
    $address = "http://" + $env:COMPUTERNAME + ":8088"
    Check-MonitorIcons $address $lanInstaller
    if ($sameVersionUpgrade) { Check experimental-schema }
    if (!(Check connection).StartsWith("$address#")) { throw 'Incorrect LAN connection string' }
    $health = Invoke-RestMethod "$address/api/health" -NoProxy
    $rule = Get-NetFirewallRule -Name 'CustosMonitorPrivate'
    if ($health.status -ne 'ok' -or $rule.Enabled -ne 'True' -or $rule.DisplayName -ne 'CUSTOS Control Panel' -or
        (Get-NetTCPConnection -LocalPort 33317 -State Listen).LocalAddress -ne '127.0.0.1') { throw 'Incorrect LAN listeners or firewall rule' }
    $null = Check analytics-fixture
    $lanBeforeUpgrade = Get-MonitorState
    Set-NetFirewallRule -Name 'CustosMonitorPrivate' -NewDisplayName 'CUSTOS Monitor'
    Install $Installer
    Wait-Health
    Check runtime
    Check-MonitorIcons $address
    Assert-MonitorState $lanBeforeUpgrade
    Write-Host 'LAN upgrade preserved identity, task, run and inventory. Installed migrations verified.'
    if ((Get-NetFirewallRule -Name 'CustosMonitorPrivate').DisplayName -ne 'CUSTOS Control Panel') {
        throw 'Upgrade did not rename the LAN firewall rule'
    }
    Test-MonitorRecovery $address $true
    Install $uninstall
    Check-MonitorIconsRemoved
    if (Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue) { throw 'Uninstall left the firewall rule' }
} catch {
    Get-Content "$app\monitor-setup.log","$app\data\var\apache\error.log","$app\data\var\php-error.log" -Tail 15 -ErrorAction SilentlyContinue | Out-Host
    Get-ChildItem "$app\data\db\*.err" -ErrorAction SilentlyContinue | Get-Content -Tail 12
    throw
}
