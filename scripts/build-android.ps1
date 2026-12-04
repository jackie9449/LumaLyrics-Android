param(
    [string]$Configuration = 'Debug',
    [ValidateSet('android-x64', 'android-arm64')]
    [string]$Rid = 'android-x64'
)

. "$PSScriptRoot/common.ps1"

$androidSdk = @(
    $env:ANDROID_HOME
    "$env:LOCALAPPDATA/Android/Sdk"
    "$env:LOCALAPPDATA/Packages/OpenAI.Codex_2p2nqsd0c76g0/LocalCache/Local/Android/Sdk"
) | Where-Object { $_ -and (Test-Path -LiteralPath (Join-Path $_ 'platforms') -PathType Container) } | Select-Object -First 1
if (-not $androidSdk) { throw 'Android SDK not found. Set ANDROID_HOME to the SDK directory.' }

$jdkRoot = Join-Path $projectRoot '.tools/jdk-21'
$jdkCandidates = @(Get-ChildItem -Path "$jdkRoot/jdk-*" -Directory -ErrorAction SilentlyContinue |
    Sort-Object Name -Descending | ForEach-Object FullName) + @($env:JAVA_HOME)
$javaSdk = $jdkCandidates | Where-Object {
    if (-not $_) { return $false }
    $release = Join-Path $_ 'release'
    (Test-Path -LiteralPath (Join-Path $_ 'bin/javac.exe') -PathType Leaf) -and
        (Test-Path -LiteralPath $release -PathType Leaf) -and
        ((Get-Content -LiteralPath $release -Raw) -match '(?m)^JAVA_VERSION="21(?:[."]|$)')
} | Select-Object -First 1
if (-not $javaSdk) { throw 'JDK 21 not found. Install it under .tools/jdk-21 or set JAVA_HOME.' }

$project = Join-Path $projectRoot 'src/LumaLyrics.Android/LumaLyrics.Android.csproj'
$properties = @(
    "-p:AndroidRid=$Rid"
    '-p:NuGetAudit=false'
    "-p:AndroidSdkDirectory=$androidSdk"
    "-p:JavaSdkDirectory=$javaSdk"
)
Invoke-Dotnet restore $project @properties
Invoke-Dotnet build $project -c $Configuration --no-restore @properties
