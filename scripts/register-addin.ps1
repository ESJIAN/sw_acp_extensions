#Requires -Version 5.1
param(
    [string]$DllPath = (Join-Path $PSScriptRoot "..\bin\Release\SolidWorksAcpAddin.dll")
)

$ErrorActionPreference = "Stop"
$ResolvedDll = [System.IO.Path]::GetFullPath($DllPath)

if (-not (Test-Path $ResolvedDll)) {
    Write-Error "未找到编译产出的插件 DLL: $ResolvedDll`n请先运行 scripts\build.ps1。"
    exit 1
}

# Check Administrator privilege; self-elevate via UAC if needed
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "正在请求管理员权限以向 SolidWorks 注册 COM 插件..." -ForegroundColor Yellow
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -DllPath `"$ResolvedDll`""
    $proc = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $proc.ExitCode
}

$RegAsm = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"
if (-not (Test-Path $RegAsm)) {
    Write-Error "未找到 64 位 RegAsm.exe: $RegAsm"
    exit 1
}

Write-Host "正在注册 SolidWorks ACP 侧边栏插件..." -ForegroundColor Cyan
& $RegAsm "`"$ResolvedDll`"" /codebase
if ($LASTEXITCODE -ne 0) {
    Write-Error "RegAsm 注册失败，退出码: $LASTEXITCODE"
    exit $LASTEXITCODE
}

Write-Host "`n注册成功！请启动或重启 SOLIDWORKS，右侧任务窗格（Task Pane）中将出现 'ACP CLI Agent Sidebar' 图标。" -ForegroundColor Green
Write-Host "（也可在 SOLIDWORKS 顶部菜单 工具 -> 插件 中查看/勾选 'ACP CLI Agent Sidebar'）" -ForegroundColor Gray
