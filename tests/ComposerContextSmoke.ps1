param([string]$OutputSubDir = "bin\Release")
$ErrorActionPreference = 'Stop'
$dll = [Reflection.Assembly]::LoadFrom((Resolve-Path "$PSScriptRoot\..\$OutputSubDir\SolidWorksAcpAddin.dll"))
$client = [SolidWorksAcpAddin.Acp.AcpClientSession]::new()
if ($dll.GetName().Version.ToString() -ne '1.0.6.0') { throw 'Unexpected add-in version' }
$hint = $client.GetType().GetMethod('ChoiceHint', [Reflection.BindingFlags]'Instance,NonPublic')
foreach ($sid in 'one', 'two') {
    $first = $hint.Invoke($client, @($sid)).Trim().Split([char]10)
    if ($first.Count -ne 2 -or $first[0] -notmatch 'acp-choices' -or ($first[1] | ConvertFrom-Json).questions[0].recommended -ne 1) { throw 'Invalid choice hint' }
    if ($hint.Invoke($client, @($sid))) { throw 'Duplicate choice hint' }
}
$type = $dll.GetType('SolidWorksAcpAddin.Acp.SkillDiscoveryService', $true)
$scan = $type.GetMethod('Discover')
foreach ($agent in 'codex', 'agy', 'claude', 'generic') {
    $skills = $scan.Invoke($null, @($agent, $PSScriptRoot))
    $again = $scan.Invoke($null, @($agent, $PSScriptRoot))
    if (![object]::ReferenceEquals($skills, $again)) { throw 'Skill cache missed' }
    $fresh = $type.GetMethod('DiscoverCached').Invoke($null, @($agent, $PSScriptRoot, $true))
    if ([object]::ReferenceEquals($skills, $fresh)) { throw 'Manual refresh used stale cache' }
    $valid = @($skills | Where-Object { $_.name -and $_.description -and $_.path })
    if ('solidworks-acp-ops' -notin $valid.name) { throw "Missing solidworks-acp-ops for $agent" }
    Write-Output "$agent : $($valid.Count) with descriptions / $($skills.Count) total"
}
$mentions = [Collections.Generic.List[object]]::new()
$mentions.Add(@{ name = 'Face1'; persistRef = 'ref1'; geometry = @{ diameterMm = 10 } })
$refs = [Collections.Generic.List[object]]::new()
$refs.Add(@{ name = 'test'; path = 'test/SKILL.md' })
$webLinks = [Collections.Generic.List[object]]::new()
$webLinks.Add(@{ url = 'https://github.com/solidworks-acp/sw_acp_extensions/blob/main/README.md'; shortName = 'GitHub · README.md'; title = 'GitHub · README.md' })
foreach ($embedded in $false, $true) {
    $blocks = [SolidWorksAcpAddin.Acp.AcpPromptBuilder]::BuildPromptBlocks('/test @Face1', $null, $embedded, $null, $mentions, $refs, $webLinks)
    $body = $blocks[-1].text
    if ($body -notmatch 'SKILL.md' -or $body -notmatch '/test @Face1') { throw 'Skill reference missing' }
    if ($body -notmatch '<web_links>' -or $body -notmatch 'https://github.com/solidworks-acp/sw_acp_extensions/blob/main/README.md') {
        throw 'Web link context missing or truncated'
    }
    if ($embedded) {
        if ($blocks[0].resource.text -notmatch 'ref1') { throw 'Missing resource' }
    } elseif ($body -notmatch '<solidworks_mentions>' -or $body -notmatch 'diameterMm') {
        throw 'Missing inline mention'
    }
}
$tempImages = Join-Path ([IO.Path]::GetTempPath()) ('sw-acp-images-' + [guid]::NewGuid().ToString('N'))
$png = 'iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII='
$rawImages = [Collections.Generic.List[object]]::new()
$image = [Collections.Generic.Dictionary[string,object]]::new()
$image['mimeType'] = 'image/png'
$image['data'] = 'data:image/png;base64,' + $png
$rawImages.Add($image)
try {
    $images = [SolidWorksAcpAddin.Acp.PromptImage]::SaveAll($rawImages, $tempImages)
    if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($images[0].LocalPath)) -ne $png) { throw 'Image file mismatch' }
    foreach ($native in $true, $false) {
        $blocks = [SolidWorksAcpAddin.Acp.AcpPromptBuilder]::BuildPromptBlocks('', $null, $false, $null, $null, $null, $null)
        [SolidWorksAcpAddin.Acp.AcpPromptBuilder]::AppendImages($blocks, $images, $native)
        if ($native) {
            if ($blocks[-1].type -ne 'image' -or $blocks[-1].data -ne $png -or $blocks[-1].mimeType -ne 'image/png') { throw 'Bad ACP image block' }
        } elseif ($blocks.Count -ne 1 -or !$blocks[0].text.Contains($images[0].LocalPath)) { throw 'Missing image path fallback' }
    }
    foreach ($bad in 'not base64!', '') {
        $image['data'] = $bad
        $rejected = $false
        try { [void][SolidWorksAcpAddin.Acp.PromptImage]::SaveAll($rawImages, $tempImages) } catch { $rejected = $true }
        if (!$rejected) { throw 'Invalid image accepted' }
    }
} finally {
    if ($images) { Remove-Item -LiteralPath $images[0].LocalPath }
    [IO.Directory]::Delete($tempImages)
}
$reader = [IO.StreamReader]::new($dll.GetManifestResourceStream('SolidWorksAcpAddin.UI.web.sidebar.html'))
try {
    $sidebar = $reader.ReadToEnd()
    if ($sidebar -match '__ACP_[A-Z_]+__') { throw 'Unresolved embedded placeholder' }
    if ($sidebar -notmatch 'composerImages' -or $sidebar -notmatch 'composer-img-card' -or $sidebar -notmatch 'v1\.0\.6\.0') { throw 'Image composer or version missing' }
    if ($sidebar -notmatch 'window.AcpChoices' -or $sidebar -notmatch 'choice-card') { throw 'Choices missing' }
    if ($sidebar -notmatch 'promptQueueBar' -or $sidebar -notmatch 'btnBusySendMode' -or $sidebar -notmatch 'cfgBusySendMode') {
        throw 'Busy send mode or queue UI missing from embedded sidebar'
    }
} finally { $reader.Dispose() }

# Verify AddinSettings.busySendMode persistence roundtrip and normalization
$settings = [SolidWorksAcpAddin.Config.AddinSettings]::new()
if ($settings.busySendMode -ne 'queue') { throw 'Default busySendMode must be queue' }
$settings.busySendMode = 'interrupt'
$dict = $settings.ToDictionary()
if ($dict['busySendMode'] -ne 'interrupt') { throw 'busySendMode missing in ToDictionary' }
$restored = [SolidWorksAcpAddin.Config.AddinSettings]::FromDictionary($dict)
if ($restored.busySendMode -ne 'interrupt') { throw 'busySendMode failed FromDictionary roundtrip' }
if ([SolidWorksAcpAddin.Config.AddinSettings]::NormalizeBusySendMode('unknown') -ne 'queue') {
    throw 'NormalizeBusySendMode did not fall back to queue'
}

Write-Output 'Prompt context, busySendMode settings, and embedded sidebar passed'
