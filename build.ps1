param(
    [string]$GameDir = "",
    [string]$Version = "0.27.0"
)

$ErrorActionPreference = "Stop"
$appId = "5029600"
$root = $PSScriptRoot

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host "The .NET SDK is required: https://dotnet.microsoft.com/download" -ForegroundColor Red
    exit 1
}

if (-not $GameDir) {
    $steamRoots = @()
    try { $steamRoots += (Get-ItemProperty "HKCU:\Software\Valve\Steam").SteamPath } catch {}
    $steamRoots += "C:\Program Files (x86)\Steam"
    $libraries = @()
    foreach ($steamRoot in $steamRoots) {
        if (-not $steamRoot) { continue }
        $libraries += $steamRoot
        $vdf = Join-Path $steamRoot "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s*"([^"]+)"')) {
                $libraries += $m.Groups[1].Value.Replace("\\", "\")
            }
        }
    }
    foreach ($library in ($libraries | Select-Object -Unique)) {
        $manifest = Join-Path $library "steamapps\appmanifest_$appId.acf"
        if (-not (Test-Path $manifest)) { continue }
        $m = [regex]::Match((Get-Content $manifest -Raw), '"installdir"\s*"([^"]+)"')
        if (-not $m.Success) { continue }
        $candidate = Join-Path $library ("steamapps\common\" + $m.Groups[1].Value)
        if (Test-Path $candidate) { $GameDir = $candidate; break }
    }
}
if (-not $GameDir -or -not (Test-Path $GameDir)) {
    Write-Host "Game not found. Pass -GameDir with the game folder." -ForegroundColor Red
    exit 1
}
Write-Host "Game: $GameDir"

$assemblies = Join-Path $GameDir "MelonLoader\Il2CppAssemblies"
$spine = Get-ChildItem $assemblies -Filter "*spine-csharp.dll" | Select-Object -First 1
$spineUnity = Get-ChildItem $assemblies -Filter "*spine-unity.dll" | Select-Object -First 1
if (-not $spine -or -not $spineUnity) {
    Write-Host "Spine assemblies not found in $assemblies. Run the installer once first." -ForegroundColor Red
    exit 1
}

$modProject = Join-Path $root "src\WoofiaNudeOverride\WoofiaNudeOverride.csproj"
dotnet build $modProject -c Release "-p:GameDir=$GameDir" "-p:SpineDll=$($spine.FullName)" "-p:SpineUnityDll=$($spineUnity.FullName)"
if ($LASTEXITCODE -ne 0) { throw "Mod build failed." }

$payload = Join-Path $root "installer\WoofiaNudeOverride.Installer\payload"
New-Item -ItemType Directory -Force $payload | Out-Null
$modDll = Join-Path $root "src\WoofiaNudeOverride\bin\Release\net6.0\WoofiaNudeOverride.dll"
Copy-Item $modDll $payload -Force

$runtimeDll = Join-Path $GameDir "MelonLoader\net6\Il2CppInterop.Runtime.dll"
if (Test-Path "$runtimeDll.original") {
    Copy-Item $runtimeDll $payload -Force
    Write-Host "Bundling the patched Il2CppInterop.Runtime.dll from the game folder."
} else {
    Write-Host "No patched Il2CppInterop.Runtime.dll found in the game folder; the installer will build it on the target machine." -ForegroundColor Yellow
}

$dist = Join-Path $root "dist"
$releaseDir = Join-Path $dist "WoofiaNudeOverride-$Version"
if (Test-Path $releaseDir) { Remove-Item $releaseDir -Recurse -Force }
New-Item -ItemType Directory -Force $releaseDir | Out-Null

$installerProject = Join-Path $root "installer\WoofiaNudeOverride.Installer\WoofiaNudeOverride.Installer.csproj"
dotnet publish $installerProject -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $releaseDir
if ($LASTEXITCODE -ne 0) { throw "Installer publish failed." }

Copy-Item $modDll $releaseDir -Force
Copy-Item (Join-Path $root "README.md") $releaseDir -Force
Copy-Item (Join-Path $root "LICENSE") $releaseDir -Force

$zip = Join-Path $dist "WoofiaNudeOverride-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $releaseDir "*") -DestinationPath $zip
Write-Host "Release: $zip" -ForegroundColor Green
