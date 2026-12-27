[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Desktop', 'SDK')][string] $Target,
    [string] $TemporaryRoot = [IO.Path]::GetTempPath(),
    [switch] $CheckWaylandTabs,
    [switch] $CheckHeadlessContainer
)

$ErrorActionPreference = 'Stop'
if ($CheckHeadlessContainer) {
    if (!$IsLinux -or $Target -ne 'SDK') { throw 'CheckHeadlessContainer requires the Linux SDK target.' }
    $containerFont = @(
        '/usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf'
        '/usr/share/fonts/truetype/liberation2/LiberationSans-Regular.ttf'
    ) | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
    if (!$containerFont) { throw 'CheckHeadlessContainer requires the Liberation Sans Regular font from fonts-liberation.' }
}
$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..')).ProviderPath
$tempRoot = (Resolve-Path -LiteralPath $TemporaryRoot).ProviderPath
$work = Join-Path $tempRoot ('jalium-works-aot-' + [Guid]::NewGuid().ToString('N'))
$nugetDirectories = @{
    NUGET_PACKAGES = 'packages'
    NUGET_HTTP_CACHE_PATH = 'http-cache'
    NUGET_PLUGINS_CACHE_PATH = 'plugins-cache'
    NUGET_SCRATCH = 'nuget-scratch'
}
$previousNuGetEnvironment = @{}

function Invoke-CheckedDotNet([string[]] $Arguments) {
    & dotnet @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet $($Arguments[0]) failed with exit code $LASTEXITCODE." }
}

function Remove-VerificationOutput([string] $RelativePath = '') {
    # Only the current invocation's scratch directory and its known output locations are disposable.
    if ($RelativePath -and $RelativePath -cnotmatch '^(consumer|(build|publish)/[A-Za-z0-9][A-Za-z0-9._-]*)$') {
        throw 'Unexpected Native AOT output path.'
    }
    if (!(Test-Path -LiteralPath $work)) { return }
    $output = Get-Item -LiteralPath $work -Force
    if (!$output.PSIsContainer -or $output.Name -cnotmatch '^jalium-works-aot-[0-9a-f]{32}$' -or
        $output.FullName -ne [IO.Path]::GetFullPath($work) -or
        $output.Parent.FullName -ne [IO.Path]::TrimEndingDirectorySeparator($tempRoot) -or
        $output.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
        throw 'Unexpected Native AOT verification directory.'
    }
    if ($RelativePath) {
        foreach ($part in $RelativePath.Split('/')) {
            $child = Join-Path $output.FullName $part
            if (!(Test-Path -LiteralPath $child)) { return }
            $output = Get-Item -LiteralPath $child -Force
            if (!$output.PSIsContainer -or $output.FullName -ne [IO.Path]::GetFullPath($child) -or
                $output.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw 'Unexpected Native AOT output directory.'
            }
        }
    }
    Remove-Item -LiteralPath $output.FullName -Recurse -Force
}

function Publish-NativeApplication([string] $Project, [string] $Name, [string[]] $Properties = @(), [switch] $UnlockedRestore) {
    $publish = Join-Path $work "publish/$Name"
    $intermediate = Join-Path $work "build/$Name"
    Write-Host "Publishing $Name with Native AOT"
    $lockedMode = if ($UnlockedRestore) { '-p:RestoreLockedMode=false' } else { '-p:RestoreLockedMode=true' }
    Invoke-CheckedDotNet (@('publish', $Project, '-c', 'Release', '--disable-build-servers',
        '--artifacts-path', $intermediate, '-o', $publish, '-p:WorksNativeAot=true',
        $lockedMode, '-p:ContinuousIntegrationBuild=true') + $Properties)
    Remove-VerificationOutput "build/$Name"
    $extension = if ($IsWindows) { '.exe' } else { '' }
    $executable = Join-Path $publish "$Name$extension"
    foreach ($managed in "$Name.dll", "$Name.runtimeconfig.json", 'coreclr.dll', 'libcoreclr.so') {
        if (Test-Path -LiteralPath (Join-Path $publish $managed)) { throw "$Name has a managed runtime payload." }
    }
    if ($IsWindows) {
        $reader = [Reflection.PortableExecutable.PEReader]::new([IO.File]::OpenRead($executable))
        try {
            if ($reader.PEHeaders.CorHeader -or $reader.PEHeaders.CoffHeader.Machine -ne 'Amd64') {
                throw "Expected a native Windows x64 executable for $Name."
            }
        } finally { $reader.Dispose() }
    } else {
        $type = & file -b -- $executable
        if ($LASTEXITCODE -ne 0 -or $type -notmatch 'ELF 64-bit.*x86-64') {
            throw "Expected a native Linux x64 executable for $Name."
        }
    }
    return $executable
}

