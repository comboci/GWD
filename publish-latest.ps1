param(
    [string]$DestinationRoot,
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$LocalUnverified
)

$ErrorActionPreference = 'Stop'
$originalRoot = $PSScriptRoot
$sourceRoot = $originalRoot
$commit = $null
$sourceProvenance = 'LOCAL_UNVERIFIED'
$snapshot = $null
$staging = $null
if ($Configuration -ne 'Release' -and -not $LocalUnverified) {
    throw 'Debug output requires -LocalUnverified and cannot replace official release outputs.'
}
if (-not $LocalUnverified) {
    # Consume the native output fully; Select-Object -First can stop the pipeline
    # before PowerShell records the process exit code.
    $headOutput = @(& git -C $originalRoot rev-parse --verify HEAD 2>$null)
    $headExit = $LASTEXITCODE
    $candidate = if ($headOutput.Count -eq 1) { [string]$headOutput[0] } else { '' }
    if ($headExit -ne 0 -or $candidate -notmatch '^[a-fA-F0-9]{40,64}$') {
        throw 'Official packaging needs a Git checkout. Use -LocalUnverified for a source ZIP.'
    }
    $commit = $candidate.Trim()
    $sourceProvenance = 'PINNED_GIT_ARCHIVE'
}

if (-not $DestinationRoot) {
    $resolver = Join-Path $sourceRoot 'resolve-release-root.ps1'
    $resolved = & $resolver -Create | ConvertFrom-Json
    $DestinationRoot = [string]$resolved.Path
    Write-Host "Release output resolved from: $($resolved.Source)"
} else {
    $DestinationRoot = [IO.Path]::GetFullPath($DestinationRoot)
    New-Item -ItemType Directory -Path $DestinationRoot -Force | Out-Null
}

