[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot 'artifacts'),
    [string]$Dotnet = 'dotnet',
    [string]$PackageSource
)

$ErrorActionPreference = 'Stop'
$target = [IO.Path]::GetFullPath($OutputDirectory)
$null = New-Item -ItemType Directory -Path $target -Force
$work = Join-Path $target ('.astrspire-build-' + [Guid]::NewGuid().ToString('N'))
$null = New-Item -ItemType Directory -Path $work
$app = Join-Path $PSScriptRoot 'App/Astrspire.Serial.csproj'
$publish = Join-Path $work 'Astrspire Serial'
$archive = Join-Path $target 'Astrspire-Serial-win-x64.zip'
$stagedArchive = Join-Path $work 'Astrspire-Serial-win-x64.zip'

try {
    $arguments = @('publish', $app, '-c', 'Release', '-r', 'win-x64', '--self-contained',
        'true', '--output', $publish, '-p:DebugType=None', '-p:DebugSymbols=false')
    if ($PackageSource) { $arguments += @('--source', $PackageSource, '-p:NuGetAudit=false') }
    & $Dotnet @arguments
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }
    foreach ($file in @('Astrspire Serial.exe', 'PresentationFramework.dll', 'coreclr.dll', 'hostfxr.dll')) {
        if (-not (Test-Path -LiteralPath (Join-Path $publish $file) -PathType Leaf)) {
            throw "Required file missing: $file"
        }
    }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $publish
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'VALIDATION.md') -Destination $publish
    $runtimeConfig = Get-Content -Raw -LiteralPath (Join-Path $publish 'Astrspire Serial.runtimeconfig.json') | ConvertFrom-Json
    $projectAssets = Get-Content -Raw -LiteralPath (Join-Path $PSScriptRoot 'App/obj/project.assets.json') | ConvertFrom-Json -AsHashtable
    foreach ($framework in $runtimeConfig.runtimeOptions.includedFrameworks) {
        $package = $framework.name.ToLowerInvariant() + '.runtime.win-x64'
        foreach ($folder in $projectAssets.packageFolders.Keys) {
            $candidate = Join-Path $folder "$package/$($framework.version)"
            if (-not (Test-Path -LiteralPath $candidate -PathType Container)) { continue }
            $licenseFiles = Get-ChildItem -LiteralPath $candidate -File | Where-Object { $_.Name -match '^(LICENSE|THIRD-PARTY-NOTICES)(\.TXT)?$' }
            if ($licenseFiles) {
                $licenses = Join-Path $publish "Licenses/$($framework.name)"
                $null = New-Item -ItemType Directory -Path $licenses -Force
                Copy-Item -LiteralPath $licenseFiles.FullName -Destination $licenses
            }
            break
        }
    }
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $stagedArchive,
        [IO.Compression.CompressionLevel]::Optimal, $true)
    [IO.File]::Move($stagedArchive, $archive, $true)
    $hash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    "$hash  $([IO.Path]::GetFileName($archive))" | Set-Content -LiteralPath "$archive.sha256" -Encoding ascii
    Get-Item -LiteralPath $archive, "$archive.sha256"
}
finally {
    $resolved = [IO.Path]::GetFullPath($work)
    $prefix = $target.TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) +
        [IO.Path]::DirectorySeparatorChar
    if ($resolved.StartsWith($prefix + '.astrspire-build-', [StringComparison]::OrdinalIgnoreCase) -and
        [IO.Directory]::Exists($resolved)) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