function Set-LocalPackageHashes([string] $LockPath, [hashtable] $Hashes, [string] $Version) {
    $lock = Get-Content -LiteralPath $LockPath -Raw | ConvertFrom-Json -AsHashtable
    foreach ($group in $lock.dependencies.Values) {
        foreach ($name in $group.Keys) {
            if (!$name.StartsWith('Jalium.Works.', [StringComparison]::Ordinal)) { continue }
            $package = $group[$name]
            if ($package.resolved -ne $Version -or !$Hashes.ContainsKey($name)) {
                throw "The sample lock file needs the current package version of $name."
            }
            $package.contentHash = $Hashes[$name]
        }
    }
    $lock | ConvertTo-Json -Depth 40 | Set-Content -LiteralPath $LockPath -Encoding utf8
}

Push-Location -LiteralPath $root
try {
    [void][IO.Directory]::CreateDirectory($work)
    foreach ($name in $nugetDirectories.Keys) {
        $previousNuGetEnvironment[$name] = [Environment]::GetEnvironmentVariable($name)
        [Environment]::SetEnvironmentVariable($name, (Join-Path $work $nugetDirectories[$name]))
    }

    $expectedSdk = (Get-Content -LiteralPath global.json -Raw | ConvertFrom-Json).sdk.version
    $actualSdk = & dotnet --version
    if ($LASTEXITCODE -ne 0 -or $actualSdk -ne $expectedSdk) {
        throw "Expected .NET SDK $expectedSdk and found $actualSdk."
    }
    Add-Type -AssemblyName System.Reflection.Metadata

    if ($Target -eq 'Desktop') {
        $desktopProperties = @()
        if ($IsLinux) { $desktopProperties += '-p:WorksLinuxDesktop=true', '-p:WorksVerifyWordTypography=true', '-p:WorksVerifyEditorLifetime=true' }
        $desktopProperties += '-p:WorksVerifySourcePdfPng=true', '-p:WorksVerifyDisplayRecovery=true', '-p:WorksVerifyServiceRecovery=true'
        $desktop = Publish-NativeApplication 'src/Jalium.Works.Desktop' 'Jalium.Works' $desktopProperties
        $probeOutput = Join-Path $work 'source-pdf-png.stdout'
        $probeError = Join-Path $work 'source-pdf-png.stderr'
        $probeArguments = @{
            FilePath = $desktop
            ArgumentList = '--source-pdf-png'
            RedirectStandardOutput = $probeOutput
            RedirectStandardError = $probeError
            PassThru = $true
        }
        if ($IsWindows) { $probeArguments.WindowStyle = 'Hidden' }
        $pngProbe = Start-Process @probeArguments
        try {
            if (!$pngProbe.WaitForExit(75000)) {
                $pngProbe.Kill($true)
                $pngProbe.WaitForExit()
                throw 'The native Desktop source PDF PNG check timed out.'
            }
            $evidence = Get-Content -LiteralPath $probeOutput
            $evidence | Out-Host
            if ($pngProbe.ExitCode -ne 0 -or $evidence -notcontains 'WORKS_SOURCE_PDF_PNG_OK') {
                Get-Content -LiteralPath $probeError | Out-Host
                throw 'The native Desktop source PDF PNG check failed.'
            }
        } finally { $pngProbe.Dispose() }
        & (Join-Path $PSScriptRoot 'Verify-DisplayRecovery.ps1') -Desktop $desktop -TemporaryRoot $work
        $probeHome = Join-Path $work 'service-recovery'
        [void][IO.Directory]::CreateDirectory($probeHome)
        '{"initialized":true,"recoveryEnabled":true}' | Set-Content -LiteralPath (Join-Path $probeHome 'workspace.json') -Encoding utf8
        $result = & (Join-Path $PSScriptRoot 'Invoke-DesktopProbe.ps1') -Desktop $desktop -Root $probeHome -Mode service
        $result | Out-Host
        foreach ($marker in 'WORKS_DEVICE_LOGIN_OK','WORKS_DEVICE_LIST_OK','WORKS_DEVICE_REOPEN_OK','WORKS_DEVICE_CONFIRM_OK','WORKS_DEVICE_PANEL_OK',
                'WORKS_SEARCH_FILTER_OK','WORKS_SEARCH_EXCERPTS_OK','WORKS_SEARCH_ACCESS_OK','WORKS_SEARCH_TARGETS_OK',
                'WORKS_SEARCH_WORD_REPLY_OK','WORKS_SEARCH_WORKSHEET_REPLY_OK','WORKS_SEARCH_SLIDE_REPLY_OK',
                'WORKS_TAB_OVERFLOW_OK','WORKS_SEARCH_PDF_PAGE_OK','WORKS_SEARCH_PDF_ANNOTATION_OK','WORKS_PDF_COMPACT_TOOLS_OK',
                'WORKS_SEARCH_OUTAGE_OK','WORKS_TAB_RENAME_OK','WORKS_TAB_MENU_OK','WORKS_VISIO_FIELDS_OK','WORKS_VISIO_TABLE_OK','WORKS_VISIO_REVIEW_OK','WORKS_VISIO_IMPORT_OK','WORKS_VISIO_DESKTOP_OK','WORKS_NOTES_DESKTOP_OK',
                'WORKS_NOTES_TRANSFER_UI_OK','WORKS_NOTES_AUDIO_UI_OK','WORKS_NOTES_TEXT_UI_OK','WORKS_SOURCE_PROMPT_OK','WORKS_SOURCE_REVIEW_OK',
                'WORKS_SHARED_CHECKPOINT_OK','WORKS_SHARED_OFFLINE_OK') {
            if ($result -notcontains $marker) { throw "Missing desktop recovery evidence $marker." }
        }
        if ($IsLinux) {
            if ($result -notcontains 'WORKS_VISIO_GESTURES_OK') { throw 'Missing diagram gesture verification.' }
            $profile = Join-Path $work 'desktop-profile'
            [void][IO.Directory]::CreateDirectory($profile)
            '{"initialized":true}' | Set-Content -LiteralPath (Join-Path $profile 'workspace.json') -Encoding utf8
            $probe = '
set -eu
ulimit -c 0
unset WAYLAND_DISPLAY WAYLAND_SOCKET DBUS_SESSION_BUS_ADDRESS
export NO_AT_BRIDGE=1 XDG_SESSION_TYPE=x11 JALIUM_WORKS_DATA="$3"
budget="$3/workbook-budget.xlsx"
neighbor="$3/workbook-neighbor.xlsx"
cp -- "$2" "$budget"
cp -- "$2" "$neighbor"
openbox --sm-disable >/dev/null 2>&1 &
window_manager=$!
"$1" "$budget" "$neighbor" &
application=$!
close_desktop() {
    kill "$application" "$window_manager" 2>/dev/null || true
    for attempt in $(seq 1 20); do
        if ! kill -0 "$application" 2>/dev/null && ! kill -0 "$window_manager" 2>/dev/null; then
            break
        fi
        sleep .2
    done
    kill -KILL "$application" "$window_manager" 2>/dev/null || true
    wait "$application" "$window_manager" 2>/dev/null || true
}
trap close_desktop EXIT
python3 "$4" "$application" "$3" "$budget" "$neighbor"
'
            $fixture = Join-Path $root 'eng/compatibility/fixtures/workbook-budget.xlsx'
            $tabProbe = Join-Path $PSScriptRoot 'Verify-LinuxDesktopTabs.py'
            & timeout --kill-after=5s 90s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' bash -c $probe desktop-smoke $desktop $fixture $profile $tabProbe
            if ($LASTEXITCODE -ne 0) { throw 'The native Linux desktop tab drag check failed.' }
            $wordFixture = Join-Path $root 'eng/compatibility/fixtures/word-report.docx'
            $wordProfile = Join-Path $work 'word-typography'
            [void][IO.Directory]::CreateDirectory($wordProfile)
            '{"initialized":true,"recoveryEnabled":false}' | Set-Content -LiteralPath (Join-Path $wordProfile 'workspace.json') -Encoding utf8
            $wordDocument = Join-Path $wordProfile 'word-typography.docx'
            Copy-Item -LiteralPath $wordFixture -Destination $wordDocument
            $wordProbe = '
set -eu
ulimit -c 0
unset WAYLAND_DISPLAY WAYLAND_SOCKET DBUS_SESSION_BUS_ADDRESS
export NO_AT_BRIDGE=1 XDG_SESSION_TYPE=x11 JALIUM_WINDOW_SYSTEM=x11
export JALIUM_WORKS_DATA="$2" JALIUM_WORKS_VERIFY_WORD_TYPOGRAPHY=1
exec "$1" "$3"
'
            $wordEvidence = & timeout --kill-after=8s 90s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' bash -c $wordProbe word-typography $desktop $wordProfile $wordDocument
            $wordExitCode = $LASTEXITCODE
            $wordEvidence | Out-Host
            if ($wordExitCode -ne 0 -or $wordEvidence -notcontains 'WORKS_WORD_TYPOGRAPHY_DESKTOP_OK' -or
                $wordEvidence -notcontains 'WORKS_WORD_EMPHASIS_DESKTOP_OK' -or
                $wordEvidence -notcontains 'WORKS_WORD_PHONETIC_GUIDE_DESKTOP_OK' -or
                $wordEvidence -notcontains 'WORKS_WORD_INK_DESKTOP_OK') {
                throw 'The native Linux Word typography template check failed.'
            }
            $wordTabsProbe = Join-Path $PSScriptRoot 'Verify-LinuxWordParagraphTabs.py'
            # The synthetic RandR monitor defaults to 96 DPI even when Xvfb's
            # screen is scaled. Give the private display its real size in mm.
            $wordTabsDisplay = '
set -eu
if [ "$4" = 144 ]; then
    xrandr --setmonitor Works 2880/508x1620/286+0+0 screen
fi
exec python3 "$@"
'
            foreach ($dpi in 96, 144) {
                $screen = if ($dpi -eq 96) { '1920x1080x24' } else { '2880x1620x24 -noreset' }
                $wordTabsEvidence = & timeout --kill-after=8s 75s xvfb-run --auto-servernum "--server-args=-screen 0 $screen -dpi $dpi" bash -c $wordTabsDisplay word-tabs $wordTabsProbe $desktop $work $dpi
                $wordTabsExitCode = $LASTEXITCODE
                $wordTabsEvidence | Out-Host
                if ($wordTabsExitCode -ne 0 -or !($wordTabsEvidence -like "WORD_PARAGRAPH_TABS_X11_OK $dpi DPI,*")) {
                    throw "The native Linux Word tab ruler and page caret check failed at $dpi DPI."
                }
            }
            $pdfFixture = Join-Path $root 'eng/compatibility/fixtures/pdf-searchable.pdf'
            $lifetimeProbe = '
set -eu
ulimit -c 0
unset WAYLAND_DISPLAY WAYLAND_SOCKET DBUS_SESSION_BUS_ADDRESS
export NO_AT_BRIDGE=1 XDG_SESSION_TYPE=x11 JALIUM_WINDOW_SYSTEM=x11
export JALIUM_WORKS_DATA="$2" JALIUM_WORKS_VERIFY_EDITOR_LIFETIME="$3"
exec "$1"
'
            # Each clipboard journey keeps its editors in one process. Independent journeys get a fresh profile and deadline.
            $editorSuites = [ordered]@{
                editors = @(
                    'WORKS_SDK_EDITOR_LIFETIME_DESKTOP_OK', 'WORKS_OBJECT_EDITOR_EVENTS_OK', 'WORKS_EDITOR_COMMAND_SDK_OK',
                    'WORKS_EXCEL_CUSTOM_PANEL_OK', 'WORKS_EXCEL_CUSTOM_CANCEL_OK', 'WORKS_EXCEL_CHART_BUBBLE_OK',
                    'WORKS_EXCEL_CHART_RADAR_OK', 'WORKS_EXCEL_COMBO_PANEL_OK', 'WORKS_EXCEL_TEMPLATE_PANEL_OK',
                    'WORKS_EXCEL_STACK_PANEL_OK', 'WORKS_EMBEDDED_STACK_PANEL_OK'
                )
                workspace = @(
                    'WORKS_TEMPLATE_GALLERY_OK', 'WORKS_FILE_SOURCE_DESKTOP_OK', 'WORKS_COMPATIBILITY_REVIEW_DESKTOP_OK',
                    'WORKS_LINKED_CHART_WORKBOOK_DESKTOP_OK', 'WORKS_WORD_LINKED_CHART_DESKTOP_OK'
                )
                charts = @('WORKS_CHART_CLIPBOARD_DESKTOP_OK', 'WORKS_EMBEDDED_CHART_EDIT_DESKTOP_OK')
                search = @('WORKS_EXCEL_REGEX_SEARCH_DESKTOP_OK')
                shapes = @(
                    'WORKS_SHAPE_CLIPBOARD_DESKTOP_OK', 'WORKS_NATIVE_OBJECT_APPEND_DESKTOP_OK', 'WORKS_NATIVE_SLIDE_ORDER_DESKTOP_OK',
                    'WORKS_NATIVE_SLIDE_REMOVAL_DESKTOP_OK', 'WORKS_NATIVE_SLIDE_INSERTION_DESKTOP_OK', 'WORKS_NATIVE_SLIDE_COPY_DESKTOP_OK',
                    'WORKS_NATIVE_PRESENTATION_REVIEW_DESKTOP_OK', 'WORKS_NATIVE_MODERN_PRESENTATION_REVIEW_DESKTOP_OK',
                    'WORKS_NATIVE_MODERN_REVIEW_COPY_DESKTOP_OK', 'WORKS_PRESENTATION_REVIEW_KEYBOARD_OK',
                    'WORKS_PRESENTATION_REVIEW_SEARCH_DESKTOP_OK', 'WORKS_PRESENTATION_TEXT_RANGE_DESKTOP_OK'
                )
            }
            foreach ($suite in $editorSuites.Keys) {
                $lifetimeProfile = Join-Path $work "editor-$suite"
                [void][IO.Directory]::CreateDirectory($lifetimeProfile)
                '{"initialized":true,"recoveryEnabled":false}' | Set-Content -LiteralPath (Join-Path $lifetimeProfile 'workspace.json') -Encoding utf8
                if ($suite -eq 'editors') { Copy-Item -LiteralPath $pdfFixture -Destination (Join-Path $lifetimeProfile 'lifetime.pdf') }
                & timeout --kill-after=8s 150s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' bash -c $lifetimeProbe editor-lifetime $desktop $lifetimeProfile $suite |
                    Tee-Object -Variable lifetimeEvidence | Out-Host
                $lifetimeExitCode = $LASTEXITCODE
                $missing = @($editorSuites[$suite] | Where-Object { $lifetimeEvidence -notcontains $_ })
                if ($lifetimeExitCode -ne 0 -or $missing.Count -gt 0) {
                    throw "Linux desktop suite '$suite' exited with $lifetimeExitCode. Missing evidence: $($missing -join ', ')."
                }
            }
            $commandProfile = Join-Path $work 'command-profile'
            [void][IO.Directory]::CreateDirectory($commandProfile)
            '{"initialized":true,"recoveryEnabled":false}' | Set-Content -LiteralPath (Join-Path $commandProfile 'workspace.json') -Encoding utf8
            $commandProbe = '
set -eu
ulimit -c 0
unset WAYLAND_DISPLAY WAYLAND_SOCKET DBUS_SESSION_BUS_ADDRESS
export NO_AT_BRIDGE=1 XDG_SESSION_TYPE=x11 JALIUM_WINDOW_SYSTEM=x11 JALIUM_WORKS_DATA="$2"
JALIUM_WORKS_VERIFY_COMMANDS=configure "$1"
JALIUM_WORKS_VERIFY_COMMANDS=restart "$1"
'
            $commandEvidence = & timeout --kill-after=8s 150s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -noreset -dpi 96' bash -c $commandProbe command-search $desktop $commandProfile
            $commandExitCode = $LASTEXITCODE
            $commandEvidence | Out-Host
            if ($commandExitCode -ne 0 -or $commandEvidence -notcontains 'COMMAND_SEARCH_CONFIGURE_OK' -or
                $commandEvidence -notcontains 'EXCEL_FUNCTION_COMPATIBILITY_OK' -or
                $commandEvidence -notcontains 'EXCEL_FORMULA_PARAMETER_HINT_OK' -or
                $commandEvidence -notcontains 'EXCEL_FORMULA_DIAGNOSTIC_OK' -or
                $commandEvidence -notcontains 'EXCEL_REFERENCE_INTERSECTION_OK' -or
                $commandEvidence -notcontains 'EXCEL_SOLVER_OK' -or
                $commandEvidence -notcontains 'EXCEL_ANALYSIS_OK' -or
                $commandEvidence -notcontains 'WORKS_OBJECT_REVIEW_OK' -or
                $commandEvidence -notcontains 'WORKS_ADMINISTRATION_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_PRESENTATION_PROTECTION_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_PROJECT_SCHEDULE_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_PROJECT_BOARD_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_PROJECT_PORTFOLIO_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_PROJECT_MIGRATION_DESKTOP_OK' -or
                $commandEvidence -notcontains 'WORKS_ACTIVE_TAB_RESIZE_OK' -or
                $commandEvidence -notcontains 'WORKS_TAB_EDGE_DRAG_OK' -or
                $commandEvidence -notcontains 'WORKS_READONLY_SLIDESHOW_EXIT_OK' -or
                $commandEvidence -notcontains 'COMMAND_SEARCH_RESTART_OK') {
                throw 'The native Linux command search, shortcut or Excel formula verification failed.'
            }
            $pdfSelectionProbe = Join-Path $PSScriptRoot 'Verify-LinuxPdfTextSelection.py'
            $pdfSelectionEvidence = & timeout --kill-after=5s 70s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' python3 $pdfSelectionProbe $desktop $work
            $pdfSelectionExitCode = $LASTEXITCODE
            $pdfSelectionEvidence | Out-Host
            if ($pdfSelectionExitCode -ne 0 -or !($pdfSelectionEvidence -like 'PDF_TEXT_SELECTION_X11_OK:*')) {
                throw 'The native Linux PDF text selection check failed.'
            }
            $presentationFixture = Join-Path $root 'eng/compatibility/brand-review.pptx'
            $clipboardProbe = Join-Path $PSScriptRoot 'Verify-LinuxPresentationTableClipboard.py'
            $clipboardEvidence = & timeout --kill-after=8s 125s xvfb-run --auto-servernum '--server-args=-screen 0 1920x1080x24 -dpi 96' python3 $clipboardProbe $desktop $presentationFixture $fixture $work
            $clipboardExitCode = $LASTEXITCODE
            $clipboardEvidence | Out-Host
            if ($clipboardExitCode -ne 0 -or !($clipboardEvidence -like 'PRESENTATION_TABLE_CLIPBOARD_X11_OK:*') -or
                !($clipboardEvidence -like 'SLIDE_NATIVE_TABLE_PASTE_X11_OK:*')) {
                throw 'The native Linux cross-process presentation table clipboard check failed.'
            }
            if ($CheckWaylandTabs) {
                $waylandProbe = Join-Path $PSScriptRoot 'Verify-LinuxWaylandTabs.py'
                & timeout --kill-after=7s 150s python3 $waylandProbe $desktop $fixture --temporary-root $work
                if ($LASTEXITCODE -ne 0) { throw 'The native Wayland desktop tab drag check failed.' }
            }
        }
        Write-Host 'Native AOT desktop verification passed.'
        return
    }

    $workerProject = 'src/Jalium.Works.Cli'
    $serverProject = 'src/Jalium.Works.Server'
    foreach ($project in $workerProject, $serverProject) {
        $intermediate = Join-Path $work "build/$(Split-Path -Leaf $project)"
        Invoke-CheckedDotNet @('restore', $project, '--locked-mode', '--disable-build-servers',
            '-p:WorksNativeAot=true', '-p:Configuration=Release', '-p:ContinuousIntegrationBuild=true',
            "-p:ArtifactsPath=$intermediate")
    }

    $worker = Publish-NativeApplication $workerProject 'Jalium.Works.Cli'
    $server = Publish-NativeApplication $serverProject 'Jalium.Works.Server'
    if ($CheckHeadlessContainer) {
        $container = @{
            ServerPath = $server
            WorkerPath = $worker
            OutputDirectory = $work
            FontPath = $containerFont
            Image = 'mcr.microsoft.com/dotnet/runtime-deps@sha256:f80a5cfc950fa1efdc421c53d5f7fefffb372977a8ea4c91aa8472d0f5cba6dd'
        }
        & "$PSScriptRoot/Verify-HeadlessContainer.ps1" @container
    }

    $consumer = Join-Path $work 'consumer'
    $feed = Join-Path $consumer 'artifacts/nuget'
    [void][IO.Directory]::CreateDirectory($feed)
    Copy-Item -LiteralPath global.json, Directory.Build.props -Destination $consumer
    $consumerSamples = Join-Path $consumer 'samples'
    [void][IO.Directory]::CreateDirectory($consumerSamples)
    Copy-Item -LiteralPath 'samples/NuGet.Config' -Destination $consumerSamples
    foreach ($project in 'Jalium.Works.Sdk.Headless', 'Jalium.Works.Sdk.Embedded') {
        if (!$IsWindows -and $project -eq 'Jalium.Works.Sdk.Embedded') { continue }
        $destination = Join-Path $consumerSamples $project
        [void][IO.Directory]::CreateDirectory($destination)
        Get-ChildItem -LiteralPath "samples/$project" | Where-Object { $_.Name -notin 'bin', 'obj' } |
            Copy-Item -Destination $destination -Recurse
    }
    $version = [string]([xml](Get-Content -LiteralPath Directory.Build.props -Raw)).Project.PropertyGroup[0].Version
    $hashes = @{}
    foreach ($product in 'Engine', 'Output', 'Sdk', 'Word', 'Excel', 'PowerPoint', 'Pdf', 'Notes', 'Mail', 'Project', 'Visio', 'Publisher') {
        $id = "Jalium.Works.$product"
        Invoke-CheckedDotNet @('pack', "src/$id", '-c', 'Release', '--disable-build-servers', '-o', $feed,
            '-p:RestoreLockedMode=true', '-p:ContinuousIntegrationBuild=true', "-p:ArtifactsPath=$work/build/pack")
        $hash = (Get-FileHash -LiteralPath (Join-Path $feed "$id.$version.nupkg") -Algorithm SHA512).Hash
        $hashes[$id] = [Convert]::ToBase64String([Convert]::FromHexString($hash))
    }
    Remove-VerificationOutput 'build/pack'
    & "$PSScriptRoot/Test-SdkPackageLayout.ps1" -ReleaseVersion $version -PackageDirectory $feed

    $sampleProject = Join-Path $consumer 'samples/Jalium.Works.Sdk.Headless'
    $sampleLock = if ($IsWindows) { 'packages.aot.lock.json' } else { 'packages.linux.aot.lock.json' }
    Set-LocalPackageHashes (Join-Path $sampleProject $sampleLock) $hashes $version
    $sample = Publish-NativeApplication $sampleProject 'Jalium.Works.Sdk.Headless'
    $functions = & $sample '--verify-custom-functions'
    $functionsExitCode = $LASTEXITCODE
    $functions | Out-Host
    if ($functionsExitCode -ne 0 -or $functions -notcontains 'WORKS_EXCEL_CUSTOM_FUNCTIONS_OK' -or
        $functions -notcontains 'WORKS_EXCEL_CUSTOM_GENERATION_OK') {
        throw 'The native Excel custom function check failed.'
    }
    $cacheEvidence = & $sample '--verify-render-caches'
    $cacheExitCode = $LASTEXITCODE
    $cacheEvidence | Out-Host
    if ($cacheExitCode -ne 0 -or $cacheEvidence -notcontains 'WORKS_RENDER_CACHE_OK') {
        throw 'The native rendering cache lifecycle check failed.'
    }
    if ($IsLinux) {
        $evidence = & $sample '--source-pdf-png'
        $evidence | Out-Host
        if ($LASTEXITCODE -ne 0 -or $evidence -notcontains 'WORKS_SOURCE_PDF_PNG_OK') {
            throw 'The native Linux SDK source PDF PNG check failed.'
        }
    }
    $pdf = Join-Path $work 'sdk-calculation.pdf'
    $sampleEvidence = & $sample $pdf
    $sampleExitCode = $LASTEXITCODE
    $sampleEvidence | Out-Host
    if ($sampleExitCode -ne 0 -or !(Test-Path -LiteralPath $pdf -PathType Leaf) -or
        $sampleEvidence -notcontains 'WORKS_RESOURCE_LIMITS_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_EMPHASIS_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_PHONETIC_GUIDE_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_SPEECH_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_INK_OK' -or
        $sampleEvidence -notcontains 'WORKS_MAIL_RULES_OK' -or
        $sampleEvidence -notcontains 'WORKS_MAIL_MIGRATION_OK' -or
        $sampleEvidence -notcontains 'WORKS_MAIL_SMIME_OK' -or
        $sampleEvidence -notcontains 'WORKS_CALENDAR_SCHEDULING_OK' -or
        $sampleEvidence -notcontains 'WORKS_CALENDAR_ONLINE_OK' -or
        $sampleEvidence -notcontains 'WORKS_PPT_CAPTIONS_OK' -or
        $sampleEvidence -notcontains 'WORKS_PPT_VIDEO_OK' -or
        $sampleEvidence -notcontains 'WORKS_PPT_DIAGRAM_OK' -or
        $sampleEvidence -notcontains 'WORKS_PPT_EFFECTS_OK' -or
        $sampleEvidence -notcontains 'WORKS_PRESS_PDF_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_RICH_VALUES_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_ADVANCED_CHARTS_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_EMBEDDED_OBJECTS_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_PERSONAL_VIEWS_OK' -or
        $sampleEvidence -notcontains 'WORKS_PUBLISHER_MERGE_OK' -or
        $sampleEvidence -notcontains 'WORKS_PUBLISHER_IMPORT_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_PRINT_SCOPE_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_BUBBLE_RADAR_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_COMBO_AXES_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_TEMPLATE_TABLE_OK' -or
        $sampleEvidence -notcontains 'WORKS_COMPATIBILITY_REVIEW_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_LINKED_CHART_WORKBOOK_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_LINKED_CHART_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_CHART_CLIPBOARD_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_SHAPE_CLIPBOARD_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_OBJECT_APPEND_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_EMBEDDED_CHART_EDIT_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_SLIDE_ORDER_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_SLIDE_REMOVAL_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_SLIDE_INSERTION_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_SLIDE_COPY_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_PRESENTATION_REVIEW_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_MODERN_PRESENTATION_REVIEW_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_NATIVE_MODERN_REVIEW_COPY_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_PRESENTATION_REVIEW_SEARCH_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_PRESENTATION_TEXT_RANGE_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_FILE_SOURCE_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_TEMPLATE_LIBRARY_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_STACK_OK' -or
        $sampleEvidence -notcontains 'WORKS_DOCUMENT_OBJECTS_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_SORT_PREFLIGHT_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_EAST_ASIAN_TYPOGRAPHY_OK' -or
        $sampleEvidence -notcontains 'WORKS_WORD_PARAGRAPH_TABS_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_TEXT_FORMULAS_OK' -or
        $sampleEvidence -notcontains 'WORKS_EXCEL_REGEX_SEARCH_SDK_OK' -or
        $sampleEvidence -notcontains 'WORKS_PDF_TEXT_SELECTION_OK' -or
        $sampleEvidence -notcontains 'WORKS_PDF_TEXT_INDEX_OK' -or
        $sampleEvidence -notcontains 'WORKS_PRESENTATION_TABLE_CLIPBOARD_OK' -or
        $sampleEvidence -notcontains 'WORKS_SHEET_TO_SLIDE_TABLE_OK' -or
        $sampleEvidence -notcontains 'WORKS_SLIDE_NATIVE_TABLE_PASTE_OK') { throw 'The headless SDK verification failed.' }

    $linkEvidence = & $sample '--excel-external-link-sample' (Join-Path $work 'source-policy')
    $linkExitCode = $LASTEXITCODE
    $linkEvidence | Out-Host
    if ($linkExitCode -ne 0 -or $linkEvidence -notcontains 'WORKS_SOURCE_POLICY_SDK_OK' -or
        $linkEvidence -notcontains 'EXCEL_EXTERNAL_LINK_OK') { throw 'The native workbook source policy check failed.' }

    $projectEvidence = & $sample '--verify-project-schedule'
    $projectExitCode = $LASTEXITCODE
    $projectEvidence | Out-Host
    if ($projectExitCode -ne 0 -or $projectEvidence -notcontains 'WORKS_PROJECT_SCHEDULE_OK' -or
        $projectEvidence -notcontains 'WORKS_PROJECT_BOARD_OK' -or
        $projectEvidence -notcontains 'WORKS_PROJECT_MIGRATION_OK') {
        throw 'The native Project schedule verification failed.'
    }
    $notesEvidence = & $sample '--notes-workspace-sample' (Join-Path $work 'notes')
    $notesExitCode = $LASTEXITCODE
    $notesEvidence | Out-Host
    if ($notesExitCode -ne 0 -or $notesEvidence -notcontains 'NOTES_WORKSPACE_OK' -or
        $notesEvidence -notcontains 'WORKS_NOTES_RECOVERY_OK' -or $notesEvidence -notcontains 'WORKS_NOTES_EXCHANGE_OK' -or
        $notesEvidence -notcontains 'WORKS_NOTES_SYNC_OK' -or
        $notesEvidence -notcontains 'WORKS_NOTES_AUDIO_OK' -or
        $notesEvidence -notcontains 'WORKS_NOTES_TEXT_OK') {
        throw 'The native notes verification failed.'
    }

    $diagramEvidence = & $sample '--verify-diagram'
    $diagramExitCode = $LASTEXITCODE
    $diagramEvidence | Out-Host
    if ($diagramExitCode -ne 0 -or $diagramEvidence -notcontains 'WORKS_VISIO_SDK_OK') {
        throw 'The native diagram SDK verification failed.'
    }
    $showEvidence = & $sample '--verify-presentation-protection'
    $showExitCode = $LASTEXITCODE
    $showEvidence | Out-Host
    if ($showExitCode -ne 0 -or $showEvidence -notcontains 'WORKS_PRESENTATION_PROTECTION_OK') {
        throw 'The native PowerPoint protection verification failed.'
    }

    $wordEditingEvidence = & $sample '--word-editing-protection-sample' (Join-Path $work 'word-editing-protection')
    $wordEditingExitCode = $LASTEXITCODE
    $wordEditingEvidence | Out-Host
    if ($wordEditingExitCode -ne 0 -or $wordEditingEvidence -notcontains 'WORKS_WORD_EDIT_PREFLIGHT_OK') {
        throw 'The native Word edit preflight verification failed.'
    }

    if ($IsWindows) {
        $embeddedProject = Join-Path $consumer 'samples/Jalium.Works.Sdk.Embedded'
        Set-LocalPackageHashes (Join-Path $embeddedProject 'packages.aot.lock.json') $hashes $version
        $null = Publish-NativeApplication $embeddedProject 'Jalium.Works.Sdk.Embedded'
        Remove-VerificationOutput 'publish/Jalium.Works.Sdk.Embedded'
    }
    Remove-VerificationOutput 'consumer'

    & "$PSScriptRoot/Verify-ServiceSessions.ps1" -ServerPath $server -WorkerPath $worker -SdkSamplePath $sample -OutputDirectory $work
    & "$PSScriptRoot/Verify-Service.ps1" -ServerPath $server -WorkerPath $worker -SdkSamplePath $sample -OutputDirectory $work
    & "$PSScriptRoot/Verify-DocumentSearch.ps1" -ServerPath $server -WorkerPath $worker -OutputDirectory $work
    Remove-VerificationOutput 'publish/Jalium.Works.Sdk.Headless'
    & "$PSScriptRoot/Verify-ServiceQueue.ps1" -ServerPath $server -WorkerPath $worker -OutputDirectory $work
    & "$PSScriptRoot/Verify-JobResourceQuotas.ps1" -ServerPath $server -WorkerPath $worker -OutputDirectory $work
    $sharedLinks = Publish-NativeApplication 'eng/acceptance/SharedLinks' 'SharedLinks' @('-p:PublishAot=true') -UnlockedRestore
    & "$PSScriptRoot/Verify-ServiceAccessLinks.ps1" -ServerPath $server -WorkerPath $worker -ProbePath $sharedLinks -OutputDirectory $work -RequireNative -PdfPreviewOnly
    Write-Host 'Native AOT SDK and service verification passed.'
} finally {
    Pop-Location
    foreach ($name in $previousNuGetEnvironment.Keys) {
        Set-Item -LiteralPath "Env:$name" -Value $previousNuGetEnvironment[$name]
    }

    Remove-VerificationOutput
}
