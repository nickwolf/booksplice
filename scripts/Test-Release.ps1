[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$ArchivePath,

    [Parameter(Mandatory = $true)]
    [string]$ChecksumPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReleaseOwnedDirectory.ps1')

function Get-UiaTexts([System.Windows.Automation.AutomationElement]$Root) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)
    @($Root.FindAll([System.Windows.Automation.TreeScope]::Descendants, $condition) | ForEach-Object { $_.Current.Name } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
}

function Find-UiaById([System.Windows.Automation.AutomationElement]$Root, [string]$AutomationId) {
    $condition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $AutomationId)
    $Root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $condition)
}

function Wait-GuiCondition {
    param(
        [Parameter(Mandatory = $true)][string]$What,
        [Parameter(Mandatory = $true)][scriptblock]$Condition,
        [Parameter(Mandatory = $true)][scriptblock]$Describe,
        [Parameter(Mandatory = $true)][System.Diagnostics.Process]$Process,
        [int]$Seconds = 120
    )
    $deadline = [DateTime]::UtcNow.AddSeconds($Seconds)
    while ($true) {
        $Process.Refresh()
        if ($Process.HasExited) { throw "Packaged GUI exited with code $($Process.ExitCode) while waiting for $What." }
        $found = & $Condition
        if ($found) { return $found }
        if ([DateTime]::UtcNow -ge $deadline) {
            throw "Timed out after $Seconds seconds waiting for $What. UI Automation saw: $(& $Describe)"
        }
        Start-Sleep -Milliseconds 250
    }
}

function Assert-PackagedOutput {
    param(
        [Parameter(Mandatory = $true)][string]$Label,
        [Parameter(Mandatory = $true)][string]$OutputDirectory,
        [Parameter(Mandatory = $true)][int]$ExpectedChapters,
        [Parameter(Mandatory = $true)][string]$AuditDirectory,
        [Parameter(Mandatory = $true)][string]$FfmpegPath,
        [Parameter(Mandatory = $true)][string]$FfprobePath,
        [Parameter(Mandatory = $true)][string]$DecodedPath
    )
    $result = @(Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.m4b' -File)
    if ($result.Count -ne 1) { throw "Expected one $Label conversion output, found $($result.Count)." }
    & $FfmpegPath -hide_banner -loglevel error -nostdin -i $result[0].FullName -map '0:a:0' -vn -sn -dn -f f32le -acodec pcm_f32le $DecodedPath
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $DecodedPath -PathType Leaf) -or (Get-Item -LiteralPath $DecodedPath).Length -eq 0) {
        throw "Packaged media tool could not produce decoded f32 audio for $Label output."
    }
    $probeJson = & $FfprobePath -v error -show_streams -show_chapters -of json $result[0].FullName | Out-String
    if ($LASTEXITCODE -ne 0) { throw "$Label output could not be probed." }
    $probe = $probeJson | ConvertFrom-Json
    if (@($probe.streams | Where-Object codec_type -eq 'audio').Count -ne 1) { throw "$Label output has an invalid audio stream count." }
    if (@($probe.chapters).Count -ne $ExpectedChapters) { throw "$Label output has $(@($probe.chapters).Count) chapters, expected $ExpectedChapters." }
    if (@(Get-ChildItem -LiteralPath $AuditDirectory -Filter '*.json' -File).Count -ne 1) {
        throw "$Label conversion did not write its audit record."
    }
}

$resolvedArchive = [IO.Path]::GetFullPath($ArchivePath)
$resolvedChecksum = [IO.Path]::GetFullPath($ChecksumPath)
if (-not (Test-Path -LiteralPath $resolvedArchive -PathType Leaf)) { throw 'Release archive was not found.' }
if (-not (Test-Path -LiteralPath $resolvedChecksum -PathType Leaf)) { throw 'Release checksum was not found.' }

