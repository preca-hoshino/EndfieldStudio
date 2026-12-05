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

Use -Character Si -Parts SummonAndWeapon for a separate, narrowly scoped
export of the Ayao summon and both forms of wpn_claym_0018. Add -IncludeEffects
for the associated VFX archives and the weapon flash FBX. Use -Parts Effects
instead to add effects to a directory that already contains the models.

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

.EXAMPLE
pwsh -File tools/export_characters.ps1 -Character Si -Parts SummonAndWeapon -IncludeEffects

.EXAMPLE
pwsh -File tools/export_characters.ps1 -Character Si -Parts Effects -SkipBuild
#>
[CmdletBinding()]
param(
    [ValidateNotNullOrEmpty()]
    [string]$GamePath = 'D:\Hypergryph Launcher\games\Endfield Game',

    [string]$OutputRoot,

    [ValidateSet('Si', 'Zhuang', 'Both')]
    [string]$Character = 'Both',

    [ValidateSet('Main', 'Related', 'Both', 'SummonAndWeapon', 'Effects')]
    [string]$Parts = 'Both',

    [switch]$IncludeEffects,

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
    param(
        [string]$Directory,
        [string[]]$ExpectedRoots = @(),
        [switch]$ExpectSkinnedMotion
    )

    $reportPath = Join-Path $Directory 'model-report.json'
    if (-not (Test-Path -LiteralPath $reportPath -PathType Leaf)) {
        throw "The exporter did not write its completion report: $reportPath"
    }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if (-not $report.Success -or @($report.Models).Count -eq 0) {
        throw "The export report contains errors or no models: $reportPath"
    }
    if ($ExpectedRoots.Count -gt 0) {
        $actualRoots = @($report.Models | ForEach-Object { $_.Name })
        if ($actualRoots.Count -ne $ExpectedRoots.Count -or
            @(Compare-Object -ReferenceObject $ExpectedRoots -DifferenceObject $actualRoots).Count -ne 0) {
            throw "Unexpected model roots in ${reportPath}: $($actualRoots -join ', '); expected $($ExpectedRoots -join ', ')."
        }
    }
    foreach ($model in $report.Models) {
        $modelPath = Join-Path $Directory $model.ModelFile
        if (-not (Test-Path -LiteralPath $modelPath -PathType Leaf)) {
            throw "An exported model from the report is missing: $modelPath"
        }
        if ($ExpectedRoots.Count -gt 0 -and ($model.GeometrySource -ne 'serialized_mesh' -or
                $model.Meshes -lt 1 -or $model.Vertices -lt 1 -or $model.Triangles -lt 1)) {
            throw "Expected serialized mesh geometry, not an empty or runtime-populated prefab: $modelPath"
        }
        if ($ExpectSkinnedMotion) {
            $motions = @($model.Animations | Where-Object { $_.Keyframes -gt 0 -and $_.File })
            if ($model.SkinnedMeshes -lt 1 -or $model.Bones -lt 1 -or $motions.Count -eq 0) {
                throw "Expected skinning and separate skeletal FBX animation: $modelPath"
            }
            foreach ($motion in $motions) {
                $motionPath = Join-Path $Directory $motion.File
                if (-not (Test-Path -LiteralPath $motionPath -PathType Leaf)) {
                    throw "An exported animation from the report is missing: $motionPath"
                }
            }
        }
    }
}

