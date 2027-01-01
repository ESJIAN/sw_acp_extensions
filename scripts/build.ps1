#Requires -Version 5.1
param(
    [string]$SolidWorksRedistDir = "D:\Mechanicals\SolidworksCrop\SOLIDWORKS (2)\api\redist",
    [string]$SolidWorksPdmDir = "D:\Mechanicals\SolidworksCrop\SOLIDWORKS PDM",
    [string]$OutputSubDir = "bin\Release",
    [switch]$SkipSkillSync
)

$ErrorActionPreference = "Stop"
$RepoRoot = [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot ".."))
$OutDir = Join-Path $RepoRoot $OutputSubDir
$WebView2Pkg = Join-Path $RepoRoot "lib\WebView2\pkg"
$RoslynDir = Join-Path $RepoRoot "lib\Roslyn"

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

# 1. Ensure WebView2 NuGet package exists
if (-not (Test-Path (Join-Path $WebView2Pkg "lib\net462\Microsoft.Web.WebView2.Core.dll"))) {
    Write-Host "正在下载 Microsoft.Web.WebView2 依赖包..." -ForegroundColor Cyan
    $wvRoot = Join-Path $RepoRoot "lib\WebView2"
    New-Item -ItemType Directory -Force -Path $wvRoot | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $idx = Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/index.json"
    $ver = ($idx.versions | Where-Object { $_ -notmatch "-" } | Select-Object -Last 1)
    $zip = Join-Path $wvRoot "webview2.zip"
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.web.webview2/$ver/microsoft.web.webview2.$ver.nupkg" -OutFile $zip
    Expand-Archive -Path $zip -DestinationPath $WebView2Pkg -Force
    Remove-Item $zip -Force
}

# 2. Ensure Roslyn C# compiler (Microsoft.Net.Compilers.Toolset) exists for modern C# syntax without Visual Studio
$CscExe = Get-ChildItem $RoslynDir -Recurse -Filter "csc.exe" -ErrorAction SilentlyContinue | Where-Object { $_.FullName -like "*net472*" } | Select-Object -First 1 -ExpandProperty FullName
if (-not $CscExe) {
    Write-Host "正在下载官方 Microsoft.Net.Compilers.Toolset (Roslyn 编译器)..." -ForegroundColor Cyan
    New-Item -ItemType Directory -Force -Path $RoslynDir | Out-Null
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    $idx = Invoke-RestMethod "https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/index.json"
    $ver = ($idx.versions | Where-Object { $_ -notmatch "-" } | Select-Object -Last 1)
    $zip = Join-Path $RoslynDir "roslyn.zip"
    Invoke-WebRequest -Uri "https://api.nuget.org/v3-flatcontainer/microsoft.net.compilers.toolset/$ver/microsoft.net.compilers.toolset.$ver.nupkg" -OutFile $zip
    Expand-Archive -Path $zip -DestinationPath (Join-Path $RoslynDir "pkg") -Force
    Remove-Item $zip -Force
    $CscExe = Get-ChildItem $RoslynDir -Recurse -Filter "csc.exe" | Where-Object { $_.FullName -like "*net472*" } | Select-Object -First 1 -ExpandProperty FullName
}

if (-not $CscExe) {
    throw "未能定位 Roslyn csc.exe"
}

$FxDir = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319"
$SwDll1 = Join-Path $SolidWorksRedistDir "SolidWorks.Interop.sldworks.dll"
$SwDll2 = Join-Path $SolidWorksRedistDir "SolidWorks.Interop.swconst.dll"
$SwDll3 = Join-Path $SolidWorksRedistDir "SolidWorks.Interop.swpublished.dll"
$SwDll4 = Join-Path $SolidWorksRedistDir "SolidWorks.Interop.cosworks.dll"
$SwDll5 = Join-Path $SolidWorksRedistDir "SolidWorks.Interop.swmotionstudy.dll"
$PdmDll = Join-Path $SolidWorksPdmDir "EPDM.Interop.epdm.dll"
$WvCore = Join-Path $WebView2Pkg "lib\net462\Microsoft.Web.WebView2.Core.dll"
$WvWinForms = Join-Path $WebView2Pkg "lib\net462\Microsoft.Web.WebView2.WinForms.dll"
$WvLoader = Join-Path $WebView2Pkg "runtimes\win-x64\native\WebView2Loader.dll"

