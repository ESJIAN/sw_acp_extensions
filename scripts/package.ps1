#Requires -Version 5.1
param([string]$SkillRoot = "$env:USERPROFILE\.agents\skills\solidworks-acp-ops")
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$manifest = Get-Content "$root\manifest.json" -Raw -Encoding UTF8 | ConvertFrom-Json
$version = $manifest.version
$build = "$root\bin\Release-$version"
$package = "$root\bin\$($manifest.name)-v$version-$($manifest.platform).zip"
if (Test-Path -LiteralPath $package) { throw "Refusing to overwrite $package" }

$entries = @{}
foreach ($name in 'SolidWorksAcpAddin.dll','sw-cli.exe') {
    $path = "$build\$name"
    if ([Reflection.AssemblyName]::GetAssemblyName($path).Version.ToString() -ne $version -or
        (Get-Item $path).VersionInfo.FileVersion -ne $version) { throw "Version mismatch: $path" }
}
foreach ($name in 'README.md','manifest.json','scripts/register-addin.ps1','scripts/unregister-addin.ps1') {
    $entries[$name] = "$root\$name"
}
foreach ($name in 'SKILL.md','scripts/sw_ops.ps1') {
    $entries["$($manifest.skill)/$name"] = "$SkillRoot\$name"
}
foreach ($ref in Get-ChildItem "$SkillRoot\references" -Filter '*.md' -File) {
    $entries["$($manifest.skill)/references/$($ref.Name)"] = $ref.FullName
}
foreach ($name in 'SolidWorksAcpAddin.dll','sw-cli.exe','SolidWorks.Interop.sldworks.dll',
    'SolidWorks.Interop.swconst.dll','SolidWorks.Interop.swpublished.dll','SolidWorks.Interop.cosworks.dll',
    'SolidWorks.Interop.swmotionstudy.dll','EPDM.Interop.epdm.dll') {
    $entries["bin/Release/$name"] = "$build\$name"
    $entries["$($manifest.skill)/scripts/bin/$name"] = "$build\$name"
}
foreach ($name in 'SolidWorksAcpPreview.exe','Microsoft.Web.WebView2.Core.dll',
    'Microsoft.Web.WebView2.WinForms.dll','WebView2Loader.dll') {
    $entries["bin/Release/$name"] = "$build\$name"
}
foreach ($path in $entries.Values) {
    if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $path" }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$tempZip = "$package.$([guid]::NewGuid()).tmp"
$zip = [IO.Compression.ZipFile]::Open($tempZip, 'Create')
try {
    foreach ($key in $entries.Keys) {
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($zip, $entries[$key], $key) | Out-Null
    }
} finally { $zip.Dispose() }
[IO.File]::Move($tempZip, $package)
Get-FileHash -LiteralPath $package | Format-List
