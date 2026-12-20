# Builds DebugBridge.dll with Roslyn csc.exe (Visual Studio or Build Tools).
#   powershell -ExecutionPolicy Bypass -File plugin\build.ps1 -KspDir "D:\Games\Kerbal Space Program" [-Install]
# -Install copies the DLL to GameData\zz_DebugBridge\Plugins (the game must be closed).
param(
    [string]$KspDir = $env:KSP_GAME_DIR,
    [switch]$Install
)
$ErrorActionPreference = 'Stop'
if (-not $KspDir) { $KspDir = Join-Path ${env:ProgramFiles(x86)} 'Steam\steamapps\common\Kerbal Space Program' }
$managed = Join-Path $KspDir 'KSP_x64_Data\Managed'
if (-not (Test-Path (Join-Path $managed 'Assembly-CSharp.dll'))) { throw "KSP not found in '$KspDir' (pass -KspDir or set KSP_GAME_DIR)" }

$csc = $env:CSC
if (-not $csc) {
    $vswhere = Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) { $csc = & $vswhere -latest -products * -find 'MSBuild\Current\Bin\Roslyn\csc.exe' | Select-Object -First 1 }
}
if (-not $csc -or -not (Test-Path $csc)) { throw 'csc.exe not found: install Visual Studio Build Tools or set CSC to its path' }

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$out = Join-Path $here 'DebugBridge.dll'
$refs = 'mscorlib', 'System', 'System.Core', 'Assembly-CSharp', 'Assembly-CSharp-firstpass', 'UnityEngine',
        'UnityEngine.CoreModule', 'UnityEngine.ImageConversionModule', 'UnityEngine.IMGUIModule', 'UnityEngine.PhysicsModule',
        'UnityEngine.AnimationModule', 'UnityEngine.UI', 'UnityEngine.UIModule', 'UnityEngine.InputLegacyModule',
        'UnityEngine.ParticleSystemModule'
$cscArgs = @('-nologo', '-target:library', '-nostdlib+', '-noconfig', '-optimize+', '-langversion:7.3', "-out:$out")
$cscArgs += $refs | ForEach-Object { '-r:' + (Join-Path $managed "$_.dll") }
$harmony = Join-Path $KspDir 'GameData\000_Harmony\0Harmony.dll'
if (-not (Test-Path $harmony)) { throw "Harmony not found: $harmony (the prof command needs it)" }
$cscArgs += "-r:$harmony"
$cscArgs += Join-Path $here 'DebugBridge.cs'
$cscArgs += Join-Path $here 'ModProf.cs'
& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "csc failed with exit code $LASTEXITCODE" }
Write-Host "Built: $out"

if ($Install) {
    if (Get-Process KSP_x64 -ErrorAction SilentlyContinue) { throw 'KSP is running: close it before installing' }
    $dst = Join-Path $KspDir 'GameData\zz_DebugBridge\Plugins'
    New-Item -ItemType Directory -Force $dst | Out-Null
    Copy-Item $out $dst -Force
    Write-Host "Installed: $dst"
}
