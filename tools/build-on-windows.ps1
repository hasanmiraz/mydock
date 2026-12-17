# Builds MyDock on a Windows PC: build\MyDock.apk (what tools/build-apk.sh makes) and build\windows\x64\MyDock.exe.
# Needs a JDK (17 or newer), the Android SDK (build-tools and a platform) and the .NET 9 SDK, as folders:
#   tools\build-on-windows.ps1 -Jdk C:\sdk\jdk -AndroidSdk C:\sdk\android -Dotnet C:\sdk\dotnet
# -Only apk / exe builds one of them. The phone app's signing key is made on the first build, in signing\ (kept out of git,
# readable by you only). Keep a copy somewhere safe: Android takes updates only from the same key.
param(
    [Parameter(Mandatory)] [string]$Jdk,
    [Parameter(Mandatory)] [string]$AndroidSdk,
    [string]$Dotnet,
    [ValidateSet('all', 'apk', 'exe')] [string]$Only = 'all'
)
$ErrorActionPreference = 'Stop'
$Root = Split-Path $PSScriptRoot -Parent
$Version = (Get-Content (Join-Path $Root 'VERSION') -Raw).Trim()
$env:JAVA_HOME = $Jdk
$env:PATH = (Join-Path $Jdk 'bin') + ';' + $env:PATH

function Invoke-Tool([string]$Exe, [string[]]$Arguments) {
    # a tool's warnings on stderr are not failures: only its exit code counts
    $ErrorActionPreference = 'Continue'
    & $Exe @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path $Exe -Leaf) failed ($LASTEXITCODE)" }
}
function Get-Newest([string]$Pattern) {
    Get-ChildItem $Pattern -Directory | Sort-Object { [version](([regex]::Match($_.Name, '[\d.]+$').Value + '.0').Trim('.')) } | Select-Object -Last 1 -ExpandProperty FullName
}
function Write-Plain([string]$Path, [string]$Text) { [IO.File]::WriteAllText($Path, $Text, (New-Object Text.UTF8Encoding($false))) }

function Build-Apk {
    $bt = Get-Newest (Join-Path $AndroidSdk 'build-tools\*')
    $jar = Join-Path (Get-Newest (Join-Path $AndroidSdk 'platforms\*')) 'android.jar'
    $src = Join-Path $Root 'android'
    $out = Join-Path $Root 'build\apk'
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    New-Item -ItemType Directory -Force "$out\classes", "$out\dex" | Out-Null
    $code = [int][math]::Floor([DateTimeOffset]::UtcNow.ToUnixTimeSeconds() / 60) - 26000000 # as build-apk.sh: it only ever rises

    Invoke-Tool "$bt\aapt2.exe" @('compile', '--dir', "$src\res", '-o', "$out\res.zip")
    Invoke-Tool "$bt\aapt2.exe" @('link', '-I', $jar, '--manifest', "$src\AndroidManifest.xml", '-o', "$out\base.apk",
        '--min-sdk-version', '30', '--target-sdk-version', '36', '--version-code', "$code", '--version-name', $Version, "$out\res.zip")
    $libs = @(Get-ChildItem "$src\libs\*.jar" | ForEach-Object FullName)
    $java = @(Get-ChildItem "$src\src" -Recurse -Filter *.java | ForEach-Object FullName)
    Invoke-Tool "$Jdk\bin\javac.exe" (@('-nowarn', '-encoding', 'UTF-8', '--release', '11', '-classpath', ((@($jar) + $libs) -join ';'), '-d', "$out\classes") + $java)
    Invoke-Tool "$Jdk\bin\jar.exe" @('--create', '--no-manifest', '--file', "$out\classes.jar", '-C', "$out\classes", '.')
    Invoke-Tool "$Jdk\bin\java.exe" (@('-cp', "$bt\lib\d8.jar", 'com.android.tools.r8.R8', '--release', '--min-api', '30', '--lib', $jar,
        '--pg-conf', "$src\shrink.pro", '--output', "$out\dex", "$out\classes.jar") + $libs)
    Invoke-Tool "$Jdk\bin\jar.exe" @('--update', '--no-manifest', '--file', "$out\base.apk", '-C', "$out\dex", 'classes.dex')
    Invoke-Tool "$bt\zipalign.exe" @('-p', '-f', '4', "$out\base.apk", "$out\aligned.apk")

    $signing = Join-Path $Root 'signing'
    $ks = Join-Path $signing 'android.p12'; $pw = Join-Path $signing 'android-password'
    if (-not (Test-Path $ks)) {
        New-Item -ItemType Directory -Force $signing | Out-Null
        # this user only, nothing inherited: set on the folder before the key is in it
        $me = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
        Invoke-Tool "$env:SystemRoot\System32\icacls.exe" @($signing, '/inheritance:r', '/grant:r', "*${me}:(OI)(CI)F", '/Q')
        $bytes = New-Object byte[] 24
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create(); $rng.GetBytes($bytes); $rng.Dispose()
        Write-Plain $pw ([Convert]::ToBase64String($bytes) -replace '[+/=]', '')
        Invoke-Tool "$Jdk\bin\keytool.exe" @('-genkeypair', '-keystore', $ks, '-storetype', 'PKCS12', '-alias', 'mydock', '-keyalg', 'RSA',
            '-keysize', '3072', '-validity', '10000', '-dname', 'CN=MyDock', '-storepass:file', $pw, '-keypass:file', $pw)
        Write-Host "made the phone app's signing key ($ks)"
    }
    $apk = Join-Path $Root 'build\MyDock.apk'
    Invoke-Tool "$Jdk\bin\java.exe" @('-jar', "$bt\lib\apksigner.jar", 'sign', '--ks', $ks, '--ks-pass', "file:$pw", '--out', $apk, "$out\aligned.apk")
    Remove-Item "$apk.idsig" -ErrorAction Ignore
    Invoke-Tool "$Jdk\bin\java.exe" @('-jar', "$bt\lib\apksigner.jar", 'verify', '--min-sdk-version', '30', $apk)
    Write-Plain (Join-Path $Root 'build\apk-version.txt') "$code`n"
    Write-Host "built $apk ($Version, $code, $([int]((Get-Item $apk).Length / 1KB)) KB)"
}