if ($LocalUnverified) {
    $DestinationRoot = Join-Path $DestinationRoot ("local-preview\" + [Guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $DestinationRoot -Force | Out-Null
}

try {
    if ($commit) {
        # The source compiled below is the selected Git tree, not the current
        # working directory at the end of packaging. No fetch/pull is performed.
        $snapshot = Join-Path ([IO.Path]::GetTempPath()) ('gwd-release-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $snapshot -ErrorAction Stop | Out-Null
        $archive = Join-Path $snapshot 'source.zip'
        & git -C $originalRoot archive --format=zip "--output=$archive" $commit
        if ($LASTEXITCODE -ne 0) { throw "Git archive failed for $commit." }
        $sourceRoot = Join-Path $snapshot 'source'
        Expand-Archive -LiteralPath $archive -DestinationPath $sourceRoot
    }
    [xml]$versionProps = Get-Content -LiteralPath (Join-Path $sourceRoot 'Directory.Build.props')
    $version = [string]$versionProps.Project.PropertyGroup.DeploymentManagerVersion
    if ($version -notmatch '^\d+\.\d+\.\d+$') { throw 'Invalid version in the selected source.' }
    $major = ($version -split '\.')[0]
    $project = Join-Path $sourceRoot 'src\DeploymentManager\DeploymentManager.csproj'
    $cliProject = Join-Path $sourceRoot 'src\DeploymentManager.Cli\DeploymentManager.Cli.csproj'
    $releasesRoot = Join-Path $DestinationRoot 'releases'
    New-Item -ItemType Directory -Path $releasesRoot -Force -ErrorAction Stop | Out-Null
    $releaseRoot = Join-Path $releasesRoot $version
    $latest = Join-Path $DestinationRoot 'latest'
    $staging = Join-Path $DestinationRoot ('.staging-v' + $major + '-' + [Guid]::NewGuid().ToString('N'))

    New-Item -ItemType Directory -Path $staging -Force | Out-Null
    Push-Location -LiteralPath $sourceRoot
    try {
        & dotnet restore $project -r win-x64 -p:NuGetAudit=false
        if ($LASTEXITCODE -ne 0) { throw "dotnet restore failed with exit code $LASTEXITCODE." }
        & dotnet publish $project -c $Configuration -r win-x64 --no-restore --self-contained false -p:NuGetAudit=false -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o $staging
        if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE." }
        $cliStage = Join-Path $staging 'cli'
        & dotnet publish $cliProject -c $Configuration -r win-x64 --self-contained false -p:NuGetAudit=false -o $cliStage
        if ($LASTEXITCODE -ne 0) { throw "CLI publish failed with exit code $LASTEXITCODE." }
        foreach ($cliFile in @('DeploymentManager.exe', 'DeploymentManager.dll', 'DeploymentManager.runtimeconfig.json')) {
            if (!(Test-Path -LiteralPath (Join-Path $cliStage $cliFile) -PathType Leaf)) {
                throw "CLI publication is incomplete: $cliFile"
            }
        }
    } finally { Pop-Location }

    foreach ($name in @('README-CLI.md', 'invoke-deployment-manager.ps1', "CHANGELOG-V$major.md", "TEST-REPORT-V$major.md")) {
        $source = if ($name -like 'CHANGELOG-*' -or $name -like 'TEST-REPORT-*') { Join-Path (Join-Path $sourceRoot 'Report') $name } else { Join-Path $sourceRoot $name }
        if (Test-Path $source) { Copy-Item -LiteralPath $source -Destination $staging -Force }
    }

    $exe = Join-Path $staging 'GenericWeb.DeploymentManager.exe'
    $exeSha256 = (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash
    [ordered]@{ version=$version; buildDateUtc=[DateTimeOffset]::UtcNow.ToString('O'); commit=$commit;
        sourceProvenance=$sourceProvenance; executableSha256=$exeSha256;
        cliAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $staging 'cli\DeploymentManager.dll') -Algorithm SHA256).Hash;
        cliRelativePath='cli\DeploymentManager.exe'; configuration=$Configuration } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $staging 'deployment-manager.version.json') -Encoding utf8

    # A same-version republish must not merge obsolete files into an existing release.
    # Build the replacement beside the destination and retain the old directory until
    # the new directory has been installed successfully.
    $nextRelease = Join-Path $DestinationRoot ('.release-next-' + [Guid]::NewGuid().ToString('N'))
    $previousRelease = Join-Path $DestinationRoot ('.release-previous-' + [Guid]::NewGuid().ToString('N'))
    $previousReleaseMoved = $false
    try {
        New-Item -ItemType Directory -Path $nextRelease -Force | Out-Null
        Get-ChildItem -LiteralPath $staging | Copy-Item -Destination $nextRelease -Recurse -Force -ErrorAction Stop
        if (-not (Test-Path -LiteralPath (Join-Path $nextRelease 'GenericWeb.DeploymentManager.exe') -PathType Leaf)) {
            throw 'Versioned release replacement is missing the GUI executable.'
        }
        if (!(Test-Path -LiteralPath (Join-Path $nextRelease 'cli\DeploymentManager.exe') -PathType Leaf)) {
            throw 'Versioned release replacement is missing the CLI executable.'
        }
        if (Test-Path -LiteralPath $releaseRoot) {
            Move-Item -LiteralPath $releaseRoot -Destination $previousRelease -ErrorAction Stop
            $previousReleaseMoved = $true
        }
        try {
            Move-Item -LiteralPath $nextRelease -Destination $releaseRoot -ErrorAction Stop
        } catch {
            if ($previousReleaseMoved) {
                Move-Item -LiteralPath $previousRelease -Destination $releaseRoot -ErrorAction Stop
                $previousReleaseMoved = $false
            }
            throw
        }
    } finally {
        if (Test-Path -LiteralPath $nextRelease) { Remove-Item -LiteralPath $nextRelease -Recurse -Force }
    }
    if ($previousReleaseMoved) {
        try { Remove-Item -LiteralPath $previousRelease -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Previous versioned release retained at '$previousRelease': $($_.Exception.Message)" }
    }
    # Never merge releases into latest: removed DLLs/config files from older builds
    # must not survive into the next release.
    $nextLatest = Join-Path $DestinationRoot ('.latest-next-' + [Guid]::NewGuid().ToString('N'))
    $previousLatest = Join-Path $DestinationRoot ('.latest-previous-' + [Guid]::NewGuid().ToString('N'))
    $previousMoved = $false
    try {
        New-Item -ItemType Directory -Path $nextLatest -Force | Out-Null
        Get-ChildItem -LiteralPath $releaseRoot | Copy-Item -Destination $nextLatest -Recurse -Force
        $candidateGui = Join-Path $nextLatest 'GenericWeb.DeploymentManager.exe'
        if (-not (Test-Path -LiteralPath $candidateGui -PathType Leaf)) {
            throw "Published GUI executable was not found at '$candidateGui'. Previous latest was preserved."
        }
        if (!(Test-Path -LiteralPath (Join-Path $nextLatest 'cli\DeploymentManager.exe') -PathType Leaf)) {
            throw 'Latest replacement is missing the CLI executable. Previous latest was preserved.'
        }
        if (Test-Path -LiteralPath $latest) {
            Move-Item -LiteralPath $latest -Destination $previousLatest -ErrorAction Stop
            $previousMoved = $true
        }
        try {
            Move-Item -LiteralPath $nextLatest -Destination $latest -ErrorAction Stop
        } catch {
            if ($previousMoved) {
                Move-Item -LiteralPath $previousLatest -Destination $latest -ErrorAction Stop
                $previousMoved = $false
            }
            throw
        }
    } finally {
        if (Test-Path -LiteralPath $nextLatest) { Remove-Item -LiteralPath $nextLatest -Recurse -Force }
    }
    # Keep the previous latest if its cleanup fails; it is never merged into the new release.
    if ($previousMoved) {
        try { Remove-Item -LiteralPath $previousLatest -Recurse -Force -ErrorAction Stop }
        catch { Write-Warning "Previous latest retained at '$previousLatest': $($_.Exception.Message)" }
    }

    # Preserve both root entry points before replacing either; restore on partial failure.
    $gui = Join-Path $latest 'GenericWeb.DeploymentManager.exe'
    $rootStage = Join-Path $DestinationRoot ('.root-exe-stage-' + [Guid]::NewGuid().ToString('N'))
    $rootNames = @("DeploymentManager-V$major.exe", 'DeploymentManager.exe')
    $rootExisted = @{}
    $rootTouched = @()
    $rollbackIncomplete = $false
    try {
        New-Item -ItemType Directory -Path $rootStage -ErrorAction Stop | Out-Null
        foreach ($name in $rootNames) {
            Copy-Item -LiteralPath $gui -Destination (Join-Path $rootStage $name) -ErrorAction Stop
            $target = Join-Path $DestinationRoot $name
            $rootExisted[$name] = Test-Path -LiteralPath $target -PathType Leaf
            if ($rootExisted[$name]) {
                Copy-Item -LiteralPath $target -Destination (Join-Path $rootStage ($name + '.previous')) -ErrorAction Stop
            } elseif (Test-Path -LiteralPath $target) {
                throw "Root executable target is not a file: '$target'."
            }
        }
        foreach ($name in $rootNames) {
            $rootTouched += $name
            Copy-Item -LiteralPath (Join-Path $rootStage $name) -Destination (Join-Path $DestinationRoot $name) -Force -ErrorAction Stop
        }
    } catch {
        $originalFailure = $_
        $rollbackErrors = @()
        foreach ($name in $rootTouched) {
            $target = Join-Path $DestinationRoot $name
            try {
                if ($rootExisted[$name]) {
                    Copy-Item -LiteralPath (Join-Path $rootStage ($name + '.previous')) -Destination $target -Force -ErrorAction Stop
                } elseif (Test-Path -LiteralPath $target) {
                    Remove-Item -LiteralPath $target -Force -ErrorAction Stop
                }
            } catch {
                $rollbackErrors += ($name + ': ' + $_.Exception.Message)
            }
        }
        if ($rollbackErrors.Count -gt 0) {
            $rollbackIncomplete = $true
            throw "Root executable publication failed: $($originalFailure.Exception.Message). Rollback incomplete; backups retained at '$rootStage': $($rollbackErrors -join '; ')."
        }
        throw $originalFailure
    } finally {
        if ((-not $rollbackIncomplete) -and (Test-Path -LiteralPath $rootStage)) {
            try { Remove-Item -LiteralPath $rootStage -Recurse -Force -ErrorAction Stop }
            catch { Write-Warning "Root executable staging retained at '$rootStage': $($_.Exception.Message)" }
        }
    }

    Write-Host "Deployment Manager $version published successfully."
    Write-Host "Latest EXE: $(Join-Path $DestinationRoot 'DeploymentManager.exe')"
    Write-Host "Versioned EXE: $(Join-Path $DestinationRoot "DeploymentManager-V$major.exe")"
    Write-Host "Versioned CLI: $(Join-Path $releaseRoot 'cli\DeploymentManager.exe')"
    Write-Host "Destination: $DestinationRoot"
}
finally {
    if ($staging -and (Test-Path -LiteralPath $staging)) { Remove-Item -LiteralPath $staging -Recurse -Force }
    if ($snapshot -and (Test-Path -LiteralPath $snapshot)) { Remove-Item -LiteralPath $snapshot -Recurse -Force }
}
