[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [Parameter(Mandatory)][string] $FontPath,
    [string] $Image = 'mcr.microsoft.com/dotnet/runtime-deps:10.0-noble-amd64'
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false

if (!$IsLinux -or [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'The headless container verification requires a Linux x64 runner.'
}

function Invoke-CheckedDocker([string[]] $DockerArguments) {
    & docker @DockerArguments
    if ($LASTEXITCODE -ne 0) { throw "docker $($DockerArguments[0]) failed with exit code $LASTEXITCODE." }
}

function Get-RunnerIdentity([string] $Flag) {
    $number = & id $Flag
    if ($LASTEXITCODE -ne 0 -or $number -notmatch '^[1-9][0-9]*$') {
        throw 'The headless container verification requires a non-root user and group.'
    }
    return $number
}

function New-BindMount([string] $Source, [string] $Destination, [switch] $Writable) {
    $sourceField = '"source=' + $Source.Replace('"', '""') + '"'
    $access = if (!$Writable) { ',readonly' } else { '' }
    return "type=bind,$sourceField,destination=$Destination$access"
}

function New-ProofCertificate {
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=Jalium Works headless verification', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $names = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $names.AddIpAddress([Net.IPAddress]::Loopback)
        $request.CertificateExtensions.Add($names.Build())
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $false, 0, $true))
        $now = [DateTimeOffset]::UtcNow
        $certificate = $request.CreateSelfSigned($now.AddMinutes(-5), $now.AddHours(1))
        try {
            [IO.File]::WriteAllText($certificatePem, $certificate.ExportCertificatePem())
            [IO.File]::WriteAllBytes((Join-Path $fixtures 'server.pfx'), $certificate.Export(
                [Security.Cryptography.X509Certificates.X509ContentType]::Pfx, $certificatePassword))
        } finally { $certificate.Dispose() }
    } finally { $rsa.Dispose() }
}

function Start-HeadlessService([string] $Name, [string] $Store, [string] $FontDirectory, [int] $FontCount) {
    foreach ($directory in @($Store, (Join-Path $Store 'home'), (Join-Path $Store 'font-cache'), (Join-Path $Store 'tmp'))) {
        [void][IO.Directory]::CreateDirectory($directory)
    }

    $arguments = @('create', '--name', $Name, '--platform', 'linux/amd64', '--pull', 'never',
        '--read-only', '--user', "${runnerUid}:${runnerGid}", '--cap-drop', 'ALL',
        '--security-opt', 'no-new-privileges=true', '--network', 'bridge', '--publish', '127.0.0.1::8443/tcp',
        '--memory', '1024m', '--memory-swap', '1024m', '--pids-limit', '128', '--cpus', '2',
        '--shm-size', '8m', '--ulimit', 'core=0:0',
        '--mount', (New-BindMount $serverDirectory '/works/bin/server'),
        '--mount', (New-BindMount $workerDirectory '/works/bin/worker'),
        '--mount', (New-BindMount $fixtures '/works/fixtures'),
        '--mount', (New-BindMount $FontDirectory '/works/fonts'),
        '--mount', (New-BindMount $emptyFonts '/usr/share/fonts'),
        '--mount', (New-BindMount $emptyFonts '/usr/local/share/fonts'),
        '--mount', (New-BindMount $Store '/works/data' -Writable),
        '--env', 'JALIUM_WORKS_SERVICE_KEYS=/works/fixtures/keys.json',
        '--env', 'JALIUM_WORKS_SERVICE_DATA=/works/data',
        '--env', "JALIUM_WORKS_WORKER=$containerWorker", '--env', 'JALIUM_WORKS_WORKERS=1',
        '--env', 'ASPNETCORE_URLS=https://0.0.0.0:8443', '--env', 'ASPNETCORE_HTTP_PORTS=',
        '--env', 'Kestrel__Certificates__Default__Path=/works/fixtures/server.pfx',
        '--env', "Kestrel__Certificates__Default__Password=$certificatePassword",
        '--env', 'FONTCONFIG_FILE=/works/fixtures/fonts.conf', '--env', 'HOME=/works/data/home',
        '--env', 'TMPDIR=/works/data/tmp', '--env', 'DOTNET_EnableDiagnostics=0',
        '--env', 'TZ=UTC', '--env', 'LANG=C.UTF-8', '--env', 'LC_ALL=C.UTF-8',
        '--entrypoint', $containerServer, $imageId)
    $null = Invoke-CheckedDocker $arguments
    $containers.Add($Name)
    $null = Invoke-CheckedDocker @('start', $Name)

    $binding = (Invoke-CheckedDocker @('port', $Name, '8443/tcp') | Out-String).Trim()
    if ($binding -notmatch '^127\.0\.0\.1:([0-9]{1,5})$' -or [int]$Matches[1] -lt 1 -or [int]$Matches[1] -gt 65535) {
        throw 'The headless service port must be published only on IPv4 loopback.'
    }
    $origin = "https://$binding"
    $waiting = [Diagnostics.Stopwatch]::StartNew()
    $ready = $false
    while ($waiting.Elapsed.TotalSeconds -lt 40) {
        $running = Invoke-CheckedDocker @('inspect', '--format', '{{.State.Running}}', $Name)
        if ($running -ne 'true') { throw 'The headless service exited before startup.' }
        $health = & curl --disable --silent --fail --noproxy 127.0.0.1 --connect-timeout 1 --max-time 2 --cacert $certificatePem "$origin/healthz"
        if ($LASTEXITCODE -eq 0 -and ($health | ConvertFrom-Json).status -eq 'ready') {
            $ready = $true
            break
        }
        Start-Sleep -Milliseconds 200
    }
    if (!$ready) { throw 'The isolated HTTPS service did not become ready.' }

    $isolation = @'
set -eu
test "$(id -u)" = "$1"
test "$(id -g)" = "$2"
test -z "${DISPLAY-}${WAYLAND_DISPLAY-}${WAYLAND_SOCKET-}"
test ! -e /dev/dri
test ! -e /tmp/.X11-unix
test ! -e /usr/share/dotnet/dotnet
if command -v dotnet >/dev/null 2>&1; then exit 1; fi
grep -q '^CapEff:[[:space:]]*0000000000000000$' /proc/self/status
grep -q '^NoNewPrivs:[[:space:]]*1$' /proc/self/status
awk '$2 == "/" && $4 ~ /^ro(,|$)/ { found = 1 } END { exit !found }' /proc/mounts
test -d /usr/share/fonts
test -d /usr/local/share/fonts
test -z "$(find /usr/share/fonts /usr/local/share/fonts -type f -print -quit)"
test "$(find /works/fonts -maxdepth 1 -type f | wc -l)" -eq "$3"
'@
    $null = Invoke-CheckedDocker @('exec', $Name, '/bin/sh', '-c', $isolation, 'isolation', $runnerUid, $runnerGid, "$FontCount")
    return $origin
}