function Get-Adb {
    # Google's adb, for the cable link: inside the exe as Google signed it, with its licences. Fetched once per version.
    $pin = (Get-Content (Join-Path $Root 'windows\adb-version.txt') -Raw).Trim()
    $zip = Join-Path $Root 'build\adb.zip'; $have = Join-Path $Root 'build\adb-version.txt'
    if ((Test-Path $zip) -and (Test-Path $have) -and (Get-Content $have -Raw).Trim() -eq $pin) { return }
    $version, $sum = $pin -split ' '
    $tmp = Join-Path $Root 'build\adb'
    if (Test-Path $tmp) { Remove-Item $tmp -Recurse -Force }
    New-Item -ItemType Directory -Force $tmp | Out-Null
    $ProgressPreference = 'SilentlyContinue'
    Invoke-WebRequest "https://dl.google.com/android/repository/platform-tools_r$version-win.zip" -OutFile "$tmp\all.zip" -UseBasicParsing
    if ((Get-FileHash "$tmp\all.zip" -Algorithm SHA256).Hash -ne $sum) { throw "Google's adb archive is not the expected one (windows\adb-version.txt)" }
    Expand-Archive "$tmp\all.zip" $tmp
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Compress-Archive -Path ('adb.exe', 'AdbWinApi.dll', 'AdbWinUsbApi.dll', 'NOTICE.txt', 'source.properties' | ForEach-Object { "$tmp\platform-tools\$_" }) -DestinationPath $zip
    Write-Plain $have "$pin`n"
    Remove-Item $tmp -Recurse -Force
    Write-Host "adb $version"
}

function Build-Exe {
    if (-not $Dotnet) { throw 'give the .NET 9 SDK folder with -Dotnet' }
    Get-Adb
    $env:DOTNET_ROOT = $Dotnet; $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'; $env:DOTNET_NOLOGO = '1'
    $out = Join-Path $Root 'build\windows\x64'
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    Invoke-Tool "$Dotnet\dotnet.exe" @('publish', (Join-Path $Root 'windows\MyDock.csproj'), '-c', 'Release', '-r', 'win-x64', '-o', $out, "-p:Version=$Version", '-nologo', '-v', 'quiet')
    Write-Host "built $out\MyDock.exe ($([int]((Get-Item "$out\MyDock.exe").Length / 1KB)) KB)"
}

if ($Only -ne 'exe') { Build-Apk }
if ($Only -ne 'apk') { Build-Exe }