foreach ($req in @($SwDll1, $SwDll2, $SwDll3, $SwDll4, $SwDll5, $PdmDll, $WvCore, $WvWinForms, $WvLoader)) {
    if (-not (Test-Path $req)) {
        throw "缺少必要编译依赖文件: $req"
    }
}

# Copy runtime dependencies next to output DLL (skip if already present and locked by running SolidWorks)
foreach ($dep in @($SwDll1, $SwDll2, $SwDll3, $SwDll4, $SwDll5, $PdmDll, $WvCore, $WvWinForms, $WvLoader)) {
    $destFile = Join-Path $OutDir ([System.IO.Path]::GetFileName($dep))
    if (Test-Path $destFile) {
        $srcLen = (Get-Item $dep).Length
        $dstLen = (Get-Item $destFile).Length
        if ($srcLen -eq $dstLen) { continue }
    }
    try {
        Copy-Item $dep -Destination $destFile -Force
    } catch {
        Write-Warning "跳过正在被占用的依赖文件: $destFile"
    }
}

$SrcDir = Join-Path $RepoRoot "src\SolidWorksAcpAddin"
$Sources = @(
    (Join-Path $SrcDir "Properties\AssemblyInfo.cs"),
    (Join-Path $SrcDir "SwAcpAddin.cs"),
    (Join-Path $SrcDir "Config\AddinSettings.cs"),
    (Join-Path $SrcDir "Config\SessionMemoryStore.cs"),
    (Join-Path $SrcDir "Acp\JsonHelper.cs"),
    (Join-Path $SrcDir "Acp\UsageTelemetryLogger.cs"),
    (Join-Path $SrcDir "Acp\AcpModels.cs"),
    (Join-Path $SrcDir "Acp\SkillDiscoveryService.cs"),
    (Join-Path $SrcDir "Acp\AcpClientSession.cs"),
    (Join-Path $SrcDir "SolidWorks\SelectionContextExtractor.cs"),
    (Join-Path $SrcDir "SolidWorks\SolidWorksOperationsEngine.cs"),
    (Join-Path $SrcDir "SolidWorks\SolidWorksCommandPipeServer.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\SwModuleHelpers.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\DocumentViewAndSelectionModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\SketchModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\FeatureModelingModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\SheetMetalModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\ParamsConfigsMaterialModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\AssemblyModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\DrawingModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\CaeSimulationModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\PdmVaultModule.cs"),
    (Join-Path $SrcDir "SolidWorks\Modules\VerificationModule.cs"),
    (Join-Path $SrcDir "UI\AcpTaskpaneControl.cs"),
    (Join-Path $SrcDir "UI\SidebarHtml.cs")
)

$OutDll = Join-Path $OutDir "SolidWorksAcpAddin.dll"
$OutPdb = Join-Path $OutDir "SolidWorksAcpAddin.pdb"

function Invoke-Csc([string[]]$CscArgs) {
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        & $CscExe @CscArgs 2>&1 | ForEach-Object { Write-Host $_ }
        if ($LASTEXITCODE -ne 0) {
            throw "csc.exe 编译失败 (exitCode=$LASTEXITCODE)"
        }
    } finally {
        $ErrorActionPreference = $prevPref
    }
}

# Clean up any previously rotated .old binaries that are no longer locked
Get-ChildItem $OutDir -Filter "*.old*" -ErrorAction SilentlyContinue | ForEach-Object {
    Remove-Item $_.FullName -Force -ErrorAction SilentlyContinue
}

# Hot-swap support if SolidWorks currently holds SolidWorksAcpAddin.dll open:
# Windows NTFS allows renaming a loaded DLL in-place so the new build can be written immediately.
foreach ($targetBin in @($OutDll, $OutPdb)) {
    if (Test-Path $targetBin) {
        try {
            $fs = [System.IO.File]::Open($targetBin, 'Open', 'ReadWrite', 'None')
            $fs.Close()
        } catch {
            $stamp = Get-Date -Format "HHmmssfff"
            $bak = "$targetBin.old.$stamp"
            Write-Host "检测到 $([System.IO.Path]::GetFileName($targetBin)) 正在被 SOLIDWORKS 占用，执行热重命名替换（重启 SW 后加载新版 DLL）..." -ForegroundColor Yellow
            Move-Item -Path $targetBin -Destination $bak -Force
        }
    }
}

