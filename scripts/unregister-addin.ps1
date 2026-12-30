#Requires -Version 5.1
param(
    [string]$DllPath = (Join-Path $PSScriptRoot "..\bin\Release\SolidWorksAcpAddin.dll")
)

$ErrorActionPreference = "Stop"
$ResolvedDll = [System.IO.Path]::GetFullPath($DllPath)

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host "正在请求管理员权限以卸载 SolidWorks ACP COM 插件..." -ForegroundColor Yellow
    $argList = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -DllPath `"$ResolvedDll`""
    $proc = Start-Process powershell.exe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    exit $proc.ExitCode
}

$RegAsm = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\RegAsm.exe"
if (Test-Path $ResolvedDll) {
    & $RegAsm "`"$ResolvedDll`"" /u
}

$AddinGuid = "{5A4E9C11-8B37-4F42-A6D5-9E1C7F20B001}"
Remove-Item -Path "HKLM:\SOFTWARE\SolidWorks\AddIns\$AddinGuid" -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path "HKCU:\Software\SolidWorks\AddInsStartup\$AddinGuid" -Recurse -Force -ErrorAction SilentlyContinue

Write-Host "SolidWorks ACP 侧边栏插件已卸载完成。" -ForegroundColor Green
