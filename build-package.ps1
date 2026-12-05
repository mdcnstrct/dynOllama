<#
.SYNOPSIS
  Builds dynOllama and dynOllama.Revit and assembles the Dynamo package folders in dist.

.DESCRIPTION
  dist/Dynamo3/dynOllama and dist/Dynamo3/dynOllama.Revit
      net8.0, Dynamo 3.x (Revit 2025 and 2026), version X.Y.0
  dist/Dynamo4/dynOllama and dist/Dynamo4/dynOllama.Revit
      net10.0, Dynamo 4.x (Revit 2027, Dynamo Sandbox 4.x), version X.Y.1

  Each package also gets <library>.customization.dll with the node icons (src/<library>.Customization).

  X.Y comes from <Version> in src/dynOllama/dynOllama.csproj. Every upload to the Dynamo Package Manager needs
  a higher version, so raise X.Y before each release.

  The Revit package is built against the oldest Revit of each Dynamo generation (2025 and 2027): a build for an
  older Revit API also loads in the newer Revit of the same generation, not the other way round.

  For a local test add dist/Dynamo3 or dist/Dynamo4 in Dynamo:
  Preferences > Package Manager > Node and Package Paths, then restart Dynamo.

.EXAMPLE
  .\build-package.ps1
.EXAMPLE
  .\build-package.ps1 -Only Dynamo3      # only the .NET 8 build
.EXAMPLE
  .\build-package.ps1 -SkipRevit         # only the core package
#>
param(
    [ValidateSet("", "Dynamo3", "Dynamo4")]
    [string]$Only = "",
    [switch]$SkipRevit
)

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$coreProject = Join-Path $root "src/dynOllama/dynOllama.csproj"
$revitProject = Join-Path $root "src/dynOllama.Revit/dynOllama.Revit.csproj"

# X.Y of the release from the core project; the third number tells the two builds apart
[xml]$csproj = Get-Content $coreProject -Raw
$declared = @($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ })[0]
if (-not $declared) { throw "No <Version> in $coreProject" }
$release = [version]$declared

$builds = @(
    @{ Folder = "Dynamo3"; Tfm = "net8.0";  Engine = "3.0.3"; Revit = "2025"; Patch = 0 },
    @{ Folder = "Dynamo4"; Tfm = "net10.0"; Engine = "4.0.1"; Revit = "2027"; Patch = 1 }
) | Where-Object { -not $Only -or $_.Folder -eq $Only }

function Build-Project([string]$project, [string[]]$arguments) {
    & dotnet build $project -c Release @arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "Build failed: $project $arguments" }
}

function New-Package {
    param([string]$target, [string]$binFolder, [string]$assembly, [string]$template, [string]$engine, $dependency,
          [string]$customization)

    # Only our own DLL may come out of the build: Dynamo, Revit and System.Drawing are provided by the host
    $foreign = @(Get-ChildItem $binFolder -Filter *.dll | Where-Object { $_.Name -ne "$assembly.dll" })
    if ($foreign.Count -gt 0) { throw "Unexpected DLLs next to $assembly.dll, check ExcludeAssets: $($foreign.Name -join ', ')" }

    if (Test-Path $target) { Remove-Item $target -Recurse -Force }
    foreach ($sub in "bin", "dyf", "extra") { New-Item -ItemType Directory -Force -Path (Join-Path $target $sub) | Out-Null }
    $dll = Join-Path $binFolder "$assembly.dll"
    Copy-Item $dll, (Join-Path $binFolder "$assembly.xml") -Destination (Join-Path $target "bin")
    # node icons: Dynamo reads them from <assembly>.customization.dll next to the node library; the library tree
    # from <assembly>_DynamoCustomization.xml and renamed nodes of older graphs from <assembly>.Migrations.xml
    Copy-Item $customization -Destination (Join-Path $target "bin")
    foreach ($file in "$($assembly)_DynamoCustomization.xml", "$assembly.Migrations.xml") {
        $path = Join-Path $root "src/$assembly.Customization/$file"
        if (Test-Path $path) { Copy-Item $path -Destination (Join-Path $target "bin") }
    }

    # sample graphs and other files for the extra folder: samples/<package name>/*
    $samples = Join-Path $root "samples/$assembly"
    if (Test-Path $samples) { Copy-Item (Join-Path $samples "*") -Destination (Join-Path $target "extra") -Recurse }

    $name = [System.Reflection.AssemblyName]::GetAssemblyName($dll)
    $meta = Get-Content $template -Raw | ConvertFrom-Json
    $meta.version = "{0}.{1}.{2}" -f $name.Version.Major, $name.Version.Minor, $name.Version.Build
    $meta.engine_version = $engine
    $meta.node_libraries = @($name.FullName)   # without it Dynamo loads the DLL but shows no nodes
    if ($dependency) { $meta.dependencies = @($dependency) }
    $meta | ConvertTo-Json -Depth 5 | Set-Content (Join-Path $target "pkg.json") -Encoding UTF8
    Write-Host "Ready: $target (version $($meta.version), $($name.FullName))"
}

# the icon libraries have no code: one netstandard2.0 build serves both Dynamo generations
$icons = @{}
foreach ($library in @("dynOllama") + @(if (-not $SkipRevit) { "dynOllama.Revit" })) {
    Build-Project (Join-Path $root "src/$library.Customization/$library.Customization.csproj") @("-p:Version=$($release.Major).$($release.Minor).0")
    $icons[$library] = Join-Path $root "src/$library.Customization/bin/Release/netstandard2.0/$library.customization.dll"
}

foreach ($b in $builds) {
    $version = "{0}.{1}.{2}" -f $release.Major, $release.Minor, $b.Patch
    $dist = Join-Path $root "dist/$($b.Folder)"

    Build-Project $coreProject @("-f", $b.Tfm, "-p:Version=$version")
    New-Package -target (Join-Path $dist "dynOllama") -binFolder (Join-Path $root "src/dynOllama/bin/Release/$($b.Tfm)") `
        -assembly "dynOllama" -template (Join-Path $root "package/pkg.dynOllama.json") -engine $b.Engine -dependency $null `
        -customization $icons["dynOllama"]

    if (-not $SkipRevit) {
        Build-Project $revitProject @("-p:RevitVersion=$($b.Revit)", "-p:Version=$version")
        # the Revit package needs the core package of the same build
        $dependency = [pscustomobject]@{ name = "dynOllama"; version = $version }
        New-Package -target (Join-Path $dist "dynOllama.Revit") -binFolder (Join-Path $root "src/dynOllama.Revit/bin/Release/Revit$($b.Revit)") `
            -assembly "dynOllama.Revit" -template (Join-Path $root "package/pkg.dynOllama.Revit.json") -engine $b.Engine -dependency $dependency `
            -customization $icons["dynOllama.Revit"]
    }
}
