[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Harness,
    [string] $CliBinary,
    [string] $DesktopBinary,
    [ValidateRange(5,100)][int] $Iterations = 20,
    [ValidateRange(2,30)][int] $StartupRuns = 5,
    [ValidateRange(1,16)][int] $Concurrency = 4,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$Harness = (Resolve-Path -LiteralPath $Harness).Path
if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('artifacts/performance-' + [Guid]::NewGuid().ToString('N').Substring(0,8))
}
$run = New-Item -ItemType Directory -Path $OutputDirectory
$method = Join-Path $PSScriptRoot 'performance'

function Start-Executable([string] $binary, [string[]] $arguments) {
    if ($binary.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) { & dotnet $binary @arguments }
    else { & $binary @arguments }
    if ($LASTEXITCODE -ne 0) { throw "Performance executable exited with code $LASTEXITCODE." }
}

function Get-Identity([string] $path) {
    $file = Get-Item -LiteralPath $path
    [ordered]@{ name = $file.Name; productVersion = $file.VersionInfo.ProductVersion; sha256 = (Get-FileHash -LiteralPath $path).Hash }
}

function Summarize([double[]] $timings, [long[]] $allocations = @()) {
    $ordered = @($timings | Sort-Object)
    if (!$ordered.Count) { throw 'A benchmark series did not produce observations.' }
    $stats = [ordered]@{
        samples = $ordered.Count
        minMs = [Math]::Round($ordered[0], 3)
        p50Ms = [Math]::Round($ordered[[int][Math]::Ceiling($ordered.Count * .50) - 1], 3)
        p95Ms = [Math]::Round($ordered[[int][Math]::Ceiling($ordered.Count * .95) - 1], 3)
        maxMs = [Math]::Round($ordered[-1], 3)
    }
    if ($allocations.Count) { $stats.meanManagedAllocatedBytes = [long](($allocations | Measure-Object -Average).Average) }
    $stats
}

function Measure-FontFiles {
    if ($IsWindows) {
        foreach ($name in 'segoeui.ttf','segoeuib.ttf','msyh.ttc','msyhbd.ttc') {
            $path = Join-Path $env:WINDIR "Fonts/$name"
            if (Test-Path -LiteralPath $path -PathType Leaf) { Get-Identity $path }
        }
    } elseif (Get-Command fc-match -ErrorAction SilentlyContinue) {
        foreach ($pattern in 'Segoe UI:lang=en','Segoe UI:lang=zh-cn') {
            $file = & fc-match -f '%{file}' $pattern
            if ($file -and (Test-Path -LiteralPath $file -PathType Leaf)) {
                $identity = Get-Identity $file
                $identity.request = $pattern
                $identity
            }
        }
    }
}

$clockStartedAt = [DateTimeOffset]::UtcNow
Start-Executable $Harness @($run.FullName, [string]$Iterations, [string]$Concurrency)
$raw = Get-Content -LiteralPath (Join-Path $run.FullName 'harness.json') -Raw | ConvertFrom-Json
foreach ($fixture in $raw.fixtures) {
    if ((Get-FileHash -LiteralPath $fixture.path).Hash -ne $fixture.sha256) { throw "Fixture $($fixture.name) changed after generation." }
}
$sdk = [ordered]@{
    identity = Get-Identity $Harness
    version = $raw.productVersion
    runtime = $raw.runtime
    peakWorkingSetBytes = $raw.peakWorkingSetBytes
    warmupsPerSeries = $raw.warmups
    measurements = @(foreach ($series in $raw.series) {
        [ordered]@{ id = $series.id; fixture = $series.fixture; cache = $series.cache; concurrency = $series.concurrency;
            summary = Summarize $series.observations.milliseconds $series.observations.allocatedBytes }
    })
}

$cli = [ordered]@{ status = 'not-run'; reason = 'CLI binary not supplied' }
if ($CliBinary) {
    $CliBinary = (Resolve-Path -LiteralPath $CliBinary).Path
    $page = $raw.fixtures | Where-Object name -eq 'word-page.jwork'
    $timings = [Collections.Generic.List[double]]::new()
    $hash = $null
    for ($trial = 0; $trial -lt $StartupRuns; $trial++) {
        $png = Join-Path $run.FullName "word-first-page-$trial.png"
        $start = [Diagnostics.Stopwatch]::GetTimestamp()
        $response = @(Start-Executable $CliBinary @('render-png', $page.path, $png, '--page', '1', '--dpi', '96'))
        $elapsed = [Diagnostics.Stopwatch]::GetElapsedTime($start).TotalMilliseconds
        $receipt = ($response -join "`n") | ConvertFrom-Json
        if ($receipt.image.pageNumber -ne 1 -or $receipt.image.pixelWidth -ne 794 -or $receipt.image.pixelHeight -ne 1123) {
            throw 'The CLI did not render the expected first page.'
        }
        $current = (Get-FileHash -LiteralPath $png).Hash
        $hash ??= $current
        if ($current -ne $hash) { throw 'Cold worker runs produced different PNG bytes.' }
        $timings.Add($elapsed)
    }
    $cli = [ordered]@{ status = 'measured'; id = 'word-first-png-in-fresh-cli-process'; identity = Get-Identity $CliBinary;
        fixture = $page.name; renderedImageSha256 = $hash; cache = 'new-process'; concurrency = 1;
        observationsMs = $timings.ToArray(); summary = Summarize $timings.ToArray() }
}

