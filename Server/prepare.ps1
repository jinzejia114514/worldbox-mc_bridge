param([string]$Jdk=$env:JAVA_HOME, [string]$LibraryCache, [switch]$Mirror)
$ErrorActionPreference='Stop'
if(!$Jdk){$Jdk='C:\Program Files\Java\jdk-21'}
$Jdk=(Resolve-Path -LiteralPath $Jdk).Path
$options=@('--jdk',$Jdk)
if($LibraryCache){$options+=@('--cache',(Resolve-Path -LiteralPath $LibraryCache).Path)}
if($Mirror){$options+='--mirror'}
Push-Location $PSScriptRoot
try {
    & python -B neo/install.py @options
    if($LASTEXITCODE){throw 'NeoForge preparation failed. See runtime/neo/processors.log'}
    Write-Output "WBMC:5"
    & python -B neo/build.py $Jdk
    if($LASTEXITCODE){throw 'NeoForge bridge build failed'}
    [IO.File]::WriteAllText((Join-Path $PSScriptRoot 'runtime\jdk.path'), $Jdk)
    if(!(Test-Path run/embedded.properties)){Copy-Item embedded.properties run/embedded.properties}
    if(!(Test-Path run/eula.txt)){Write-Host 'Review https://aka.ms/MinecraftEULA and create run/eula.txt before starting.'}
} finally { Pop-Location }
