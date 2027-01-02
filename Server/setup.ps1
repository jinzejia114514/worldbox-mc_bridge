# Only the installer process uses this PATH. No machine-wide changes.
param([switch]$Mirror)
$ErrorActionPreference = 'Stop'
Set-Location -LiteralPath $PSScriptRoot
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
$ProgressPreference = 'SilentlyContinue'
$rt = [IO.Directory]::CreateDirectory((Join-Path $PSScriptRoot 'runtime')).FullName
$lock = [IO.File]::Open((Join-Path $rt 'setup.lock'), 'OpenOrCreate', 'ReadWrite', 'None')
function Expand-VerifiedRuntime($Uri, $Hash, $Name) {
    $stage = Join-Path $rt ([guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($stage)
    $zip = Join-Path $stage 'download.zip'
    try {
        Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $zip -TimeoutSec 600
        if ((Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash -ne $Hash) { throw 'Runtime SHA256 mismatch' }
        $dest = Join-Path $stage 'files'
        Expand-Archive -LiteralPath $zip -DestinationPath $dest
        if ($Name -eq 'jdk21') { $dest = (Get-ChildItem -LiteralPath $dest -Directory | Select-Object -First 1).FullName }
        $target = Join-Path $rt $Name
        if (Test-Path -LiteralPath $target) { throw "Incomplete runtime at $target" }
        Move-Item -LiteralPath $dest -Destination $target
    } finally {
        if ((Split-Path -Parent (Resolve-Path -LiteralPath $stage).Path) -eq $rt) {
            Remove-Item -LiteralPath $stage -Recurse -Force
        }
    }
}
try {
    Write-Output 'WBMC:1'
    $jdk = $null
    foreach ($candidate in @("$rt\jdk21", $env:JAVA_HOME, "$env:ProgramFiles\Java\jdk-21")) {
        if ($candidate -and (Test-Path -LiteralPath "$candidate\bin\server\jvm.dll") -and
            (Test-Path -LiteralPath "$candidate\bin\javac.exe") -and
            (Select-String -LiteralPath "$candidate\release" -Pattern '^JAVA_VERSION="21[."]' -Quiet)) {
            $jdk = $candidate
            break
        }
    }
    if (!$jdk) {
        $info = Invoke-RestMethod -Uri 'https://api.adoptium.net/v3/assets/latest/21/hotspot?architecture=x64&image_type=jdk&os=windows&vendor=eclipse' -TimeoutSec 40
        $package = $info[0].binary.package
        if ($package.link -notlike 'https://github.com/adoptium/*' -or $package.checksum -notmatch '^[a-f0-9]{64}$') { throw 'Invalid JDK package' }
        Expand-VerifiedRuntime $package.link $package.checksum 'jdk21'
        $jdk = "$rt\jdk21"
    }
    Write-Output 'WBMC:2'
    $py = Get-Command python.exe -CommandType Application -ErrorAction SilentlyContinue | Where-Object Source -NotLike '*\WindowsApps\*' | Select-Object -First 1
    if ($py) {
        & $py.Source -c 'import sys; sys.exit(sys.version_info < (3, 10))'
        if ($LASTEXITCODE) { $py = $null }
    }
    if (!$py) {
        if (!(Test-Path -LiteralPath "$rt\python\python.exe")) {
            Expand-VerifiedRuntime 'https://www.python.org/ftp/python/3.13.12/python-3.13.12-embed-amd64.zip' '76f238f606250c87c6beac75dccd35ee99070a13490555936abb6cb64ecce3d0' 'python'
        }
        Set-Content -LiteralPath "$rt\python\python313._pth" -Encoding ascii -Value @('python313.zip','.','..\..\neo')
        $env:Path = "$rt\python;" + $env:Path
    } else { $env:Path = (Split-Path -Parent $py.Source) + ';' + $env:Path }
    Write-Output 'WBMC:3'
    & "$PSScriptRoot\prepare.ps1" -Jdk $jdk -Mirror:$Mirror
    Write-Output 'WBMC:6'
} finally { $lock.Dispose() }