# Assemble offline single-file sidebar.html from UI\web\* static assets for embedding
$WebSrcDir = Join-Path $SrcDir "UI\web"
$WebOutDir = Join-Path $RepoRoot "src\SolidWorksAcpAddin\obj"
New-Item -ItemType Directory -Force -Path $WebOutDir | Out-Null
$BundledSidebarHtml = Join-Path $WebOutDir "sidebar.html"

$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$HtmlShell = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "index.html"), [System.Text.Encoding]::UTF8)
$TokensCss = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "tokens.css"), [System.Text.Encoding]::UTF8)
$StylesCss = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "styles.css"), [System.Text.Encoding]::UTF8)
$IconsJs = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "icons.js"), [System.Text.Encoding]::UTF8)
$MarkdownJs = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "markdown.js"), [System.Text.Encoding]::UTF8)
$AppJs = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "app.js"), [System.Text.Encoding]::UTF8)

$AssembledHtml = $HtmlShell.Replace("/* __ACP_TOKENS_CSS__ */", $TokensCss)
$AssembledHtml = $AssembledHtml.Replace("/* __ACP_STYLES_CSS__ */", $StylesCss)
$AssembledHtml = $AssembledHtml.Replace("/* __ACP_ICONS_JS__ */", $IconsJs)
$AssembledHtml = $AssembledHtml.Replace("/* __ACP_MARKDOWN_JS__ */", $MarkdownJs)
$ChoicesJs = [System.IO.File]::ReadAllText((Join-Path $WebSrcDir "choices.js"), [System.Text.Encoding]::UTF8)
$AssembledHtml = $AssembledHtml.Replace("/* __ACP_CHOICES_JS__ */", $ChoicesJs)
$AssembledHtml = $AssembledHtml.Replace("/* __ACP_APP_JS__ */", $AppJs)

if ($AssembledHtml -match "__ACP_[A-Z_]+__") {
    throw "sidebar.html 存在未替换的模板占位符！"
}
[System.IO.File]::WriteAllText($BundledSidebarHtml, $AssembledHtml, $Utf8NoBom)
Write-Host "已打包离线单文件 UI 资源: $BundledSidebarHtml ($($AssembledHtml.Length) chars)" -ForegroundColor Cyan

Write-Host "正在编译 SolidWorksAcpAddin.dll (x64, UTF-8)..." -ForegroundColor Cyan
Invoke-Csc (@(
    "/nologo", "/codepage:65001", "/utf8output", "/target:library", "/platform:x64", "/optimize+", "/debug:pdbonly",
    "/out:$OutDll", "/pdb:$OutPdb",
    "/resource:$BundledSidebarHtml,SolidWorksAcpAddin.UI.web.sidebar.html",
    "/r:$FxDir\System.dll",
    "/r:$FxDir\System.Core.dll",
    "/r:$FxDir\System.Net.Http.dll",
    "/r:$FxDir\System.Drawing.dll",
    "/r:$FxDir\System.Windows.Forms.dll",
    "/r:$FxDir\System.Web.Extensions.dll",
    "/r:$FxDir\Microsoft.CSharp.dll",
    "/r:$SwDll1", "/r:$SwDll2", "/r:$SwDll3", "/r:$SwDll4", "/r:$SwDll5", "/r:$PdmDll",
    "/r:$WvCore", "/r:$WvWinForms"
) + $Sources)

# Build standalone preview host
$PreviewExe = Join-Path $OutDir "SolidWorksAcpPreview.exe"
Write-Host "正在编译独立侧边栏调试窗口 SolidWorksAcpPreview.exe..." -ForegroundColor Cyan
Invoke-Csc @(
    "/nologo", "/codepage:65001", "/utf8output", "/target:winexe", "/platform:x64", "/optimize+",
    "/out:$PreviewExe",
    "/r:$FxDir\System.dll",
    "/r:$FxDir\System.Drawing.dll",
    "/r:$FxDir\System.Windows.Forms.dll",
    "/r:$OutDll",
    (Join-Path $RepoRoot "tests\StandalonePreviewProgram.cs")
)

