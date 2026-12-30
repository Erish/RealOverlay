# RealOverlay build script (Windows)
# Fetches the OpenVR SDK bindings/DLL from ValveSoftware/openvr, then publishes
# a self-contained win-x64 build into .\publish
$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

$sdkDir = Join-Path $PSScriptRoot "third_party\openvr"
New-Item -ItemType Directory -Force $sdkDir | Out-Null

$files = @{
    "openvr_api.cs"  = "https://raw.githubusercontent.com/ValveSoftware/openvr/master/headers/openvr_api.cs"
    "openvr_api.dll" = "https://raw.githubusercontent.com/ValveSoftware/openvr/master/bin/win64/openvr_api.dll"
    "LICENSE.txt"    = "https://raw.githubusercontent.com/ValveSoftware/openvr/master/LICENSE"
}
foreach ($name in $files.Keys) {
    $dest = Join-Path $sdkDir $name
    if (-not (Test-Path $dest)) {
        Write-Host "Downloading $name ..."
        Invoke-WebRequest -Uri $files[$name] -OutFile $dest
    }
}

# A running instance locks publish\RealOverlay.exe; stop it before publishing.
$running = Get-Process RealOverlay -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Stopping running RealOverlay ..."
    $running | Stop-Process -Force
    $running | Wait-Process -Timeout 10 -ErrorAction SilentlyContinue
    Start-Sleep -Milliseconds 500
}

# Stale obj from the WinForms era duplicates MainWindow.resources (MSB3577).
foreach ($dir in @("obj", "bin")) {
    $path = Join-Path $PSScriptRoot $dir
    if (Test-Path $path) { Remove-Item $path -Recurse -Force }
}

dotnet publish RealOverlay.csproj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -o publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

# Native OpenVR DLL must sit next to the exe (single-file publish does not embed it reliably).
Copy-Item (Join-Path $sdkDir "openvr_api.dll") publish -Force
Copy-Item (Join-Path $sdkDir "LICENSE.txt") (Join-Path publish "OpenVR-LICENSE.txt") -Force

Write-Host ""
Write-Host "Done: publish\RealOverlay.exe"
