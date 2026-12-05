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
dotnet publish $app -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -p:DebugType=none -o release/package
if ($LASTEXITCODE -ne 0) { throw 'Application publish failed' }

foreach ($folder in @('release/package', $verificationDir)) {
    $bad = @(Get-ChildItem -LiteralPath $folder -Recurse -File | Where-Object { $_.Extension -in '.pdb','.ini','.log','.key','.pem' })
    if ($bad.Count) { throw "Unexpected files in $folder" }
}
Copy-Item -LiteralPath README.md,NOTICE.md -Destination release/package
Compress-Archive -Path 'release/package/*' -DestinationPath release/ci/tray-manager-win-x64.zip -CompressionLevel Optimal
$verifyFiles = Get-ChildItem -LiteralPath $verificationDir -File | Where-Object { $_.Name -like 'SysFloat.Verification.*' }
Compress-Archive -LiteralPath $verifyFiles.FullName -DestinationPath release/ci/desktop-verification.zip -CompressionLevel Optimal
@{ commit = $env:GITHUB_SHA; runId = $env:GITHUB_RUN_ID; sdk = (dotnet --version); runtime = 'win-x64' } |
    ConvertTo-Json | Set-Content -Encoding utf8 -LiteralPath release/ci/build.json
Get-ChildItem -LiteralPath release/ci -Filter '*.zip' | ForEach-Object {
    "$( (Get-FileHash -LiteralPath $_.FullName).Hash.ToLowerInvariant() )  $($_.Name)"
} | Set-Content -Encoding ascii -LiteralPath release/ci/SHA256SUMS.txt