$expectedHash = ((Get-Content -LiteralPath $resolvedChecksum -Raw).Trim() -split '\s+')[0]
$actualHash = (Get-FileHash -LiteralPath $resolvedArchive -Algorithm SHA256).Hash.ToLowerInvariant()
if (-not [string]::Equals($expectedHash, $actualHash, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Release checksum mismatch. Expected '$expectedHash', received '$actualHash'."
}

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName UIAutomationClient
$inspection = [IO.Compression.ZipFile]::OpenRead($resolvedArchive)
try {
    foreach ($entry in $inspection.Entries) {
        $name = $entry.FullName.Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($name) -or $name.StartsWith('/') -or $name -match '(^|/)\.\.(/|$)' -or $name.Contains(':')) {
            throw "Release archive contains an unsafe entry '$name'."
        }
    }
}
finally { $inspection.Dispose() }

$ownedTestRoot = New-ReleaseOwnedDirectory ([IO.Path]::GetTempPath()) "booksplice-release-$([guid]::NewGuid().ToString('N'))"
$testRoot = $ownedTestRoot.Path
try {
    Expand-Archive -LiteralPath $resolvedArchive -DestinationPath $testRoot
    $required = @(
        'BookSplice.Gui.exe', 'BookSplice.Launcher.exe', 'booksplice.exe', 'LICENSE', 'README.md', 'THIRD-PARTY-NOTICES.md', 'VERSION.txt',
        'licenses\FFmpeg-LICENSE.txt', 'licenses\FFmpeg-components.md', 'licenses\LGPL-2.1.txt', 'licenses\zlib-LICENSE.txt',
        'tools\ffmpeg\ffmpeg.exe', 'tools\ffmpeg\ffprobe.exe', 'sources\manifest.json', 'sources\BUILDING.md', 'sources\Dockerfile', 'sources\build-minimal.sh', 'sources\Build-MediaTools.ps1', 'sources\ffmpeg-946fcce07b.tar.gz', 'sources\zlib-v1.3.2.tar.gz'
    )
    foreach ($relativePath in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $testRoot $relativePath) -PathType Leaf)) {
            throw "Release archive is missing '$relativePath'."
        }
    }
    $versionText = Get-Content -LiteralPath (Join-Path $testRoot 'VERSION.txt') -Raw
    $licenseMatch = [regex]::Match($versionText, '(?m)^Media license SHA-256: ([0-9a-f]{64})\r?$')
    if (-not $licenseMatch.Success) { throw 'Release version manifest does not contain the media license SHA-256.' }
    $licenseHash = (Get-FileHash -LiteralPath (Join-Path $testRoot 'licenses\FFmpeg-LICENSE.txt') -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($licenseHash -ne $licenseMatch.Groups[1].Value) { throw 'Bundled FFmpeg license checksum mismatch.' }
    if ($versionText -notmatch '(?m)^Build flavor: (Test|Release)\r?$') { throw 'Release version manifest does not state its build flavor.' }
    $sourceManifest = Get-Content -LiteralPath (Join-Path $testRoot 'sources\manifest.json') -Raw | ConvertFrom-Json
    foreach ($source in @($sourceManifest.sourceArchives)) {
        $sourcePath = Join-Path (Join-Path $testRoot 'sources') ([string]$source.fileName)
        if ((Get-FileHash -LiteralPath $sourcePath -Algorithm SHA256).Hash.ToLowerInvariant() -cne [string]$source.sha256) {
            throw "Bundled source archive checksum mismatch: $($source.fileName)"
        }
    }
    foreach ($tool in @('ffmpeg.exe', 'ffprobe.exe')) {
        $expected = if ($tool -eq 'ffmpeg.exe') { [string]$sourceManifest.ffmpegSha256 } else { [string]$sourceManifest.ffprobeSha256 }
        if ((Get-FileHash -LiteralPath (Join-Path $testRoot "tools\ffmpeg\$tool") -Algorithm SHA256).Hash.ToLowerInvariant() -cne $expected) {
            throw "Bundled media tool checksum mismatch: $tool"
        }
    }
    if ((Get-FileHash -LiteralPath (Join-Path $testRoot 'licenses\zlib-LICENSE.txt') -Algorithm SHA256).Hash.ToLowerInvariant() -cne [string]$sourceManifest.zlibLicenseSha256) {
        throw 'Bundled zlib license checksum mismatch.'
    }
    $releaseReadme = Get-Content -LiteralPath (Join-Path $testRoot 'README.md') -Raw
    if ($releaseReadme.Contains('{{VERSION}}')) { throw 'Release README contains an unresolved version placeholder.' }
    if (@(Get-ChildItem -LiteralPath $testRoot -Filter '*.pdb' -File -Recurse).Count -ne 0) {
        throw 'Release archive contains debug symbols.'
    }

    $cli = Join-Path $testRoot 'booksplice.exe'
    $ffmpeg = Join-Path $testRoot 'tools\ffmpeg\ffmpeg.exe'
    $ffprobe = Join-Path $testRoot 'tools\ffmpeg\ffprobe.exe'
    $help = & $cli --help 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or $help -notmatch 'booksplice <source>') { throw 'Packaged CLI help failed.' }

    $source = Join-Path $testRoot 'generated-source.m4a'
    $output = New-Item -ItemType Directory -Path (Join-Path $testRoot 'output')
    $localData = Join-Path $testRoot 'local-data'
    & $ffmpeg -hide_banner -loglevel error -f lavfi -i 'sine=frequency=440:duration=2' -metadata album=ReleaseSmoke -metadata artist=BookSplice -c:a aac -y $source
    if ($LASTEXITCODE -ne 0) { throw 'Could not create the release smoke-test source.' }
    $sourceHash = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash
    $priorLocalData = $env:BOOKSPLICE_LOCAL_APP_DATA
    $priorMediaTools = $env:BOOKSPLICE_FFMPEG_DIR
    try {
        $env:BOOKSPLICE_LOCAL_APP_DATA = $localData
        Remove-Item Env:BOOKSPLICE_FFMPEG_DIR -ErrorAction SilentlyContinue

        $settingsDirectory = New-Item -ItemType Directory -Path (Join-Path $localData 'BookSplice')
        $settings = [ordered]@{
            schemaVersion = 1
            outputDirectory = $output.FullName
            qualityProfileId = 'high-quality'
            channelPolicy = 'PreserveSourceChannels'
            createChapters = $true
            conversionJobs = $null
            collisionPolicy = 'AvoidCollision'
            metadataProfileId = 'GenericMp4'
            validationLevel = 'Full'
            logLevel = 'Information'
        } | ConvertTo-Json
        [IO.File]::WriteAllText(
            (Join-Path $settingsDirectory.FullName 'settings.json'),
            $settings,
            [Text.UTF8Encoding]::new($false))

        & $cli $source --output $output.FullName --validation full --metadata-profile GenericMp4
        if ($LASTEXITCODE -ne 0) { throw "Packaged CLI conversion failed with exit code $LASTEXITCODE." }
    }
    finally {
        if ($null -eq $priorLocalData) { Remove-Item Env:BOOKSPLICE_LOCAL_APP_DATA -ErrorAction SilentlyContinue }
        else { $env:BOOKSPLICE_LOCAL_APP_DATA = $priorLocalData }
        if ($null -eq $priorMediaTools) { Remove-Item Env:BOOKSPLICE_FFMPEG_DIR -ErrorAction SilentlyContinue }
        else { $env:BOOKSPLICE_FFMPEG_DIR = $priorMediaTools }
    }
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $sourceHash) { throw 'Packaged conversion changed its source file.' }
    Assert-PackagedOutput -Label 'Packaged CLI' -OutputDirectory $output.FullName -ExpectedChapters 1 -AuditDirectory (Join-Path $localData 'BookSplice\logs') `
        -FfmpegPath $ffmpeg -FfprobePath $ffprobe -DecodedPath (Join-Path $testRoot 'decoded.f32le')

    $trackCount = 3
    $bookDirectory = New-Item -ItemType Directory -Path (Join-Path $testRoot 'gui-book')
    $trackFiles = @(foreach ($index in 1..$trackCount) {
        $track = Join-Path $bookDirectory.FullName ('Track {0:D2}.m4a' -f $index)
        & $ffmpeg -hide_banner -loglevel error -f lavfi -i "sine=frequency=$(330 + 110 * $index):duration=2" -metadata album=GuiSmoke -metadata artist=BookSplice -metadata "track=$index" -c:a aac -y $track
        if ($LASTEXITCODE -ne 0) { throw "Could not create GUI smoke-test track $index." }
        $track
    })
    $trackHashes = @($trackFiles | ForEach-Object { (Get-FileHash -LiteralPath $_ -Algorithm SHA256).Hash })
    $guiOutput = New-Item -ItemType Directory -Path (Join-Path $testRoot 'gui-output')
    $guiData = Join-Path $testRoot 'gui-data'
    $guiSettingsDirectory = New-Item -ItemType Directory -Path (Join-Path $guiData 'BookSplice')
    $utf8 = [Text.UTF8Encoding]::new($false)
    [IO.File]::WriteAllText((Join-Path $guiSettingsDirectory.FullName 'settings.json'), ([ordered]@{
        schemaVersion = 1
        outputDirectory = $guiOutput.FullName
        qualityProfileId = 'high-quality'
        channelPolicy = 'PreserveSourceChannels'
        createChapters = $true
        conversionJobs = $null
        collisionPolicy = 'AvoidCollision'
        metadataProfileId = 'GenericMp4'
        validationLevel = 'Full'
        logLevel = 'Information'
    } | ConvertTo-Json), $utf8)
    # The GUI restores its queue from queue.json, so the native folder picker is never needed.
    [IO.File]::WriteAllText((Join-Path $guiSettingsDirectory.FullName 'queue.json'), ([ordered]@{
        schemaVersion = 1
        savedUtc = [DateTime]::UtcNow.ToString('o')
        items = @([ordered]@{
            source = $bookDirectory.FullName
            settings = [ordered]@{
                outputDirectory = $guiOutput.FullName
                qualityProfileId = 'high-quality'
                channelPolicy = 'preserveSourceChannels'
                createChapters = $true
                collisionPolicy = 'avoidCollision'
                metadataProfileId = 'GenericMp4'
                validationLevel = 'full'
                outputTemplate = '{title}'
            }
        })
    } | ConvertTo-Json -Depth 6), $utf8)

    $priorLocalData = $env:BOOKSPLICE_LOCAL_APP_DATA
    $priorMediaTools = $env:BOOKSPLICE_FFMPEG_DIR
    try {
        $env:BOOKSPLICE_LOCAL_APP_DATA = $guiData
        Remove-Item Env:BOOKSPLICE_FFMPEG_DIR -ErrorAction SilentlyContinue
        $guiProcess = Start-Process -FilePath (Join-Path $testRoot 'BookSplice.Gui.exe') -PassThru
        try {
            $window = $null
            $describeWindow = {
                $texts = if ($null -ne $window) { @(Get-UiaTexts $window) } else { @() }
                if ($texts.Count -eq 0) { "main window title '$($guiProcess.MainWindowTitle)', no text elements" } else { ($texts | Select-Object -First 25) -join ' | ' }
            }
            Wait-GuiCondition -What 'the packaged GUI main window' -Process $guiProcess -Seconds 30 -Describe $describeWindow -Condition {
                $guiProcess.MainWindowTitle -eq 'BookSplice' -and $guiProcess.MainWindowHandle -ne [IntPtr]::Zero
            } | Out-Null
            $window = [System.Windows.Automation.AutomationElement]::FromHandle($guiProcess.MainWindowHandle)
            if ($null -eq $window -or $window.Current.AutomationId -ne 'BookSpliceMainWindow') {
                throw 'Packaged GUI opened an unexpected window instead of the BookSplice main window.'
            }

            $queue = Wait-GuiCondition -What 'the audiobook queue' -Process $guiProcess -Seconds 30 -Describe $describeWindow -Condition { Find-UiaById $window 'Queue' }
            $listItemCondition = [System.Windows.Automation.PropertyCondition]::new([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::ListItem)
            $bookRow = Wait-GuiCondition -What 'the restored book to appear in the queue' -Process $guiProcess -Seconds 30 -Describe $describeWindow -Condition {
                $queue.FindFirst([System.Windows.Automation.TreeScope]::Children, $listItemCondition)
            }
            $rowText = { (@(Get-UiaTexts $bookRow) -join ' | ') }
            $failureText = '(?i)fail|invalid|cancel|interrupt|needs review|choose a profile|fix chapters'
            $describeRow = { "queue row [$(& $rowText)]; window [$(& $describeWindow)]" }
            $bookRow.GetCurrentPattern([System.Windows.Automation.SelectionItemPattern]::Pattern).Select()

            $convertButton = Wait-GuiCondition -What 'the restored book to be analyzed and ready to convert' -Process $guiProcess -Seconds 120 -Describe $describeRow -Condition {
                if ((& $rowText) -match $failureText) { throw "The restored book did not become ready. UI Automation saw: $(& $describeRow)" }
                $button = Find-UiaById $window 'ConvertSelectedButton'
                if ($null -ne $button -and $button.Current.IsEnabled -and -not $button.Current.IsOffscreen) { $button }
            }
            $convertButton.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()

            Wait-GuiCondition -What 'the GUI conversion to report success' -Process $guiProcess -Seconds 120 -Describe $describeRow -Condition {
                $text = & $rowText
                if ($text -match $failureText) { throw "The GUI conversion did not succeed. UI Automation saw: $(& $describeRow)" }
                $text -match 'Conversion complete'
            } | Out-Null

            $guiProcess.Refresh()
            if (-not $guiProcess.CloseMainWindow()) { throw 'Packaged GUI main window did not accept a close request.' }
            if (-not $guiProcess.WaitForExit(10000)) { throw 'Packaged GUI did not exit normally after its main window closed.' }
            if ($guiProcess.ExitCode -ne 0) { throw "Packaged GUI exited with code $($guiProcess.ExitCode)." }
        }
        finally {
            if (-not $guiProcess.HasExited) {
                Stop-Process -Id $guiProcess.Id -Force
                $guiProcess.WaitForExit()
            }
            $guiProcess.Dispose()
        }
    }
    finally {
        if ($null -eq $priorLocalData) { Remove-Item Env:BOOKSPLICE_LOCAL_APP_DATA -ErrorAction SilentlyContinue }
        else { $env:BOOKSPLICE_LOCAL_APP_DATA = $priorLocalData }
        if ($null -eq $priorMediaTools) { Remove-Item Env:BOOKSPLICE_FFMPEG_DIR -ErrorAction SilentlyContinue }
        else { $env:BOOKSPLICE_FFMPEG_DIR = $priorMediaTools }
    }
    for ($index = 0; $index -lt $trackCount; $index++) {
        if ((Get-FileHash -LiteralPath $trackFiles[$index] -Algorithm SHA256).Hash -ne $trackHashes[$index]) { throw 'Packaged GUI conversion changed a source file.' }
    }
    Assert-PackagedOutput -Label 'Packaged GUI' -OutputDirectory $guiOutput.FullName -ExpectedChapters $trackCount -AuditDirectory (Join-Path $guiData 'BookSplice\logs') `
        -FfmpegPath $ffmpeg -FfprobePath $ffprobe -DecodedPath (Join-Path $testRoot 'gui-decoded.f32le')
}
finally {
    Remove-ReleaseOwnedDirectory $ownedTestRoot
}

[pscustomobject]@{ ArchivePath = $resolvedArchive; Sha256 = $actualHash; SmokeTest = 'passed' }