function Assert-VfxReport {
    param([string]$Directory, [string[]]$ExpectedTypes)

    $reportPath = Join-Path $Directory 'vfx-report.json'
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if (-not $report.success -or @($report.roots).Count -eq 0) {
        throw "The VFX report contains errors or no source assets: $reportPath"
    }
    foreach ($type in $ExpectedTypes) {
        if (-not $report.class_counts.PSObject.Properties[$type]) {
            throw "The VFX report has no ${type} objects: $reportPath"
        }
    }
    foreach ($object in $report.objects) {
        foreach ($relative in @($object.MetadataFile, $object.PayloadFile, $object.RawFile)) {
            if ($relative -and -not (Test-Path -LiteralPath (Join-Path $Directory $relative) -PathType Leaf)) {
                throw "A VFX output from the report is missing: $relative"
            }
        }
    }
    foreach ($extension in @('.obj', '.png')) {
        if (-not ($report.objects | Where-Object { $_.PayloadFile -like "*$extension" } | Select-Object -First 1)) {
            throw "The VFX report has no decoded ${extension} payload: $reportPath"
        }
    }
}

try {
    $projectRoot = Split-Path -Parent $PSScriptRoot
    $siTargeted = $Parts -in @('SummonAndWeapon', 'Effects')
    if ($siTargeted -and $Character -ne 'Si') {
        throw "-Parts $Parts requires -Character Si."
    }
    if ($IncludeEffects -and $Parts -ne 'SummonAndWeapon') {
        throw '-IncludeEffects requires -Parts SummonAndWeapon. Use -Parts Effects to export just the effects.'
    }
    if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
        $defaultOutput = if ($siTargeted) { 'Si-SummonAndWeapon' } else { 'Characters' }
        $OutputRoot = Join-Path $projectRoot "ExtractedAssets/$defaultOutput"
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
    if ($Parts -in @('Related', 'Both') -and -not (Test-Path -LiteralPath $relatedAnimationRules -PathType Leaf)) {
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
    $weaponPath = '/prefabs/weapons/wpn_claym_0018(?:_refined)?\.prefab$'
    if ($Parts -eq 'SummonAndWeapon') {
        $summonRoot = 'abilityentity_chr_0036_jsspsi_ayao_postmodel'
        $jobs += @{
            Label = 'Si summon (Ayao) and motions'
            Directory = Join-Path $OutputRoot '墨魉'
            ExpectedRoots = @($summonRoot)
            ExpectSkinnedMotion = $true
            ModelArguments = @(
                '--asset-path', '/item_effect_inkbiter/animations/(?:battle|dialog)/|/entityanimator/abilityentity/ac_abilityentity_jsspsi_(?:plunging_attack_)?ayao\.controller$',
                '--model-path', "/actors/postmodels/abilityentities/$summonRoot\.prefab$",
                '--root-name', "^$summonRoot$",
                '--animation-name', '^A_item_effect_inkbiter_',
                '--split-animations'
            )
        }
        $jobs += @{
            Label = 'Si signature greatsword (base and refined)'
            Directory = Join-Path $OutputRoot '玉中身'
            ExpectedRoots = @('wpn_claym_0018', 'wpn_claym_0018_refined')
            ExpectSkinnedMotion = $false
            ModelArguments = @(
                '--asset-path', $weaponPath,
                '--model-path', $weaponPath,
                '--root-name', '^wpn_claym_0018(?:_refined)?$',
                '--no-animations'
            )
        }
    }
    elseif (-not $siTargeted) {
        foreach ($recipe in $selectedRecipes) {
            $characterDirectory = Join-Path $OutputRoot $recipe.Folder
            if ($Parts -in @('Main', 'Both')) {
                $jobs += @{
                    Label = "$($recipe.Name) main model and motions"
                    Directory = $characterDirectory
                    ModelArguments = @(
                        '--asset-path', $recipe.Token,
                        '--root-name', $recipe.RootName,
                        '--model-path', $recipe.ModelPath,
                        '--animation-name', $recipe.AnimationName,
                        '--split-animations'
                    )
                }
            }
            if ($Parts -in @('Related', 'Both')) {
                # A root with no rig-scoped motion rule remains in bind pose.
                $jobs += @{
                    Label = "$($recipe.Name) related models"
                    Directory = Join-Path $characterDirectory 'RelatedModels'
                    ModelArguments = @(
                        '--asset-path', $recipe.RelatedAssetPath,
                        '--model-path', $recipe.RelatedModelPath,
                        '--animation-rules', $relatedAnimationRules,
                        '--split-animations'
                    )
                }
            }
        }
    }

    if ($Parts -eq 'Effects' -or $IncludeEffects) {
        $effectsRoot = Join-Path $OutputRoot '特效'
        $weaponEffectsRoot = Join-Path $effectsRoot '玉中身'
        $summonEffectsPath = @(
            '/effects/prefabs/p_fxbat_jsspsi_air_atk_(?:ayao_[^/]+|start_01_(?:crack|trail))\.prefab$'
            '/effects/prefabs/p_fxui_jsspsi_relax_sp_02_ayao_huazhuang_asset\.prefab$'
            '/effects/vfx/(?:p_fxbat_jsspsi_air_atk_ayao_[^/]+|p_jsspsi_relax_sp_02_ayao0[12]_asset)\.asset$'
            # Both projectile configs reference these shared hit/trail prefabs by name.
            '/effects/prefabs/p_fxbat_zhuangfy_attack_01_(?:hit|trail)\.prefab$'
            '/gamedata/projectile/data_projectile_chr_0036_jsspsi_ayao_(?:attack|gene)\.asset$'
        ) -join '|'
        $flashPath = '/effects/prefabs/p_fxgp_wpn_claym_0018_01_2z\.prefab$'
        $weaponEffectsPath = @(
            $weaponPath
            $flashPath
            '/weapondeco/materials/p_wpn_claym_0018_01/m_fx_ui_wpn_claym_0018_01_[12]\.mat$'
        ) -join '|'
        $jobs += @{
            Label = 'Ayao effect assets and runtime settings'
            Directory = Join-Path $effectsRoot '墨魉'
            VfxTypes = @('ParticleSystem', 'ParticleSystemRenderer', 'MonoBehaviour', 'AnimationClip', 'Material')
            ModelArguments = @('--asset-path', $summonEffectsPath)
        }
        $jobs += @{
            Label = 'Signature weapon effect assets and runtime settings'
            Directory = Join-Path $weaponEffectsRoot '源数据'
            VfxTypes = @('Mesh', 'Material', 'Texture2D', 'MonoBehaviour')
            ModelArguments = @('--asset-path', $weaponEffectsPath)
        }
        $jobs += @{
            Label = 'Signature weapon flash mesh and texture'
            Directory = Join-Path $weaponEffectsRoot '闪光'
            ExpectedRoots = @('P_fxgp_wpn_claym_0018_01_2z')
            ExpectSkinnedMotion = $false
            ModelArguments = @('--asset-path', $flashPath, '--model-path', $flashPath,
                '--root-name', '^P_fxgp_wpn_claym_0018_01_2z$', '--no-animations')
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
        $command = if ($job.ContainsKey('VfxTypes')) { 'vfx' } else { 'model' }
        $arguments = @(
            '--roll-forward', 'Major', $cliDll, $command,
            '--vfs', $vfs,
            '--out', $job.Directory,
            '--scratch', $scratch,
            '--threads', $Threads.ToString(),
            '--max-memory-gb', $MaxMemoryGb.ToString()
        )
        if ($vfs -ne $baseVfs) { $arguments += @('--base-vfs', $baseVfs) }
        $arguments += $job.ModelArguments

        Write-Host "Exporting $($job.Label) to $($job.Directory)..."
        Invoke-CheckedDotnet -Arguments $arguments
        if ($command -eq 'vfx') {
            Assert-VfxReport -Directory $job.Directory -ExpectedTypes $job.VfxTypes
        }
        else {
            $reportOptions = @{ Directory = $job.Directory }
            if ($job.ContainsKey('ExpectedRoots')) {
                $reportOptions.ExpectedRoots = $job.ExpectedRoots
                $reportOptions.ExpectSkinnedMotion = $job.ExpectSkinnedMotion
            }
            Assert-ExportReport @reportOptions
        }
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
