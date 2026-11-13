<#
.SYNOPSIS
Exports the playable Si and Zhuang Fangyi models, motions and related models.

.DESCRIPTION
Runs the generic Endfield model exporter against the installed game's current
Persistent layer and StreamingAssets fallback. Main models include decoded,
separate FBX motions; RelatedModels includes alternate forms, NPC versions,
weapons, attachments and ability entities. Its motion rules pair each source
library with the corresponding model rig. Unity particle-system behavior is
not an FBX model.

Every selected destination must be absent or empty. Existing exports are never
merged or overwritten. Choose a fresh OutputRoot to repeat an export, or use
Parts Related after exporting a main model separately.

.EXAMPLE
pwsh -File tools/export_characters.ps1 -Character Both

.EXAMPLE
pwsh -File tools/export_characters.ps1 -Character Si -Parts Related -SkipBuild

.EXAMPLE
pwsh -File tools/export_characters.ps1 -Character Zhuang -SkipBuild `
  -OutputRoot D:/Exports/Endfield/2026-11-06
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string]$GamePath = 'D:\Hypergryph Launcher\games\Endfield Game',

    [string]$OutputRoot,

    [ValidateSet('Si', 'Zhuang', 'Both')]
    [string]$Character = 'Both',

    [ValidateSet('Main', 'Related', 'Both')]
    [string]$Parts = 'Both',

    [ValidateRange(1, 128)]
    [int]$Threads = 4,

    [ValidateRange(1, 1024)]
    [int]$MaxMemoryGb = 2,

    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
# Check native exit codes explicitly on both Windows PowerShell and PowerShell 7.
$PSNativeCommandUseErrorActionPreference = $false

function Invoke-CheckedDotnet {
    param([string[]]$Arguments)

    & $script:DotnetExecutable @Arguments
    $nativeExitCode = $LASTEXITCODE
    if ($nativeExitCode -ne 0) {
        $failure = New-Object System.InvalidOperationException(
            "dotnet failed with exit code $nativeExitCode. See the preceding command output."
        )
        $failure.Data['NativeExitCode'] = $nativeExitCode
        throw $failure
    }
}

function Assert-EmptyDestination {
    param([string]$Path)

    if (Test-Path -LiteralPath $Path) {
        if (-not (Test-Path -LiteralPath $Path -PathType Container)) {
            throw "The export destination is a file: $Path"
        }
        if (@(Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1).Count -ne 0) {
            throw "The export destination is not empty: $Path. Choose a fresh OutputRoot or select only the unfinished Parts."
        }
    }
}

function Assert-ExportReport {
    param([string]$Directory)

    $reportPath = Join-Path $Directory 'model-report.json'
    if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) {
        throw "The exporter did not write its completion report: $reportPath"
    }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if (-not $report.Success -or @($report.Models).Count -eq 0) {
        throw "The export report contains errors or no models: $reportPath"
    }
    foreach ($model in $report.Models) {
        $modelPath = Join-Path $Directory $model.ModelFile
        if (-not (Test-Path -LiteralPath $modelPath -PathType Leaf)) {
            throw "An exported model from the report is missing: $modelPath"
        }
    }
}

try {
    $projectRoot = Split-Path -Parent $PSScriptRoot
    if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
        $OutputRoot = Join-Path $projectRoot 'ExtractedAssets/Characters'
    }
    $OutputRoot = [System.IO.Path]::GetFullPath($OutputRoot)
    $GamePath = [System.IO.Path]::GetFullPath($GamePath)
    $gameData = Join-Path $GamePath 'Endfield_Data'
    $baseVfs = Join-Path $gameData 'StreamingAssets'
    $persistentVfs = Join-Path $gameData 'Persistent'
    if (-not (Test-Path -LiteralPath $baseVfs -PathType Container)) {
        throw "The installed game's StreamingAssets directory is missing: $baseVfs"
    }
    $vfs = if (Test-Path -LiteralPath $persistentVfs -PathType Container) { $persistentVfs } else { $baseVfs }

    $script:DotnetExecutable = (Get-Command dotnet -CommandType Application -ErrorAction Stop).Source
    $cliProject = Join-Path $projectRoot 'AnimeStudio.Endfield.Cli/AnimeStudio.Endfield.Cli.csproj'
    $cliDll = Join-Path $projectRoot 'AnimeStudio.Endfield.Cli/bin/Release/net9.0/endfield-dump.dll'
    $scratch = Join-Path $projectRoot 'ExtractedAssets/_work'
    $relatedAnimationRules = Join-Path $PSScriptRoot 'character_related_animations.json'
    if (-not (Test-Path -LiteralPath $relatedAnimationRules -PathType Leaf)) {
        throw "The related model motion rules are missing: $relatedAnimationRules"
    }

    # These are original-path and clip-name patterns, never game encryption data.
    # The generic CLI matches names case-insensitively. Dialogue facial clips use
    # the NPC character ID even when they animate the playable character's rig.
    $recipes = @(
        @{
            Name = 'Si'
            Folder = '祀'
            Token = 'jsspsi'
            RelatedAssetPath = 'jsspsi|/monster/animations/(?:inklong|inkfeng)/'
            RootName = '^chr_0036_jsspsi_postmodel$'
            ModelPath = '/actors/postmodels/characters/chr_0036_jsspsi_postmodel\.prefab$'
            AnimationName = '^(?:a_actor_(?:jsspsi_(?!battle_skill_ult_long0[12]$)|girl_)|(?:dlgtl_|a_facialmorph_).*_chr_0036_jsspsi(?:_|$))'
            RelatedModelPath = '^(?!.*?/actors/postmodels/characters/chr_0036_jsspsi_postmodel\.prefab$).*(?:/actors/postmodels/|/prefabs/attachment/).*jsspsi.*\.prefab$'
        },
        @{
            Name = 'Zhuang'
            Folder = '庄方宜'
            Token = 'zhuangfy'
            RelatedAssetPath = 'zhuangfy'
            RootName = '^chr_0030_zhuangfy_postmodel$'
            ModelPath = '/actors/postmodels/characters/chr_0030_zhuangfy_postmodel\.prefab$'
            AnimationName = '^(?:a_actor_(?:zhuangfy|lady)_|(?:dlgtl_|a_facialmorph_).*_chr_0030_zhuangfy(?:_|$))'
            RelatedModelPath = '^(?!.*?/actors/postmodels/characters/chr_0030_zhuangfy_postmodel\.prefab$).*(?:/actors/postmodels/|/prefabs/attachment/).*zhuangfy.*\.prefab$'
        }
    )
    $selectedRecipes = @($recipes | Where-Object { $Character -eq 'Both' -or $_.Name -eq $Character })
    $jobs = @()
    foreach ($recipe in $selectedRecipes) {
        $characterDirectory = Join-Path $OutputRoot $recipe.Folder
        if ($Parts -in @('Main', 'Both')) {
            $jobs += @{
                Label = "$($recipe.Name) main model and motions"
                Directory = $characterDirectory
                Recipe = $recipe
                Main = $true
            }
        }
        if ($Parts -in @('Related', 'Both')) {
            $jobs += @{
                Label = "$($recipe.Name) related models"
                Directory = Join-Path $characterDirectory 'RelatedModels'
                Recipe = $recipe
                Main = $false
            }
        }
    }

    # Check every job before building or exporting, so an occupied later
    # destination does not leave a partially completed multi-character run.
    foreach ($job in $jobs) { Assert-EmptyDestination -Path $job.Directory }
    if (-not $SkipBuild) {
        Write-Host 'Building the reusable Endfield exporter (Release)...'
        Invoke-CheckedDotnet -Arguments @('build', $cliProject, '--configuration', 'Release', '--nologo')
    }
    if (-not (Test-Path -LiteralPath $cliDll -PathType Leaf)) {
        throw "The Release CLI is missing: $cliDll. Run without -SkipBuild."
    }

    foreach ($job in $jobs) {
        # Recheck immediately before invoking the exporter; another process may
        # have started writing since the initial preflight.
        Assert-EmptyDestination -Path $job.Directory
        $recipe = $job.Recipe
        $arguments = @(
            '--roll-forward', 'Major', $cliDll, 'model',
            '--vfs', $vfs,
            '--out', $job.Directory,
            '--asset-path', $(if ($job.Main) { $recipe.Token } else { $recipe.RelatedAssetPath }),
            '--scratch', $scratch,
            '--threads', $Threads.ToString(),
            '--max-memory-gb', $MaxMemoryGb.ToString()
        )
        if ($vfs -ne $baseVfs) { $arguments += @('--base-vfs', $baseVfs) }
        if ($job.Main) {
            $arguments += @(
                '--root-name', $recipe.RootName,
                '--model-path', $recipe.ModelPath,
                '--animation-name', $recipe.AnimationName,
                '--split-animations'
            )
        }
        else {
            # Rig-scoped rules include dedicated ultimate/summon/attachment
            # libraries. A root with no rule remains a bind-pose model.
            $arguments += @(
                '--model-path', $recipe.RelatedModelPath,
                '--animation-rules', $relatedAnimationRules,
                '--split-animations'
            )
        }

        Write-Host "Exporting $($job.Label) to $($job.Directory)..."
        Invoke-CheckedDotnet -Arguments $arguments
        Assert-ExportReport -Directory $job.Directory
        Write-Host "Completed $($job.Label)."
    }

    Write-Host "All requested exports completed under $OutputRoot"
    exit 0
}
catch {
    Write-Error -Message $_.Exception.Message -ErrorAction Continue
    $exitCode = 1
    if ($_.Exception.Data.Contains('NativeExitCode')) {
        $exitCode = [int]$_.Exception.Data['NativeExitCode']
    }
    exit $exitCode
}
