[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Desktop,
    [Parameter(Mandatory)][string] $TemporaryRoot
)
$ErrorActionPreference = 'Stop'
$root = Join-Path $TemporaryRoot ('display-check-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($root)
try {
    '{"initialized":true,"recoveryEnabled":true}' | Set-Content -LiteralPath (Join-Path $root 'workspace.json') -Encoding utf8
    foreach ($mode in @('reset','software')) {
        $lines = & (Join-Path $PSScriptRoot 'Invoke-DesktopProbe.ps1') -Desktop $Desktop -Root $root -Mode $mode
        $lines | Out-Host
        $marker = if ($mode -eq 'reset') { 'WORKS_DISPLAY_RECOVERY_OK' } else { 'WORKS_DISPLAY_SOFTWARE_OK' }
        if ($lines -notcontains $marker -or
            ($mode -eq 'reset' -and $lines -notcontains 'WORKS_DISPLAY_CHECKPOINT_OK') -or
            ($mode -eq 'software' -and $lines -notcontains 'WORKS_DISPLAY_WINDOWS_OK')) {
            throw "Display verification failed for $mode."
        }
    }
} finally {
    $parent = [IO.Path]::GetFullPath($TemporaryRoot).TrimEnd([IO.Path]::DirectorySeparatorChar)
    $target = (Resolve-Path -LiteralPath $root).ProviderPath
    if ([IO.Path]::GetDirectoryName($target) -ceq $parent -and
        [IO.Path]::GetFileName($target) -cmatch '^display-check-[0-9a-f]{32}$' -and
        !(Get-Item -LiteralPath $target -Force).LinkType) {
        Remove-Item -LiteralPath $target -Recurse -Force
    }
}
