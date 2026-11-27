[CmdletBinding()]
param(
    [Parameter(Mandatory)][version] $ReleaseVersion,
    [Parameter(Mandatory)][string] $NativeOutputDirectory,
    [Parameter(Mandatory)][string] $ArchiveDirectory,
    [Parameter(Mandatory)][string] $NoticesDirectory,
    [string] $PackageDirectory = (Join-Path $PSScriptRoot '../artifacts/nuget'),
    [switch] $VerifyVisual,
    [switch] $VerifyCorpus,
    [switch] $RequireCompleteMatrix
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
[xml] $properties = Get-Content -LiteralPath (Join-Path $root 'Directory.Build.props') -Raw
if ($properties.Project.PropertyGroup.Version -ne "$ReleaseVersion") { throw 'Release version does not match Directory.Build.props.' }
$null = & (Join-Path $PSScriptRoot 'Test-SdkPackageLayout.ps1') -ReleaseVersion $ReleaseVersion -PackageDirectory $PackageDirectory
Add-Type -AssemblyName System.Reflection.Metadata
Add-Type -AssemblyName System.IO.Compression.FileSystem

$nativeRoles = [ordered]@{
    'desktop' = 'Jalium.Works.exe'; 'cli' = 'Jalium.Works.Cli.exe'; 'server' = 'Jalium.Works.Server.exe'
    'sdk-embedded' = 'Jalium.Works.Sdk.Embedded.exe'; 'sdk-headless' = 'Jalium.Works.Sdk.Headless.exe'
}
$sources = @{}
foreach ($role in $nativeRoles.Keys) {
    $directory = (Resolve-Path -LiteralPath (Join-Path $NativeOutputDirectory "$role-win-x64-aot-$ReleaseVersion")).Path
    $binary = Get-Item -LiteralPath (Join-Path $directory $nativeRoles[$role])
    if ($binary.VersionInfo.ProductVersion -ne "$ReleaseVersion" -or
        (Get-ChildItem -LiteralPath $directory -File | Where-Object Name -in 'coreclr.dll', ([IO.Path]::ChangeExtension($binary.Name, '.dll')))) {
        throw "Invalid native payload for $role."
    }
    $input = [IO.File]::OpenRead($binary.FullName)
    try {
        $reader = [Reflection.PortableExecutable.PEReader]::new($input)
        try {
            if ($reader.PEHeaders.CorHeader -or $reader.PEHeaders.CoffHeader.Machine -ne 'Amd64') { throw "$role is not native x64." }
        } finally { $reader.Dispose() }
    } finally { $input.Dispose() }
    $sources[$role] = $directory
}

$archiveFolder = (New-Item -ItemType Directory -Path $ArchiveDirectory -Force).FullName
$bundles = [ordered]@{
    Desktop = "Jalium.Works-$ReleaseVersion-win-x64-aot.zip"
    Sdk = "Jalium.Works-SDK-$ReleaseVersion.zip"
    Server = "Jalium.Works-Server-$ReleaseVersion-win-x64-aot.zip"
}
foreach ($name in $bundles.Values) {
    if (Test-Path -LiteralPath (Join-Path $archiveFolder $name)) { throw "Release archive already exists: $name" }
}
$stage = (New-Item -ItemType Directory -Path (Join-Path $NativeOutputDirectory "release-$ReleaseVersion-$([guid]::NewGuid().ToString('N').Substring(0,8))")).FullName
$report = Join-Path $stage 'release-coverage.json'
& (Join-Path $PSScriptRoot 'New-ReleaseCoverage.ps1') -ReleaseVersion $ReleaseVersion -OutputPath $report `
    -CliPath (Join-Path $sources.cli $nativeRoles.cli) -EvidenceDirectory (Join-Path $stage 'evidence') `
    -VerifyVisual:$VerifyVisual -VerifyCorpus:$VerifyCorpus -RequireCompleteMatrix:$RequireCompleteMatrix

function Add-File($archive, $names, [string] $path, [string] $entry) {
    if (!$names.Add($entry)) { throw "Duplicate archive entry $entry" }
    [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $path, $entry, [IO.Compression.CompressionLevel]::Optimal)
}

function Add-Native($archive, $names, [string] $role, [string] $prefix) {
    $directory = $sources[$role]
    foreach ($file in Get-ChildItem -LiteralPath $directory -File -Recurse | Where-Object { $_.Extension -ne '.pdb' -and $_.Name -notlike 'packages*.lock.json' }) {
        $relative = [IO.Path]::GetRelativePath($directory, $file.FullName).Replace('\','/')
        Add-File $archive $names $file.FullName ($prefix + $relative)
    }
}

function Assert-Archived($zip, [string] $path, [string] $entry) {
    $content = $zip.GetEntry($entry)
    if (!$content) { throw "Archive is missing $entry" }
    $input = $content.Open()
    try { $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($input)) }
    finally { $input.Dispose() }
    if ($actual -ne (Get-FileHash -LiteralPath $path).Hash) { throw "Archive changed $entry" }
}

$pending = @{}
try {
    foreach ($bundle in $bundles.Keys) {
        $temp = Join-Path $archiveFolder ("." + $bundles[$bundle] + '.' + [guid]::NewGuid().ToString('N') + '.tmp')
        $pending[$bundle] = $temp
        $zip = [IO.Compression.ZipFile]::Open($temp, [IO.Compression.ZipArchiveMode]::Create)
        try {
            $names = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
            Add-File $zip $names (Join-Path $root 'README.md') 'README.md'
            Add-File $zip $names (Join-Path $root 'LICENSE') 'LICENSE'
            Add-File $zip $names (Join-Path $root 'NOTICE') 'NOTICE'
            Add-File $zip $names $report 'docs/release-coverage.json'
            foreach ($name in 'Aot.md','DeliveryProfile.md','requirements.csv','SDK.md','Service.md','ThirdParty.md') {
                Add-File $zip $names (Join-Path $root "docs/$name") "docs/$name"
            }
            foreach ($file in Get-ChildItem -LiteralPath $NoticesDirectory -File) {
                if (($bundle -eq 'Server' -and $file.Name -notlike 'Jalium.UI-*' -and $file.Name -notlike 'MimeKitLite-*') -or
                    ($bundle -ne 'Server' -and $file.Name -notlike 'ASP.NETCore-*')) {
                    Add-File $zip $names $file.FullName ('ThirdParty/' + $file.Name)
                }
            }
            switch ($bundle) {
                Desktop { Add-Native $zip $names desktop '' }
                Sdk {
                    Add-Native $zip $names 'sdk-headless' 'examples/win-x64/Headless/'
                    Add-Native $zip $names 'sdk-embedded' 'examples/win-x64/Embedded/'
                    foreach ($file in Get-ChildItem -LiteralPath $PackageDirectory -Filter "*.$ReleaseVersion.nupkg" -File) {
                        Add-File $zip $names $file.FullName ('artifacts/nuget/' + $file.Name)
                    }
                    foreach ($project in 'Jalium.Works.Sdk.Headless','Jalium.Works.Sdk.Embedded') {
                        foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root "samples/$project") -File) {
                            Add-File $zip $names $file.FullName ("samples/$project/" + $file.Name)
                        }
                    }
                    foreach ($name in 'global.json','Directory.Build.props','samples/NuGet.Config') {
                        Add-File $zip $names (Join-Path $root $name) $name
                    }
                }
                Server {
                    Add-Native $zip $names server 'server/'
                    Add-Native $zip $names cli 'worker/'
                    foreach ($name in 'Verify-Service.ps1','Verify-DocumentSearch.ps1','Verify-ServiceAudit.ps1','Verify-ServiceBackup.ps1') {
                        Add-File $zip $names (Join-Path $PSScriptRoot $name) "eng/$name"
                    }
                }
            }
        } finally { $zip.Dispose() }
        $zip = [IO.Compression.ZipFile]::OpenRead($temp)
        try {
            Assert-Archived $zip $report 'docs/release-coverage.json'
            switch ($bundle) {
                Desktop { Assert-Archived $zip (Join-Path $sources.desktop $nativeRoles.desktop) $nativeRoles.desktop }
                Sdk {
                    Assert-Archived $zip (Join-Path $sources.'sdk-headless' $nativeRoles.'sdk-headless') ('examples/win-x64/Headless/' + $nativeRoles.'sdk-headless')
                    Assert-Archived $zip (Join-Path $sources.'sdk-embedded' $nativeRoles.'sdk-embedded') ('examples/win-x64/Embedded/' + $nativeRoles.'sdk-embedded')
                }
                Server {
                    Assert-Archived $zip (Join-Path $sources.server $nativeRoles.server) ('server/' + $nativeRoles.server)
                    Assert-Archived $zip (Join-Path $sources.cli $nativeRoles.cli) ('worker/' + $nativeRoles.cli)
                }
            }
        } finally { $zip.Dispose() }
    }
    foreach ($bundle in $bundles.Keys) {
        $path = Join-Path $archiveFolder $bundles[$bundle]
        [IO.File]::Move($pending[$bundle], $path)
        [pscustomobject]@{ Archive = $path; Bytes = (Get-Item -LiteralPath $path).Length; Sha256 = (Get-FileHash -LiteralPath $path).Hash }
    }
} finally {
    foreach ($temp in $pending.Values) { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp } }
}
