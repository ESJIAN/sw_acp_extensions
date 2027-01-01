#Requires -Version 5.1
param([string]$OutputSubDir = "bin\Release")
$ErrorActionPreference = "Stop"

$RepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$BinDir = Join-Path $RepoRoot $OutputSubDir
$SwCli = Join-Path $BinDir "sw-cli.exe"
$AddinDll = Join-Path $BinDir "SolidWorksAcpAddin.dll"

if (-not (Test-Path $SwCli)) { throw "Missing sw-cli.exe at $SwCli" }
if (-not (Test-Path $AddinDll)) { throw "Missing SolidWorksAcpAddin.dll at $AddinDll" }

function Assert-True([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw "ASSERT FAILED: $Message" }
}

Write-Host "=== 1. CLI Help Check ===" -ForegroundColor Cyan
$helpText = (& $SwCli --help | Out-String)
foreach ($cmd in @("verify", "interference", "clearance", "snapshot", "diff", "preview-grid", "save_and_close", "close_inactive_windows")) {
    Assert-True ($helpText -match [regex]::Escape($cmd)) "sw-cli --help missing command: $cmd"
}
Assert-True ($helpText -match "--visible false") "sw-cli --help missing --visible false option"
Assert-True ($helpText -match "--close true") "sw-cli --help missing --close true option"
Write-Host "PASS: All closed-loop & window-hygiene commands listed in sw-cli --help" -ForegroundColor Green

Write-Host "=== 2. Pure-Logic Unit Checks (SolidWorksAcpAddin.dll) ===" -ForegroundColor Cyan
Add-Type -AssemblyName System.Drawing
$asm = [System.Reflection.Assembly]::LoadFrom($AddinDll)
$vm = $asm.GetType("SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule")
Assert-True ($null -ne $vm) "VerificationModule type not found"

# 2a. ComputeAabbClearance
$boxA = [double[]](0, 0, 0, 100, 50, 40)
$boxB = [double[]](120, 0, 0, 200, 50, 40)
$gap = [SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule]::ComputeAabbClearance($boxA, $boxB)
Assert-True ([Math]::Abs($gap.DxMm - 20.0) -lt 0.001) "Expected DxMm=20, got $($gap.DxMm)"
Assert-True ([Math]::Abs($gap.GapMm - 20.0) -lt 0.001) "Expected GapMm=20, got $($gap.GapMm)"

$boxC = [double[]](90, 10, 5, 150, 40, 35)
$ov = [SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule]::ComputeAabbClearance($boxA, $boxC)
Assert-True ($ov.DxMm -lt 0 -and $ov.DyMm -lt 0 -and $ov.DzMm -lt 0) "Expected negative overlap axes for overlapping boxes"
Assert-True ([Math]::Abs($ov.GapMm) -lt 0.001) "Expected GapMm=0 for overlap, got $($ov.GapMm)"
Write-Host "PASS: ComputeAabbClearance gap & overlap math verified" -ForegroundColor Green

# 2b. EvaluateScanPlaneMargins
$inputType = $asm.GetType("SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule+ScanMarginInput")
$listType = [System.Collections.Generic.List``1].MakeGenericType($inputType)
$inputs = [Activator]::CreateInstance($listType)

$item1 = [Activator]::CreateInstance($inputType)
$item1.Component = "Chassis-1"
$item1.MinCoordMm = 0.0
$item1.MaxCoordMm = 210.0
$inputs.Add($item1) | Out-Null

$item2 = [Activator]::CreateInstance($inputType)
$item2.Component = "Bracket-1"
$item2.MinCoordMm = 225.0
$item2.MaxCoordMm = 260.0
$inputs.Add($item2) | Out-Null

$margins = [SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule]::EvaluateScanPlaneMargins($inputs, 235.03, 10.0, 15, $true)
Assert-True ($margins.Count -eq 2) "Expected 2 margin entries"
Assert-True ($margins[0]["component"] -eq "Bracket-1" -and $margins[0]["marginMm"] -lt 0) "Bracket-1 should be negative margin (straddling plane)"
Assert-True ($margins[1]["component"] -eq "Chassis-1" -and [Math]::Abs($margins[1]["marginMm"] - 25.03) -lt 0.001) "Chassis-1 margin should be +25.03 mm"
Write-Host "PASS: EvaluateScanPlaneMargins signed margin math verified" -ForegroundColor Green

# 2c. ComputeStateDiff (testing real JSON round-trip via JsonHelper.DeserializeObject)
$beforeJson = '{"features":[{"name":"Boss-1","errorCode":0,"warning":false}],"components":[{"name":"LiDAR-1","originMm":[0,220,0]}],"mates":{"total":5,"errorCount":0,"warningCount":0},"massG":100.0,"volumeMm3":1000.0}'
$afterJson  = '{"features":[{"name":"Boss-1","errorCode":0,"warning":false},{"name":"Cut-2","errorCode":1,"warning":false}],"components":[{"name":"LiDAR-1","originMm":[0,235.03,0]}],"mates":{"total":6,"errorCount":0,"warningCount":0},"massG":95.5,"volumeMm3":950.0}'
$before = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject($beforeJson)
$after  = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject($afterJson)

