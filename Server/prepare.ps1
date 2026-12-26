param([string]$Jdk=$env:JAVA_HOME)
$ErrorActionPreference='Stop'
if(!$Jdk){$Jdk='C:\Program Files\Java\jdk-21'}
Push-Location $PSScriptRoot
try {
    New-Item -Force -ItemType Directory runtime/host,runtime/game,run | Out-Null
    if(!(Test-Path runtime/server.jar)) {
        Invoke-WebRequest 'https://piston-data.mojang.com/v1/objects/59353fb40c36d304f2035d51e7d6e6baa98dc05c/server.jar' -OutFile runtime/server.jar
    }
    & "$Jdk/bin/javac.exe" -encoding UTF-8 --add-exports=java.base/jdk.internal.org.objectweb.asm=ALL-UNNAMED -d runtime/build Prepare.java Hooks.java
    if($LASTEXITCODE){throw 'Build adapter compilation failed'}
    & "$Jdk/bin/java.exe" --add-exports=java.base/jdk.internal.org.objectweb.asm=ALL-UNNAMED -cp runtime/build Prepare
    if($LASTEXITCODE){throw 'Runtime preparation failed'}
    & "$Jdk/bin/javac.exe" -encoding UTF-8 -d runtime/host Host.java Verify.java
    if($LASTEXITCODE){throw 'Host compilation failed'}
    $libs=(Get-ChildItem runtime/libraries -Recurse -Filter '*.jar').FullName -join ';'
    & "$Jdk/bin/javac.exe" -proc:none -encoding UTF-8 -classpath "runtime/host;runtime/local-1.21.1.jar;$libs" -d runtime/game Session.java Terrain.java Realms.java Stronghold.java Mirrors.java WbmcPayload.java WbmcChannels.java ChannelCheck.java
    if($LASTEXITCODE){throw 'Game adapter compilation failed'}
    & "$Jdk/bin/java.exe" -Xverify:all "-Dlog4j.configurationFile=$PSScriptRoot/log4j2.xml" "-Duser.dir=$PSScriptRoot/runtime/build" -cp "$PSScriptRoot/runtime/host" Verify
    if($LASTEXITCODE){throw 'Adapter verification failed'}
    if(!(Test-Path run/embedded.properties)){Copy-Item embedded.properties run/embedded.properties}
    if(!(Test-Path run/eula.txt)){Write-Host 'Review https://aka.ms/MinecraftEULA and create run/eula.txt before starting.'}
} finally { Pop-Location }
