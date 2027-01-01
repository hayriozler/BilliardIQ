param(
    [string]$Summary = "",
    [switch]$NoRelease
)

$ErrorActionPreference = "Stop"

$repo = "Zeymera/BilliardIQ"
$repoUrl = "https://github.com/$repo.git"

$projectRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
$clientProject = Join-Path $projectRoot "Scoreboard.Client.csproj"
$publishDir = Join-Path $projectRoot "publish-pi"
$zipName = "billiardiq-client-linux-arm64.zip"
$zipPath = Join-Path $projectRoot $zipName

[xml]$projectXml = Get-Content -LiteralPath $clientProject -Raw
$version = ($projectXml.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if ([string]::IsNullOrWhiteSpace($version)) {
    throw "No <Version> found in $clientProject."
}
$version = $version.Trim()
$tag = "v$version"
$title = if ([string]::IsNullOrWhiteSpace($Summary)) { "Scoreboard Client $version" } else { "Scoreboard Client ${version}: $Summary" }

$parsed = [version]$version
$expectedFileVersion = "{0}.{1}.{2}.{3}" -f $parsed.Major, $parsed.Minor, [Math]::Max($parsed.Build, 0), [Math]::Max($parsed.Revision, 0)

Write-Host "Project: $clientProject"
Write-Host "Version: $version (tag $tag, expected file version $expectedFileVersion)"

if (-not $NoRelease) {
    gh release view $tag --repo $repo *> $null
    if ($LASTEXITCODE -eq 0) {
        throw "Release $tag already exists in $repo. Bump <Version> in Scoreboard.Client.csproj or delete the release deliberately; nothing was changed."
    }
    $remoteTag = git ls-remote --tags $repoUrl "refs/tags/$tag"
    if (-not [string]::IsNullOrWhiteSpace($remoteTag)) {
        throw "Tag $tag already exists in $repo. Nothing was changed."
    }
}

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
if (Test-Path $publishDir) {
    Remove-Item $publishDir -Recurse -Force
}
dotnet publish $clientProject -c Release -r linux-arm64 --self-contained false -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed."
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$archive = [System.IO.Compression.ZipFile]::Open(
    $zipPath,
    [System.IO.Compression.ZipArchiveMode]::Create
)

try {
    Get-ChildItem -LiteralPath $publishDir -Recurse -File | ForEach-Object {
        $relativePath = $_.FullName.Substring($publishDir.Length).TrimStart('\', '/')
        $entryName = $relativePath.Replace('\', '/')

        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive,
            $_.FullName,
            $entryName
        ) | Out-Null
    }
}
finally {
    $archive.Dispose()
}

$checkDir = Join-Path ([System.IO.Path]::GetTempPath()) ("billiardiq-zipcheck-" + [guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $checkDir | Out-Null
try {
    $zip = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $entry = $zip.GetEntry("Scoreboard.Client.dll")
        if ($null -eq $entry) {
            throw "Scoreboard.Client.dll not found in $zipName."
        }
        $dllPath = Join-Path $checkDir "Scoreboard.Client.dll"
        [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $dllPath)
    }
    finally {
        $zip.Dispose()
    }
    $actualFileVersion = (Get-Item -LiteralPath $dllPath).VersionInfo.FileVersion
}
finally {
    Remove-Item $checkDir -Recurse -Force -ErrorAction SilentlyContinue
}

if ($actualFileVersion -ne $expectedFileVersion) {
    throw "Version mismatch: $zipName contains Scoreboard.Client.dll $actualFileVersion but the csproj says $expectedFileVersion."
}

$hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash
Write-Host "Deployment package created successfully: $zipPath"
Write-Host "File version in zip: $actualFileVersion"
Write-Host "SHA256: $hash"

if ($NoRelease) {
    Write-Host "NoRelease set, skipping GitHub release."
    return
}

$target = git -C $projectRoot rev-parse --abbrev-ref HEAD
Write-Host "Creating GitHub release $tag ($title) targeting $target"
gh release create $tag $zipPath --repo $repo --target $target --latest --title $title --generate-notes

if ($LASTEXITCODE -ne 0) {
    throw "gh release create failed."
}
