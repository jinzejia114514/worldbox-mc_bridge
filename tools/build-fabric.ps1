#Requires -Version 5.1
# Build against the local, already-launched Minecraft 1.21.1 Fabric profile using intermediary names.
param(
    [Parameter(Mandatory)] [string]$Profile,
    [string]$Jdk = $env:JAVA_HOME,
    [string]$Libraries = (Join-Path (Split-Path (Split-Path $Profile)) "libraries")
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot
$version = Split-Path $Profile -Leaf
$manifest = Get-Content "$Profile/$version.json" -Raw | ConvertFrom-Json
$game = Get-ChildItem "$Profile/.fabric/remappedJars/minecraft-1.21.1-*/client-intermediary.jar" | Sort-Object LastWriteTime -Descending | Select-Object -First 1
$mods = Get-ChildItem "$Profile/.fabric/processedMods/*.jar"
if (!$game -or !$mods -or !$Jdk) { throw 'Need a launched 1.21.1 Fabric profile with Fabric API, and a JDK 21 directory.' }
$paths = foreach ($entry in $manifest.libraries) {
    $part = $entry.name.Split(':')
    if ($part.Length -ne 3) {continue}
    $group = $part[0].Replace('.','/')
    $candidate = "$Libraries/$group/$($part[1])/$($part[2])/$($part[1])-$($part[2]).jar"
    if (Test-Path -LiteralPath $candidate) { $candidate }
}
# Some launchers only install Fabric Loader into the profile's launch classpath and do not
# repeat it in the vanilla-style version json. Add it explicitly from the shared libraries.
$loaderVersion = if ($version -match 'Fabric_(.+)$') { $Matches[1] } else { $null }
$loader = $null
if ($loaderVersion) {
    $candidate = "$Libraries/net/fabricmc/fabric-loader/$loaderVersion/fabric-loader-$loaderVersion.jar"
    if (Test-Path -LiteralPath $candidate) { $loader = Get-Item -LiteralPath $candidate }
}
if (!$loader) {
    $loader = Get-ChildItem "$Libraries/net/fabricmc/fabric-loader/*/fabric-loader-*.jar" -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1
}
if (!$loader) { throw 'fabric-loader jar was not found in the shared libraries directory.' }
$cp = (@($game.FullName, $loader.FullName) + $mods.FullName + $paths) -join ';'
# Isolate compiler output so removed nested classes cannot leak into a later jar.
$bin = [IO.Path]::GetFullPath((Join-Path $root "bin"))
$out = Join-Path $bin ("fabric-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $out | Out-Null
try {
    & "$Jdk/bin/javac.exe" -encoding UTF-8 -proc:none --release 21 -cp $cp -d $out "$root/Fabric/BridgeView.java" "$root/Fabric/KingdomAtlas.java"
    if ($LASTEXITCODE -ne 0) { throw "Java compilation failed" }
    Copy-Item "$root/Fabric/assets" -Destination $out -Recurse -Force
    Copy-Item "$root/Fabric/fabric.mod.json" -Destination $out -Force
    $jar = "$root/bin/wbmc-view-0.7.1.jar"
    & "$Jdk/bin/jar.exe" --create --file $jar -C $out .
    if ($LASTEXITCODE -ne 0) { throw "jar failed" }
    Write-Output "Built $jar"
} finally {
    if ([IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($out)) -eq $bin -and
        [IO.Path]::GetFileName($out) -match '^fabric-[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $out -Recurse -Force
    }
}