# Build companion CLI for global `solidworks-acp-ops` skill
$SwCliExe = Join-Path $OutDir "sw-cli.exe"
Write-Host "正在编译配套全局技能命令行工具 sw-cli.exe..." -ForegroundColor Cyan
Invoke-Csc @(
    "/nologo", "/codepage:65001", "/utf8output", "/target:exe", "/platform:x64", "/optimize+",
    "/out:$SwCliExe",
    "/r:$FxDir\System.dll",
    "/r:$FxDir\System.Core.dll",
    "/r:$SwDll1", "/r:$SwDll2", "/r:$SwDll3", "/r:$SwDll4", "/r:$SwDll5", "/r:$PdmDll",
    "/r:$OutDll",
    (Join-Path $RepoRoot "tools\CheckedMacro.cs"),
    (Join-Path $RepoRoot "tools\SwOpsCliProgram.cs")
)

# Sync sw-cli.exe + runtime DLLs into global skills directories
$GlobalSkillRoot = Join-Path $env:USERPROFILE ".agents\skills\solidworks-acp-ops"
if (-not $SkipSkillSync -and (Test-Path $GlobalSkillRoot)) {
    $SkillBin = Join-Path $GlobalSkillRoot "scripts\bin"
    New-Item -ItemType Directory -Force -Path $SkillBin | Out-Null
    foreach ($syncFile in @($SwCliExe, $OutDll, $SwDll1, $SwDll2, $SwDll3, $SwDll4, $SwDll5, $PdmDll)) {
        try {
            Copy-Item $syncFile -Destination $SkillBin -Force -ErrorAction Stop
        } catch {
            Write-Warning "跳过正在被占用的全局技能同步文件: $([System.IO.Path]::GetFileName($syncFile))"
        }
    }
    Write-Host "已同步 sw-cli.exe 与强类型 Interop 运行时至全局技能目录: $SkillBin" -ForegroundColor Green

    # Mirror to ~/.gemini/config/skills/solidworks-acp-ops as well for global discovery compatibility
    $GeminiConfigSkills = Join-Path $env:USERPROFILE ".gemini\config\skills"
    if (Test-Path $GeminiConfigSkills) {
        $MirrorSkill = Join-Path $GeminiConfigSkills "solidworks-acp-ops"
        New-Item -ItemType Directory -Force -Path $MirrorSkill | Out-Null
        try {
            Copy-Item (Join-Path $GlobalSkillRoot "*") -Destination $MirrorSkill -Recurse -Force -ErrorAction Stop
        } catch {
            Write-Warning "镜像同步至 $MirrorSkill 时跳过被占用文件"
        }
    }
}

# Build automated verification runner
$VerifyExe = Join-Path $OutDir "AcpVerificationRunner.exe"
Write-Host "正在编译自动化协议验证器 AcpVerificationRunner.exe..." -ForegroundColor Cyan
Invoke-Csc @(
    "/nologo", "/codepage:65001", "/utf8output", "/target:exe", "/platform:x64", "/optimize+",
    "/out:$VerifyExe",
    "/r:$FxDir\System.dll",
    "/r:$FxDir\System.Core.dll",
    "/r:$OutDll",
    (Join-Path $RepoRoot "tests\AcpVerificationRunner.cs")
)

Invoke-Csc @(
    "/nologo", "/codepage:65001", "/utf8output", "/target:exe", "/platform:x64", "/optimize+",
    "/out:$OutDir\CheckedMacroSmoke.exe", "/r:$OutDll",
    (Join-Path $RepoRoot "tools\CheckedMacro.cs"),
    (Join-Path $RepoRoot "tests\CheckedMacroSmoke.cs")
)

Write-Host "`n构建完成！产出目录: $OutDir" -ForegroundColor Green
Get-ChildItem $OutDir | Select-Object Name, Length
