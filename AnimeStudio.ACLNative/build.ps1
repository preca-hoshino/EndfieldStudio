param(
    [string]$DependencyRoot = (Join-Path $PSScriptRoot '../ExtractedAssets/_work/acl-native-deps'),
    [string]$Output = (Join-Path $PSScriptRoot '../AnimeStudio.Libraries/x64/endfieldacl.dll'),
    [string]$GenerateFixture
)
$ErrorActionPreference = 'Stop'
$aclRevision = '414689d5cff4286a7898487a46dc5e48005d38da' # ACL v2.1.0
$rtmRevision = 'd7982f2b2524feeb322f424b29cf43df30b5d5b7'
function Fetch-Revision([string]$Repository, [string]$Revision, [string]$Destination) {
    if (!(Test-Path -LiteralPath (Join-Path $Destination '.git'))) {
        New-Item -ItemType Directory -Force $Destination | Out-Null
        git -C $Destination init --quiet
        if ($LASTEXITCODE) { throw 'git init failed' }
        git -C $Destination remote add origin $Repository
    }
    git -C $Destination cat-file -e "$Revision`^{commit}" 2>$null
    if ($LASTEXITCODE) {
        for ($attempt = 1; $attempt -le 3; $attempt++) {
            git -c http.version=HTTP/1.1 -C $Destination fetch --quiet --depth 1 origin $Revision
            if (!$LASTEXITCODE) { break }
        }
        if ($LASTEXITCODE) { throw "Could not fetch $Repository at $Revision" }
    }
    git -C $Destination checkout --quiet --detach $Revision
    if ($LASTEXITCODE) { throw "Could not checkout $Revision" }
}
$DependencyRoot = [IO.Path]::GetFullPath($DependencyRoot)
$Output = [IO.Path]::GetFullPath($Output)
$acl = Join-Path $DependencyRoot 'acl'
$rtm = Join-Path $DependencyRoot 'rtm'
Fetch-Revision 'https://github.com/nfrechette/acl.git' $aclRevision $acl
Fetch-Revision 'https://github.com/nfrechette/rtm.git' $rtmRevision $rtm
$vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio/Installer/vswhere.exe'
$visualStudio = & $vswhere -latest -products '*' -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath
if (!$visualStudio) { throw 'Visual Studio C++ x64 build tools are required' }
$vcvars = Join-Path $visualStudio 'VC/Auxiliary/Build/vcvars64.bat'
New-Item -ItemType Directory -Force (Split-Path $Output) | Out-Null
$source = Join-Path $PSScriptRoot 'EndfieldAcl.cpp'
$build = Join-Path $DependencyRoot 'compile.cmd'
$object = Join-Path $DependencyRoot 'EndfieldAcl.obj'
$import = Join-Path $DependencyRoot 'endfieldacl.lib'
@"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b %errorlevel%
cl /nologo /O2 /EHsc /std:c++17 /MD /LD /I"$acl/includes" /I"$rtm/includes" "$source" /Fo"$object" /link /OUT:"$Output" /IMPLIB:"$import"
"@ | Set-Content -LiteralPath $build -Encoding ascii
& $env:ComSpec /d /c $build
if ($LASTEXITCODE) { throw 'Native ACL build failed' }
Write-Host "Built $Output"
if ($GenerateFixture) {
    $fixtureSource = Join-Path $PSScriptRoot 'GenerateFixture.cpp'
    $fixtureExe = Join-Path $DependencyRoot 'GenerateFixture.exe'
    $fixtureObject = Join-Path $DependencyRoot 'GenerateFixture.obj'
    @"
@echo off
call "$vcvars" >nul
if errorlevel 1 exit /b %errorlevel%
cl /nologo /O2 /EHsc /std:c++17 /MD /I"$acl/includes" /I"$rtm/includes" "$fixtureSource" /Fo"$fixtureObject" /Fe"$fixtureExe"
"@ | Set-Content -LiteralPath $build -Encoding ascii
    & $env:ComSpec /d /c $build
    if ($LASTEXITCODE) { throw 'Fixture generator build failed' }
    $GenerateFixture = [IO.Path]::GetFullPath($GenerateFixture)
    New-Item -ItemType Directory -Force (Split-Path $GenerateFixture) | Out-Null
    & $fixtureExe $GenerateFixture
    if ($LASTEXITCODE) { throw 'Synthetic ACL fixture generation failed' }
}
