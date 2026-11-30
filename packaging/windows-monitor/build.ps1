# Build an offline x64 installer. Only this build step needs network access.
param([Parameter(Mandatory)][string]$Output)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$work = Join-Path ([IO.Path]::GetTempPath()) ("custos-monitor-build-" + [guid]::NewGuid())
$stage = Join-Path $work 'stage'
New-Item $stage, $Output -ItemType Directory -Force | Out-Null
$Output = (Resolve-Path $Output).Path

function Download($url, $name, $sha256) {
    $file = Join-Path $work $name
    curl.exe --fail --location --silent --show-error --retry 3 --output $file $url
    if ($LASTEXITCODE -ne 0) { throw "Download failed: $url" }
    $actual = (Get-FileHash $file -Algorithm SHA256).Hash
    if ($actual -ne $sha256) { throw "SHA-256 mismatch for $name ($actual)" }
    return $file
}
function Expand-Bundle($file, $destination) {
    & 7z x '-bso0' '-bsp0' "-o$destination" $file | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Extraction failed: $file" }
}

try {
    $apache = Download 'https://www.apachelounge.com/download/VS18/binaries/httpd-2.4.71-261112-Win64-VS18.zip' 'apache.zip' '44961A929DFF16B767B3ADBCEA55760A942A00239B2891DC55806BE34029E1FC'
    Expand-Bundle $apache "$work/apache"
    Move-Item "$work/apache/Apache24" "$stage/apache"

    $phpFile = 'php-8.5.13-Win32-vs17-x64.zip'
    $phpHash = '792FE1553895EE98F9BC3C9D50C539910F7D0066676A6523207CA91429D4D475'
    try { $php = Download "https://downloads.php.net/~windows/releases/$phpFile" 'php.zip' $phpHash }
    catch { $php = Download "https://downloads.php.net/~windows/releases/archives/$phpFile" 'php.zip' $phpHash }
    Expand-Bundle $php "$stage/php"

    $mariaBase = 'https://archive.mariadb.org/mariadb-11.8.10/winx64-packages'
    $mariaFile = 'mariadb-11.8.10-winx64.zip'
    $sums = (Invoke-WebRequest "$mariaBase/sha256sums.txt" -UseBasicParsing).Content
    if ($sums -is [byte[]]) { $sums = [Text.Encoding]::ASCII.GetString($sums) }
    if ($sums -notmatch "(?im)^([a-f0-9]{64})\s+\*?$([regex]::Escape($mariaFile))\s*$") { Write-Host ($sums.Substring(0, [Math]::Min(900, $sums.Length)))
        $release = Invoke-RestMethod 'https://downloads.mariadb.org/rest-api/mariadb/11.8.10/'
        $entry = $release.release_data.'11.8.10'.files | Where-Object file_name -eq $mariaFile
        if (!$entry.checksum.sha256) { throw "No vendor checksum for ${mariaFile}: $($entry | ConvertTo-Json -Depth 4)" }
        $mariaHash = $entry.checksum.sha256
    } else { $mariaHash = $Matches[1] }
    $maria = Download "$mariaBase/$mariaFile" $mariaFile $mariaHash
    Write-Host "MariaDB SHA-256: $mariaHash"
    Expand-Bundle $maria "$work/maria"
    Move-Item "$work/maria/mariadb-11.8.10-winx64" "$stage/mariadb"
    Get-ChildItem "$stage/mariadb" -Recurse -Filter *.pdb | Remove-Item -Force

    $vc = Download 'https://download.visualstudio.microsoft.com/download/pr/78d061c5-9ef3-42ab-98ed-3309d1095dc4/9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9/VC_redist.x64.exe' 'VC_redist.x64.exe' '9C02C9ED120F671B900E6B9471D890E3B2414117A7E53F4AE2E855466FA2B7C9'
    Move-Item $vc $stage
    $site = New-Item "$stage/site" -ItemType Directory
    foreach ($name in 'bin','config','lang','migrations','public','src','templates','tools','vendor','composer.json','composer.lock','THIRD-PARTY-NOTICES.txt') {
        Copy-Item "$root/server/$name" $site.FullName -Recurse
    }
    Remove-Item "$site/config/config.php","$site/config/keys" -Force -Recurse -ErrorAction SilentlyContinue
    Copy-Item "$root/LICENSE" $site.FullName
    $version = [regex]::Match((Get-Content "$site/src/App.php" -Raw), "const VERSION = '([0-9.]+)'").Groups[1].Value
    if (!$version) { throw 'Missing Monitor version' }
    $compiler = Join-Path ${env:ProgramFiles(x86)} 'Inno Setup 6/ISCC.exe'
    & $compiler "/DStage=$stage" "/DMonitorVersion=$version" "/O$Output" "$PSScriptRoot/monitor.iss"
    if ($LASTEXITCODE -ne 0) { throw 'ISCC failed' }
} finally {
    Remove-Item $work -Recurse -Force
}
