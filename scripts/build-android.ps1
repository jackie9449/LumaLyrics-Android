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
) | Where-Object {
    $_ -and (Test-Path -LiteralPath (Join-Path $_ 'platforms/android-36/android.jar') -PathType Leaf)
} | Select-Object -First 1
if (-not $androidSdk) { throw 'Android SDK Platform 36 not found. Set ANDROID_HOME to an SDK containing platforms/android-36/android.jar.' }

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

$buildOptions = @()
if ($Configuration -eq 'Release') {
    $releaseObj = Join-Path (Split-Path -Parent $project) 'obj/Release'
    if (Test-Path -LiteralPath $releaseObj -PathType Container) {
        $resolvedObj = (Resolve-Path -LiteralPath $releaseObj).ProviderPath
        $workspacePrefix = (Resolve-Path -LiteralPath $projectRoot).ProviderPath.TrimEnd('\', '/') +
            [IO.Path]::DirectorySeparatorChar
        if (-not $resolvedObj.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
            throw "Release intermediate directory is outside the workspace: $resolvedObj"
        }
        Remove-Item -LiteralPath $resolvedObj -Recurse -Force
    }
    $buildOptions = @('--no-incremental')
}

Invoke-Dotnet restore $project @properties
Invoke-Dotnet build $project -c $Configuration --no-restore @buildOptions @properties

if ($Configuration -eq 'Release') {
    $abi = if ($Rid -eq 'android-arm64') { 'arm64-v8a' } else { 'x86_64' }
    $entryName = "lib/$abi/libxamarin-app.so"
    $apk = Join-Path (Split-Path -Parent $project) 'bin/Release/net10.0-android/com.lumalyrics.android-Signed.apk'
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::OpenRead($apk)
    try {
        $entry = $archive.GetEntry($entryName)
        if (-not $entry) { throw "Missing $entryName in $apk." }
        $stream = $entry.Open()
        $buffer = [IO.MemoryStream]::new()
        try {
            $stream.CopyTo($buffer)
            $libraryText = [Text.Encoding]::ASCII.GetString($buffer.ToArray())
            foreach ($symbol in @(
                'Java_com_lumalyrics_android_MainActivity_n_1onCreate'
                'Java_com_lumalyrics_android_LyricsOverlayService_n_1onCreate'
            )) {
                if (-not $libraryText.Contains($symbol)) { throw "Missing JNI marshal symbol $symbol in $entryName." }
            }
        }
        finally {
            $buffer.Dispose()
            $stream.Dispose()
        }
        Write-Host "Verified JNI marshal symbols in $entryName."
    }
    finally { $archive.Dispose() }
}
