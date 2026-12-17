param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$Root = Split-Path -Parent $PSScriptRoot
$AppStage = Join-Path $Root "installer-staging\app"
$SrcStage = Join-Path $Root "installer-staging\source"
$DistDir = Join-Path $Root "dist"

Write-Host "==> Cleaning staging directories..."
if (Test-Path (Join-Path $Root "installer-staging")) {
    Remove-Item (Join-Path $Root "installer-staging") -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $AppStage, $SrcStage, $DistDir | Out-Null

Write-Host "==> Publishing self-contained win-x64 LiveCamHost ($Configuration)..."
dotnet publish (Join-Path $Root "windows-app\LiveCamHost.csproj") `
    -c $Configuration `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:IncludeNativeLibrariesForSelfExtract=false `
    -o $AppStage

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

foreach ($required in @("LiveCamHost.exe", "ei_garbage_model.dll", "libwinpthread-1.dll", "wwwroot\assets\empty_container_baseline.jpg", "shared-rl\seed-policy.json", "shared-rl\episodes\seed-yogesh.jsonl")) {
    $full = Join-Path $AppStage $required
    if (-not (Test-Path $full)) {
        throw "Missing required packaged file in staging: $full"
    }
}

Write-Host "==> Copying editable source & Edge Impulse model archives for optional install task..."
Copy-Item (Join-Path $Root "LiveCamHost.slnx") $SrcStage
Copy-Item (Join-Path $Root "README.md") $SrcStage
Copy-Item (Join-Path $Root ".gitignore") $SrcStage
Get-ChildItem $Root -Filter "ei-garbage_model-*.zip" | ForEach-Object { Copy-Item $_.FullName $SrcStage }
foreach ($dirName in @("native-model", "shared-rl", "esp32-s3-firmware", "drivers", "installer")) {
    Copy-Item (Join-Path $Root $dirName) (Join-Path $SrcStage $dirName) -Recurse -Force
}
robocopy (Join-Path $Root "windows-app") (Join-Path $SrcStage "windows-app") /E /XD bin obj .vs | Out-Null
robocopy (Join-Path $Root "tests") (Join-Path $SrcStage "tests") /E /XD bin obj .vs TestResults | Out-Null
if ($LASTEXITCODE -ge 8) { throw "robocopy failed with exit code $LASTEXITCODE" }

$isccCandidates = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    throw "ISCC.exe (Inno Setup 6) not found. Install JRSoftware.InnoSetup first."
}

Write-Host "==> Compiling installer using $iscc..."
& $iscc (Join-Path $Root "installer\SmartWasteSetup.iss")
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe failed with exit code $LASTEXITCODE"
}

$exeOut = Join-Path $DistDir "SmartWasteSetup.exe"
$info = Get-Item $exeOut
Write-Host ("==> SUCCESS: {0} ({1:N2} MB)" -f $info.FullName, ($info.Length / 1MB))
