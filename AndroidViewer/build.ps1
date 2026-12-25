param(
    [string]$Jdk = 'D:\Unity\6000.5.7f1\Editor\Data\PlaybackEngines\AndroidPlayer\OpenJDK',
    [string]$Sdk = 'D:\Unity\6000.5.7f1\Editor\Data\PlaybackEngines\AndroidPlayer\SDK',
    [string]$BuildTools = '36.0.0'
)
$ErrorActionPreference = 'Stop'
if ($env:OS -ne 'Windows_NT') { throw 'This build uses Windows DPAPI to protect the signing password.' }

function Invoke-CastBuildTool([string]$Program) {
    & $Program @args
    if ($LASTEXITCODE -ne 0) { throw "$Program returned exit code $LASTEXITCODE." }
}

$Jdk = (Resolve-Path -LiteralPath $Jdk).Path
$Sdk = (Resolve-Path -LiteralPath $Sdk).Path
$tools = Join-Path $Sdk "build-tools\$BuildTools"
$android = Join-Path $Sdk 'platforms\android-36\android.jar'
$java = Join-Path $Jdk 'bin\java.exe'
$signer = Join-Path $tools 'lib\apksigner.jar'
Push-Location -LiteralPath $PSScriptRoot
try {
    $zxing = 'libs\core-3.5.3.jar'
    if ((Get-FileHash -Algorithm SHA256 -LiteralPath $zxing).Hash -ne '8D8064C1636FDAEF7189DD9055C7D59950A8940A12F2293956446EC3C109FD82') {
        throw 'ZXing core 3.5.3 does not match its expected SHA-256.'
    }
    [xml]$manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath AndroidManifest.xml
    $version = $manifest.manifest.versionName
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Expected a numeric three-part versionName.' }
    $output = "build\GameViewCast-$version.apk"
    $temp = 'build\' + [Guid]::NewGuid().ToString('N')
    foreach ($name in 'assets','classes','generated','dex') {
        New-Item -ItemType Directory -Force -Path "$temp\$name" | Out-Null
    }
    Copy-Item -LiteralPath 'libs\LICENSE-zxing.txt' -Destination "$temp\assets"
    Invoke-CastBuildTool "$tools\aapt2.exe" compile --dir res -o "$temp\res.zip"
    Invoke-CastBuildTool "$tools\aapt2.exe" link -I $android --manifest AndroidManifest.xml -A "$temp\assets" --java "$temp\generated" -o "$temp\base.apk" "$temp\res.zip"
    $sources = @(Get-ChildItem -Path 'src',"$temp\generated" -Recurse -Filter '*.java' -File | ForEach-Object { $_.FullName })
    Invoke-CastBuildTool "$Jdk\bin\javac.exe" --release 8 -encoding UTF-8 -classpath "$android;$zxing" -d "$temp\classes" @sources
    Invoke-CastBuildTool "$Jdk\bin\jar.exe" cf "$temp\viewer.jar" -C "$temp\classes" .
    Invoke-CastBuildTool $java -cp "$tools\lib\d8.jar" com.android.tools.r8.D8 --release --min-api 24 --lib $android --output "$temp\dex" "$temp\viewer.jar" $zxing
    Invoke-CastBuildTool "$Jdk\bin\jar.exe" uf "$temp\base.apk" -C "$temp\dex" classes.dex
    Invoke-CastBuildTool "$tools\zipalign.exe" -f 4 "$temp\base.apk" "$temp\aligned.apk"

    # The same Windows account on this PC can reuse this signing identity for updates.
    # Never put the local signing directory in source control or distribute its contents.
    $key = '.signing\cast.p12'
    $secret = '.signing\password.dpapi'
    New-Item -ItemType Directory -Force -Path '.signing' | Out-Null
    if (-not (Test-Path -LiteralPath $secret)) {
        if (Test-Path -LiteralPath $key) { throw 'Existing keystore has no DPAPI password. Restore the original .signing directory.' }
        $bytes = New-Object byte[] 32
        $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
        try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
        $secure = ConvertTo-SecureString -String ([Convert]::ToBase64String($bytes)) -AsPlainText -Force
        [Array]::Clear($bytes, 0, $bytes.Length)
        New-Item -ItemType File -Path $secret -Value (ConvertFrom-SecureString -SecureString $secure) | Out-Null
        $secure.Dispose()
    }
    $secure = ConvertTo-SecureString -String (Get-Content -LiteralPath $secret -Raw).Trim()
    $previous = $env:CAST_SIGNING_SECRET
    try {
        $env:CAST_SIGNING_SECRET = [Net.NetworkCredential]::new('', $secure).Password
        if (-not (Test-Path -LiteralPath $key)) {
            Invoke-CastBuildTool "$Jdk\bin\keytool.exe" -genkeypair -storetype PKCS12 -keystore $key '-storepass:env' CAST_SIGNING_SECRET -alias cast -keyalg RSA -keysize 3072 -validity 10958 -dname 'CN=Game View Cast' -noprompt
        }
        Invoke-CastBuildTool $java -jar $signer sign --ks $key --ks-key-alias cast --ks-pass env:CAST_SIGNING_SECRET --key-pass env:CAST_SIGNING_SECRET --out "$temp\signed.apk" "$temp\aligned.apk"
    } finally {
        $env:CAST_SIGNING_SECRET = $previous
        $secure.Dispose()
    }
    Invoke-CastBuildTool $java -jar $signer verify --verbose --print-certs "$temp\signed.apk"
    Invoke-CastBuildTool "$tools\zipalign.exe" -c 4 "$temp\signed.apk"
    Copy-Item -LiteralPath "$temp\signed.apk" -Destination $output -Force
    Write-Output (Join-Path $PSScriptRoot $output)
} finally {
    Pop-Location
}
