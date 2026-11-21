param([switch]$Installer)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $localSdk = Join-Path $root '.tools/dotnet/dotnet.exe'
    $dotnet = if (Test-Path -LiteralPath $localSdk) {
        $env:DOTNET_ROOT = Split-Path -Parent $localSdk
        $env:DOTNET_CLI_HOME = Join-Path $root '.tools'
        $env:NUGET_PACKAGES = Join-Path $root '.tools/nuget'
        $localSdk
    } else { 'dotnet' }

    npm.cmd ci --ignore-scripts --no-audit --no-fund
    if ($LASTEXITCODE -ne 0) { throw 'Failed to restore npm packages.' }
    npm.cmd run vendor
    if ($LASTEXITCODE -ne 0) { throw 'Failed to prepare terminal assets.' }

    [xml]$project = Get-Content -LiteralPath 'RemoteWorkbench.csproj' -Raw
    $version = $project.Project.PropertyGroup.Version
    $destination = Join-Path $root "artifacts/$version/win-x64"
    & $dotnet publish 'RemoteWorkbench.csproj' -c Release -r win-x64 --self-contained -o $destination
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }

    if ($Installer) {
        $env:DOTNET_ROLL_FORWARD = 'Major'
        $tool = Join-Path $root '.tools/wix/wix.exe'
        if (-not (Test-Path -LiteralPath $tool)) {
            & $dotnet tool install wix --tool-path (Split-Path -Parent $tool) --version 5.0.2
            if ($LASTEXITCODE -ne 0) { throw 'Failed to install WiX in the project tool directory.' }
        }

        $msi = Join-Path $root "artifacts/RemoteWorkbench-$version-x64.msi"
        & $tool build 'installer/RemoteWorkbench.wxs' -arch x64 -d "PublishDir=$destination" -d "ProductVersion=$version" -o $msi
        if ($LASTEXITCODE -ne 0) { throw 'MSI build failed.' }
    }
} finally {
    Pop-Location
}

