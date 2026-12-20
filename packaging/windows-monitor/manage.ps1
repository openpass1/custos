# Windows PowerShell 5.1. Run by the CUSTOS Control Panel installer.
param([Parameter(Mandatory)][ValidateSet('Install','Stop','Remove')][string]$Action, [string]$Language = 'en')
$ErrorActionPreference = 'Stop'
$app = $PSScriptRoot
$state = "$app\data"
$dbService = 'CustosMonitorDB'
$webService = 'CustosMonitorWeb'
$taskName = 'CUSTOS Monitor maintenance'
$php = "$app\php\php.exe"
$env:PHPRC = "$app\php\php.ini"
$env:OPENSSL_CONF = "$app\php\extras\ssl\openssl.cnf"
$env:PATH = "$app\php;$env:SystemRoot\System32;$env:SystemRoot"
function Run([string]$file, [string[]]$arguments) {
    # Native programs also use stderr for success messages (notably httpd -t).
    $ErrorActionPreference = 'Continue'
    $output = & $file @arguments 2>&1
    if ($LASTEXITCODE -ne 0) {
        $message = ($output | Select-Object -Last 8) -join [Environment]::NewLine
        if ($rootPassword) { $message = $message.Replace($rootPassword, '[redacted]') }
        throw "$(Split-Path $file -Leaf) exited with ${LASTEXITCODE}: $message"
    }
}
function Write-Text($path, $value) {
    [IO.File]::WriteAllText($path, $value, (New-Object Text.UTF8Encoding($false)))
}
function New-Secret {
    $bytes = New-Object byte[] 32
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    return [BitConverter]::ToString($bytes).Replace('-', '')
}
function Stop-Monitor {
    foreach ($name in $webService,$dbService) {
        $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
        if ($service -and !$service.PathName.StartsWith(('"' + $app + '\'), [StringComparison]::OrdinalIgnoreCase)) {
            throw "Service name $name belongs to a different installation."
        }
    }
    if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) {
        Disable-ScheduledTask -TaskName $taskName | Out-Null
        Stop-ScheduledTask -TaskName $taskName
    }
    foreach ($name in $webService,$dbService) {
        if (Get-Service $name -ErrorAction SilentlyContinue) { Stop-Service $name }
    }
}

try {
    Stop-Monitor
    if ($Action -eq 'Stop') { return }
    if ($Action -eq 'Remove') {
        if (Get-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue) { Unregister-ScheduledTask $taskName -Confirm:$false }
        foreach ($name in $webService,$dbService) {
            if (Get-Service $name -ErrorAction SilentlyContinue) { Run sc.exe @('delete',$name) }
        }
        Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
        return
    }

    New-Item $state -ItemType Directory -Force | Out-Null
    # The parent is under Program Files. Only Administrators and SYSTEM inherit access to secrets.
    Run icacls.exe @($state,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)F','*S-1-5-32-544:(OI)(CI)F','*S-1-5-19:RX')
    $settingsFile = "$state\settings.json"
    if (!(Test-Path $settingsFile)) {
        $lan = $env:CUSTOS_MONITOR_LAN -eq '1'
        $hostName = if ($lan) { $env:COMPUTERNAME } else { '127.0.0.1' }
        $cfg = [ordered]@{ dbPort=33317; dbPassword=(New-Secret); port=8088; lan=$lan; url="http://${hostName}:8088"; timezone='UTC' }
        Write-Text $settingsFile ($cfg | ConvertTo-Json)
    }
    $cfg = Get-Content $settingsFile -Raw | ConvertFrom-Json
    $port = [int]$cfg.port
    $dbPort = [int]$cfg.dbPort
    foreach ($needed in $port,$dbPort) {
        if (Get-NetTCPConnection -State Listen -LocalPort $needed -ErrorAction SilentlyContinue) { throw "Port $needed is in use" }
    }
    if (!(Test-Path "$state\root.txt")) { Write-Text "$state\root.txt" (New-Secret) }
    $rootPassword = Get-Content "$state\root.txt" -Raw
    foreach ($dir in 'db','var','keys','var\apache','var\tmp') { New-Item "$state\$dir" -ItemType Directory -Force | Out-Null }
    $path = $app.Replace('\','/')
    $bind = if ($cfg.lan) { '0.0.0.0' } else { '127.0.0.1' }
    $localAccount = ([Security.Principal.SecurityIdentifier]'S-1-5-19').Translate([Security.Principal.NTAccount]).Value

    # Only the site account and scheduled maintenance read the application DB password.
    Run icacls.exe @($settingsFile,'/grant:r','*S-1-5-19:R')
    foreach ($dir in 'var','keys') { Run icacls.exe @("$state\$dir",'/grant:r','*S-1-5-19:(OI)(CI)M') }
    $roots = New-Object Security.Cryptography.X509Certificates.X509Store('Root', 'LocalMachine')
    $roots.Open('ReadOnly')
    try {
        $certs = foreach ($cert in $roots.Certificates) {
            "-----BEGIN CERTIFICATE-----"
            [Convert]::ToBase64String($cert.RawData, 'InsertLineBreaks')
            "-----END CERTIFICATE-----"
        }
    } finally { $roots.Close() }
    Write-Text "$app\php\ca.pem" ($certs -join "`r`n")
    Write-Text "$app\php\php.ini" @"
extension_dir="$path/php/ext"
extension=curl
extension=mbstring
extension=openssl
extension=pdo_mysql
extension=zip
date.timezone=UTC
output_buffering=4096
display_errors=Off
log_errors=On
error_log="$path/data/var/php-error.log"
session.save_path="$path/data/var/sessions"
sys_temp_dir="$path/data/var/tmp"
upload_tmp_dir="$path/data/var/tmp"
openssl.cafile="$path/php/ca.pem"
curl.cainfo="$path/php/ca.pem"
post_max_size=260M
upload_max_filesize=256M
expose_php=Off
"@
    Write-Text "$app\httpd.conf" @"
ServerRoot "$path/apache"
ServerName localhost
Listen ${bind}:$port
LoadModule mpm_winnt_module modules/mod_mpm_winnt.so
LoadModule authz_core_module modules/mod_authz_core.so
LoadModule dir_module modules/mod_dir.so
LoadModule rewrite_module modules/mod_rewrite.so
LoadModule mime_module modules/mod_mime.so
LoadModule php_module "$path/php/php8apache2_4.dll"
PHPIniDir "$path/php"
TypesConfig conf/mime.types
DirectoryIndex index.php
ThreadsPerChild 16
ServerTokens Prod
ServerSignature Off
DefaultRuntimeDir "$path/data/var/apache"
ErrorLog "$path/data/var/apache/error.log"
PidFile "$path/data/var/apache/httpd.pid"
DocumentRoot "$path/site/public"
<Directory />
    Require all denied
</Directory>
<Directory "$path/site/public">
    Options -Indexes +FollowSymLinks
    AllowOverride None
    Require all granted
    RewriteEngine On
    RewriteCond %{REQUEST_FILENAME} !-f
    RewriteCond %{REQUEST_FILENAME} !-d
    RewriteRule ^ index.php [END]
    <FilesMatch "\.php$">
        SetHandler application/x-httpd-php
    </FilesMatch>
</Directory>
"@
    # The Windows Apache binary usually compiles its MPM in. Load it only for a modular distribution.
    if (!(Test-Path "$app\apache\modules\mod_mpm_winnt.so")) {
        Write-Text "$app\httpd.conf" ((Get-Content "$app\httpd.conf" -Raw) -replace '(?m)^LoadModule mpm_winnt_module .*\r?\n','')
    }
    Write-Text "$app\my.ini" @"
[mysqld]
basedir="$path/mariadb"
datadir="$path/data/db"
bind-address=127.0.0.1
port=$dbPort
skip-name-resolve
innodb_buffer_pool_size=64M
max_connections=30
"@
    if (!(Test-Path "$state\db\mysql")) {
        Run "$app\mariadb\bin\mariadb-install-db.exe" @("--datadir=$state\db","--password=$rootPassword")
    }
    if (!(Get-Service $dbService -ErrorAction SilentlyContinue)) {
        New-Service -Name $dbService -BinaryPathName ('"' + $app + '\mariadb\bin\mariadbd.exe" --defaults-file="' + $app + '\my.ini" ' + $dbService) -StartupType Automatic | Out-Null
    }
    Run sc.exe @('config',$dbService,'obj=',"NT SERVICE\$dbService")
    Run icacls.exe @($state,'/grant:r',"NT SERVICE\${dbService}:RX")
    Run icacls.exe @("$state\db",'/grant:r',"NT SERVICE\${dbService}:(OI)(CI)M")
    Start-Service $dbService
    Run $php @("$app\provision.php")
    # install.php prints the pairing code. Keep its output off the installer and CI logs.
    $options = @('--cron-added')
    if (!(Test-Path "$state\installed")) { $options += "--language=$Language" }
    $result = & $php "$app\site\bin\install.php" '--admin-login=admin' @options 2>&1
    if ($LASTEXITCODE -ne 0) { throw (($result | Where-Object { "$_" -notmatch 'Connection string|Registration code' }) -join "`n") }
    $env:CUSTOS_ADMIN_PASSWORD = $null
    Run "$app\apache\bin\httpd.exe" @('-t','-f',"$app\httpd.conf")
    if (!(Get-Service $webService -ErrorAction SilentlyContinue)) {
        Run "$app\apache\bin\httpd.exe" @('-k','install','-n',$webService,'-f',"$app\httpd.conf")
    }
    Run sc.exe @('config',$webService,'obj=','NT AUTHORITY\LocalService','depend=',$dbService)
    $registry = "HKLM:\SYSTEM\CurrentControlSet\Services\$webService"
    New-ItemProperty $registry -Name Environment -PropertyType MultiString -Value @("OPENSSL_CONF=$env:OPENSSL_CONF","PHPRC=$env:PHPRC","PATH=$env:PATH") -Force | Out-Null
    Start-Service $webService

    $actionSpec = New-ScheduledTaskAction -Execute $php -WorkingDirectory "$app\site" -Argument ('-c "' + $app + '\php\php.ini" "' + $app + '\site\bin\cron.php"')
    $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(5) -RepetitionInterval (New-TimeSpan -Minutes 1)
    $principal = New-ScheduledTaskPrincipal -UserId $localAccount -LogonType ServiceAccount
    $options = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew
    Register-ScheduledTask -TaskName $taskName -Action $actionSpec -Trigger $trigger -Settings $options -Principal $principal -Force | Out-Null
    if ($cfg.lan) {
        $rule = Get-NetFirewallRule -Name 'CustosMonitorPrivate' -ErrorAction SilentlyContinue
        if (!$rule) {
            New-NetFirewallRule -Name 'CustosMonitorPrivate' -DisplayName 'CUSTOS Control Panel' -Direction Inbound -Action Allow -Protocol TCP -LocalPort $port -RemoteAddress LocalSubnet -Profile Private,Domain | Out-Null
        } elseif ($rule.DisplayName -eq 'CUSTOS Monitor') {
            Set-NetFirewallRule -Name 'CustosMonitorPrivate' -NewDisplayName 'CUSTOS Control Panel'
        }
    }
    $shortcut = @(
        '[InternetShortcut]'
        "URL=$($cfg.url)"
        "IconFile=$app\monitor.ico"
        'IconIndex=0'
    )
    Set-Content -LiteralPath "$app\Monitor.url" -Value $shortcut -Encoding Unicode
    Write-Text "$state\installed" 'CUSTOS Monitor'
} catch {
    $message = $_.Exception.Message
    Write-Text "$app\monitor-setup.log" ("$Action failed at line $($_.InvocationInfo.ScriptLineNumber): $message")
    exit 1
}