$runnerUid = Get-RunnerIdentity '-u'
$runnerGid = Get-RunnerIdentity '-g'
$server = Get-Item -LiteralPath $ServerPath
$worker = Get-Item -LiteralPath $WorkerPath
$font = Get-Item -LiteralPath $FontPath
if ($server.PSIsContainer -or $worker.PSIsContainer -or $font.PSIsContainer -or $font.Extension -ne '.ttf') {
    throw 'Provide the native server, native CLI and one static TrueType font file.'
}
if ($Image -notmatch '^mcr\.microsoft\.com/dotnet/runtime-deps(?::[a-zA-Z0-9_.-]+)?(?:@sha256:[0-9a-f]{64})?$' -or
    $Image -eq 'mcr.microsoft.com/dotnet/runtime-deps') {
    throw 'Provide a tagged or digest-pinned .NET runtime-deps image from Microsoft Container Registry.'
}
$serverDirectory = $server.Directory.FullName
$workerDirectory = $worker.Directory.FullName
$containerServer = '/works/bin/server/' + $server.Name
$containerWorker = '/works/bin/worker/' + $worker.Name
$outputRoot = (Resolve-Path -LiteralPath $OutputDirectory).ProviderPath
$runId = [Guid]::NewGuid().ToString('N')
$scratch = Join-Path $outputRoot "jalium-works-headless-$runId"
$fixtures = Join-Path $scratch 'fixtures'
$emptyFonts = Join-Path $scratch 'empty-fonts'
$allowedFonts = Join-Path $scratch 'allowed-fonts'
$certificatePem = Join-Path $scratch 'certificate.pem'
$certificatePassword = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(24))
$credential = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
$tenant = [Guid]::NewGuid()
$tenantDirectory = $tenant.ToString('N')
$containers = [Collections.Generic.List[string]]::new()