$desktop = [ordered]@{ status = 'not-run'; reason = 'Windows desktop binary not supplied' }
if ($DesktopBinary) {
    if (!$IsWindows) { throw 'The desktop workload runs on Windows.' }
    $DesktopBinary = (Resolve-Path -LiteralPath $DesktopBinary).Path
    $results = @(foreach ($fixture in ($raw.fixtures | Where-Object logicalRows -gt 0)) {
        $result = & (Join-Path $method 'Measure-Desktop.ps1') -Binary $DesktopBinary -Fixture $fixture `
            -OutputDirectory $run.FullName -StartupRuns $StartupRuns -Iterations $Iterations
        [ordered]@{
            fixture = $result.fixture
            peakWorkingSetBytes = $result.peakWorkingSetBytes
            coreClrLoaded = $result.coreClrLoaded
            firstScreen = Summarize $result.firstScreenMilliseconds
            inputToDependentValue = Summarize $result.inputToFormulaMilliseconds
            scrollIntoView = if ($result.scrollIntoViewMilliseconds.Count) { Summarize $result.scrollIntoViewMilliseconds }
                else { [ordered]@{ status = 'not-run'; reason = 'The desktop build provides no invokable address command' } }
            observations = $result
        }
    })
    $desktop = [ordered]@{ status = 'measured'; identity = Get-Identity $DesktopBinary; concurrency = 1; results = $results }
}

$cpu = $null
$memory = $null
$display = $null
if ($IsWindows) {
    $cpu = @((Get-CimInstance Win32_Processor) | Select-Object Name, NumberOfCores, NumberOfLogicalProcessors, MaxClockSpeed)
    $memory = (Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory
    $display = @((Get-CimInstance Win32_VideoController) | Select-Object Name, DriverVersion, CurrentHorizontalResolution, CurrentVerticalResolution)
} elseif ($IsLinux) {
    $cpu = (Select-String -LiteralPath '/proc/cpuinfo' -Pattern '^model name\s*:\s*(.+)$' | Select-Object -First 1).Matches.Groups[1].Value
    $memoryMatch = (Select-String -LiteralPath '/proc/meminfo' -Pattern '^MemTotal:\s+(\d+) kB$' | Select-Object -First 1).Matches
    if ($memoryMatch) { $memory = [long]$memoryMatch.Groups[1].Value * 1024 }
}

$report = [ordered]@{
    schema = 1
    startedUtc = $clockStartedAt.ToString('o')
    environment = [ordered]@{ platform = $raw.platform; architecture = $raw.architecture; processor = $cpu;
        logicalCpus = $raw.logicalCpus; physicalMemoryBytes = $memory; displayAdapters = $display; culture = (Get-Culture).Name;
        timeZone = [TimeZoneInfo]::Local.Id; fontFiles = @(Measure-FontFiles); stopwatchFrequency = $raw.stopwatchFrequency }
    policy = [ordered]@{ percentile = 'nearest-rank'; freshProcess = 'new process, operating system file cache retained';
        desktopProfile = 'fresh owned profile per startup'; sdkLifecycle = 'one process, warmups excluded from samples';
        isolation = 'local workstation, load from other processes is uncontrolled' }
    fixtures = $raw.fixtures
    sdk = $sdk
    cli = $cli
    windowsDesktop = $desktop
    notRun = @('Physical printer driver', 'PowerPoint and PDF editor interaction', 'Windows Arm64', 'Linux desktop')
    methods = @((Get-Identity $PSCommandPath); Get-ChildItem -LiteralPath $method -File | Where-Object Extension -in '.cs','.ps1','.csproj' |
        ForEach-Object { Get-Identity $_.FullName })
}
$path = Join-Path $run.FullName 'performance.json'
$report | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $path -Encoding utf8
$path
