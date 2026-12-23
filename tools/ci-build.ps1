$ErrorActionPreference = 'Stop'
Set-Location (Split-Path -Parent $PSScriptRoot)
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
'{"sdk":{"version":"5.0.408","rollForward":"disable"}}' | Set-Content -LiteralPath global.json -Encoding ascii
$verification = 'src/verification/SysFloat.Verification.csproj'
$app = 'src/SysFloat/SysFloat.csproj'
dotnet build $verification -c Release -r win-x64 -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'Verification compilation failed' }
$verificationDir = 'src/verification/bin/Release/net5.0-windows/win-x64'
$null = New-Item -ItemType Directory -Force -Path release/ci
$launch = @{
    FilePath = Join-Path $verificationDir 'SysFloat.Verification.exe'
    ArgumentList = '--ci'
    WorkingDirectory = (Get-Location).Path
    WindowStyle = 'Hidden'
    PassThru = $true
    RedirectStandardOutput = 'release/verification.log'
    RedirectStandardError = 'release/verification-errors.log'
}
$verifier = Start-Process @launch
if (!$verifier.WaitForExit(120000)) {
    $verifier.Kill()
    throw 'Portable verification timed out'
}
Get-Content -LiteralPath release/verification.log
if ($verifier.ExitCode -ne 0) {
    Get-Content -LiteralPath release/verification-errors.log
    throw 'Portable verification failed'
}
dotnet publish $app -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=none -o release/package
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed' }

$exe = Get-Item -LiteralPath 'release/package/tray-manager.exe'
$extra = Get-ChildItem -LiteralPath 'release/package' -Force | Where-Object Name -NotIn 'tray-manager.exe','README.md','NOTICE.md'
if ($extra) { throw "Unexpected files in single-file output: $($extra.Name -join ', ')" }

# Take the second-instance path so the smoke test cannot load settings or touch real windows.
$instance = [Threading.Mutex]::new($false, 'Local\tray-manager.v1')
try {
    $start = [Diagnostics.ProcessStartInfo]::new($exe.FullName)
    $start.UseShellExecute = $false
    $start.WorkingDirectory = $exe.DirectoryName
    $extract = Join-Path $PWD ('release/bundle-' + [guid]::NewGuid().ToString('N'))
    $start.Environment['DOTNET_BUNDLE_EXTRACT_BASE_DIR'] = $extract
    $start.Environment['DOTNET_ROOT'] = Join-Path $extract 'empty-runtime'
    $start.Environment['DOTNET_MULTILEVEL_LOOKUP'] = '0'
    $start.Environment['DOTNET_DISABLE_GUI_ERRORS'] = '1'
    $probe = [Diagnostics.Process]::Start($start)
    if (!$probe.WaitForExit(30000) -or $probe.ExitCode -ne 0) { throw 'Single-file launch failed' }
    if (!(Get-ChildItem -LiteralPath $extract -Recurse -File -Filter 'coreclr.dll')) {
        throw 'The executable did not extract its own .NET runtime'
    }
} finally {
    $instance.Dispose()
}

foreach ($folder in @('release/package', $verificationDir)) {
    $bad = @(Get-ChildItem -LiteralPath $folder -Recurse -File | Where-Object { $_.Extension -in '.pdb','.ini','.log','.key','.pem' })
    if ($bad.Count) { throw "Unexpected files in $folder" }
}
Copy-Item -LiteralPath README.md,NOTICE.md -Destination release/package
Compress-Archive -Path 'release/package/*' -DestinationPath release/ci/tray-manager-win-x64.zip -CompressionLevel Optimal
$verifyFiles = Get-ChildItem -LiteralPath $verificationDir | Where-Object Name -NotIn 'evidence','tray-manager.exe'
Compress-Archive -LiteralPath $verifyFiles.FullName -DestinationPath release/ci/desktop-verification.zip -CompressionLevel Optimal -Force
@{ commit = $env:GITHUB_SHA; runId = $env:GITHUB_RUN_ID; sdk = (dotnet --version); runtime = 'win-x64' } |
    ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath release/ci/build.json
Get-ChildItem -LiteralPath release/ci -Filter '*.zip' | ForEach-Object {
    "$( (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() )  $($_.Name)"
} | Set-Content -Encoding ascii -LiteralPath release/ci/SHA256SUMS.txt