try {
    foreach ($directory in @($fixtures, $emptyFonts, $allowedFonts)) { [void][IO.Directory]::CreateDirectory($directory) }
    New-ProofCertificate
    $credentialHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($credential)))
    $keys = @(@{ tenantId = $tenant; subjectId = [Guid]::NewGuid(); tokenSha256 = $credentialHash })
    ConvertTo-Json -InputObject $keys -Compress | Set-Content -LiteralPath (Join-Path $fixtures 'keys.json') -Encoding utf8
    '<fontconfig><dir>/works/fonts</dir><cachedir>/works/data/font-cache</cachedir></fontconfig>' |
        Set-Content -LiteralPath (Join-Path $fixtures 'fonts.conf') -Encoding utf8
    $allowedFont = Join-Path $allowedFonts 'allowlisted.ttf'
    [IO.File]::Copy($font.FullName, $allowedFont)
    $fontHash = (Get-FileHash -LiteralPath $allowedFont -Algorithm SHA256).Hash

    Invoke-CheckedDocker @('pull', '--platform', 'linux/amd64', $Image) | Out-Host
    $imageInfo = (Invoke-CheckedDocker @('image', 'inspect', $Image) | Out-String | ConvertFrom-Json -NoEnumerate)[0]
    $imageId = $imageInfo.Id
    $repoDigest = @($imageInfo.RepoDigests | Where-Object { $_ -match '^mcr\.microsoft\.com/dotnet/runtime-deps@sha256:[0-9a-f]{64}$' })
    if ($imageInfo.Os -cne 'linux' -or $imageInfo.Architecture -cne 'amd64' -or
        $imageId -notmatch '^sha256:[0-9a-f]{64}$' -or $repoDigest.Count -eq 0) {
        throw 'The pulled runtime-deps image must resolve to an identifiable Linux AMD64 image.'
    }
    Write-Host "Headless container image $($repoDigest -join ', ') ($imageId)"

    $positiveName = "works-headless-font-$runId"
    $positiveStore = Join-Path $scratch 'positive-store'
    $positiveProof = Join-Path $scratch 'positive-proof'
    [void][IO.Directory]::CreateDirectory($positiveProof)
    $origin = Start-HeadlessService $positiveName $positiveStore $allowedFonts 1
    $positive = & "$PSScriptRoot/Test-HeadlessContainerService.ps1" -Origin $origin -Token $credential `
        -FontSha256 $fontHash -OutputDirectory $positiveProof -TenantId $tenant -CertificatePath $certificatePem
    $pdfJob = ([Guid]$positive.PdfJobId).ToString('N')
    if ($pdfJob -eq [Guid]::Empty.ToString('N') -or [string]::IsNullOrWhiteSpace($positive.SearchText)) {
        throw 'The headless service did not return a PDF job with a search fixture.'
    }
    $pdfPath = "/works/data/$tenantDirectory/$pdfJob/result-1.pdf"
    $searchOutput = Invoke-CheckedDocker @('exec', $positiveName, $containerWorker, 'find-pdf', $pdfPath, $positive.SearchText)
    $hits = @(($searchOutput -join "`n") | ConvertFrom-Json)
    if ($hits.Count -ne 1 -or $hits[0].pageNumber -ne 1 -or $hits[0].count -lt 1) {
        throw 'The native CLI could not locate the fixture text in the queued PDF.'
    }
    $null = Invoke-CheckedDocker @('stop', '--timeout', '5', $positiveName)

    $negativeName = "works-headless-empty-$runId"
    $negativeStore = Join-Path $scratch 'negative-store'
    $negativeProof = Join-Path $scratch 'negative-proof'
    [void][IO.Directory]::CreateDirectory($negativeProof)
    $negativeOrigin = Start-HeadlessService $negativeName $negativeStore $emptyFonts 0
    $null = & "$PSScriptRoot/Test-HeadlessContainerService.ps1" -Origin $negativeOrigin -Token $credential `
        -FontSha256 $fontHash -OutputDirectory $negativeProof -TenantId $tenant -CertificatePath $certificatePem -ExpectMissingFont

    $fixture = Get-Item -LiteralPath $positive.InputPath
    if ($fixture.PSIsContainer -or $fixture.LinkType -or $fixture.Extension -ne '.docx' -or
        !$fixture.FullName.StartsWith("$positiveProof/", [StringComparison]::Ordinal)) {
        throw 'Expected the original DOCX proof fixture inside the owned run directory.'
    }
    [IO.File]::Copy($fixture.FullName, (Join-Path $negativeStore 'no-font.docx'))
    $noFontResult = & docker exec $negativeName $containerWorker convert '/works/data/no-font.docx' '/works/data/no-font.pdf' --allow-loss 2>&1
    if ($LASTEXITCODE -ne 7) { throw 'The native CLI did not report the missing-font exit status.' }
    $diagnostic = ($noFontResult -join "`n") | ConvertFrom-Json
    if ($diagnostic.error -cne 'FIXED_PAGE_FONTS_UNAVAILABLE' -or
        (Get-ChildItem -LiteralPath $negativeStore -Recurse -File -Filter '*.pdf' | Select-Object -First 1)) {
        throw 'The no-font run did not report missing static fonts with no PDF publication.'
    }
} catch {
    foreach ($name in $containers) { & docker logs --tail 25 $name 2>&1 | Out-Host }
    throw
} finally {
    $failedRemovals = [Collections.Generic.List[string]]::new()
    foreach ($name in $containers) {
        & docker rm --force $name 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {
            $remaining = & docker ps --all --filter "name=$name" --format '{{.Names}}' 2>$null
            if ($LASTEXITCODE -ne 0 -or $remaining -ccontains $name) { $failedRemovals.Add($name) }
        }
    }
    if (Test-Path -LiteralPath $scratch) {
        $owned = Get-Item -LiteralPath $scratch -Force
        if ($owned.FullName -cne [IO.Path]::GetFullPath($scratch) -or $owned.Parent.FullName -cne $outputRoot -or
            $owned.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
            throw 'Unexpected headless container verification directory.'
        }
        Remove-Item -LiteralPath $owned.FullName -Recurse -Force
    }
    if ($failedRemovals.Count) { throw "Could not confirm removal of verification containers $($failedRemovals -join ', ')." }
}
Write-Host 'WORKS_HEADLESS_CONTAINER_OK'