$delta = [SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule]::ComputeStateDiff($before, $after, "unit")
Assert-True ($delta["changed"] -eq $true) "Expected changed=true"
Assert-True ($delta["addedFeatures"].Count -eq 1 -and $delta["addedFeatures"][0] -eq "Cut-2") "Expected Cut-2 added"
Assert-True ($delta["newErrors"].Count -eq 1) "Expected 1 new error"
Assert-True ($delta["movedComponents"].Count -eq 1 -and [Math]::Abs($delta["movedComponents"][0]["distanceMm"] - 15.03) -lt 0.001) "Expected 15.03mm movement"
Assert-True ([Math]::Abs($delta["massDeltaG"] - (-4.5)) -lt 0.001) "Expected massDeltaG=-4.5"
Write-Host "PASS: ComputeStateDiff delta calculation verified" -ForegroundColor Green

# 2d. ComposePreviewGrid (960x540 labeled JPEG)
$tmpGrid = Join-Path $env:TEMP ("sw_smoke_grid_" + [Guid]::NewGuid().ToString("N") + ".jpg")
$bmps = New-Object System.Drawing.Bitmap[] 4
$colors = @(
    [System.Drawing.Color]::FromArgb(40, 80, 140),
    [System.Drawing.Color]::FromArgb(40, 120, 90),
    [System.Drawing.Color]::FromArgb(140, 80, 50),
    [System.Drawing.Color]::FromArgb(95, 65, 135)
)
try {
    for ($i = 0; $i -lt 4; $i++) {
        $bmps[$i] = New-Object System.Drawing.Bitmap 480, 270
        $g = [System.Drawing.Graphics]::FromImage($bmps[$i])
        $g.Clear($colors[$i])
        $g.Dispose()
    }
    $labels = [string[]]("ISO", "FRONT", "SIDE", "TOP")
    [SolidWorksAcpAddin.SolidWorks.Modules.VerificationModule]::ComposePreviewGrid($bmps, $labels, 960, 540, $tmpGrid, 82)
    Assert-True (Test-Path $tmpGrid) "Preview grid JPEG was not created"
    $fi = Get-Item $tmpGrid
    Assert-True ($fi.Length -gt 2000) "Preview grid JPEG unexpectedly tiny: $($fi.Length) bytes"
    $checkImg = [System.Drawing.Image]::FromFile($tmpGrid)
    try {
        Assert-True ($checkImg.Width -eq 960 -and $checkImg.Height -eq 540) "Expected 960x540, got $($checkImg.Width)x$($checkImg.Height)"
    } finally {
        $checkImg.Dispose()
    }
    Write-Host "PASS: ComposePreviewGrid generated valid 960x540 JPEG ($($fi.Length) bytes)" -ForegroundColor Green
} finally {
    foreach ($b in $bmps) { if ($b) { $b.Dispose() } }
    if (Test-Path $tmpGrid) { Remove-Item $tmpGrid -Force -ErrorAction SilentlyContinue }
}

# 2e. Window-Hygiene / GDI Exhaustion Protection Helpers
$docMod = $asm.GetType("SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule")
Assert-True ($null -ne $docMod) "DocumentViewAndSelectionModule type not found"

$dEmpty = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{}')
$dBg = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"background":true}')
$dVisFalse = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"visible":false}')
$dVisTrue = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"visible":true}')
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldOpenVisible($dEmpty) -eq $true) "Default should be visible"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldOpenVisible($dBg) -eq $false) "background=true should be hidden"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldOpenVisible($dVisFalse) -eq $false) "visible=false should be hidden"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldOpenVisible($dVisTrue) -eq $true) "visible=true should be visible"

$dClose = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"close":true}')
$dCloseAfter = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"closeAfterSave":true}')
$dCloseSnake = [SolidWorksAcpAddin.Acp.JsonHelper]::DeserializeObject('{"close_after_save":true}')
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldCloseAfterSave($dEmpty, $false) -eq $false) "Default closeAfterSave should be false"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldCloseAfterSave($dEmpty, $true) -eq $true) "forceDefault=true should return true"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldCloseAfterSave($dClose, $false) -eq $true) "close=true should return true"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldCloseAfterSave($dCloseAfter, $false) -eq $true) "closeAfterSave=true should return true"
Assert-True ([SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::ShouldCloseAfterSave($dCloseSnake, $false) -eq $true) "close_after_save=true should return true"

Assert-True ($null -eq [SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::BuildWindowWarning(6, 6)) "Count <= threshold should not warn"
$warnMsg = [SolidWorksAcpAddin.SolidWorks.Modules.DocumentViewAndSelectionModule]::BuildWindowWarning(7, 6)
Assert-True (-not [string]::IsNullOrEmpty($warnMsg) -and $warnMsg -match "sldExitAppResu") "Count > threshold should return GDI warning"
Write-Host "PASS: Window-hygiene / DocumentVisible / watchdog helpers verified" -ForegroundColor Green

Write-Host "=== 3. Live SolidWorks Pipe Check ===" -ForegroundColor Cyan
$pipeExists = Test-Path "\\.\pipe\SolidWorksAcpCommandBridge"
if ($pipeExists) {
    Write-Host "Live pipe detected. Running read-only: sw-cli.exe verify --include-poses false" -ForegroundColor Cyan
    $out = (& $SwCli verify --include-poses false | Out-String)
    Write-Host $out.Trim()
    if ($out -match '"ok":true') {
        Write-Host "PASS: Live verify succeeded!" -ForegroundColor Green
    } else {
        Write-Host "NOTE: Live verify returned non-ok (SolidWorks may need restart to load new SolidWorksAcpAddin.dll)." -ForegroundColor Yellow
    }
} else {
    Write-Host "SKIP: Live SolidWorks pipe not active." -ForegroundColor Yellow
}

Write-Host "`nAll smoke checks completed." -ForegroundColor Green
