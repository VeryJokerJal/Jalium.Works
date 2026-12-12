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
        # Keep test variables in this process tree. Jalium treats an empty JALIUM_WINDOW_SYSTEM
        # as an invalid platform, so restoring an absent variable as an empty string breaks later runs.
        $start = [Diagnostics.ProcessStartInfo]::new($Desktop)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.RedirectStandardOutput = $true
        $start.RedirectStandardError = $true
        $start.Environment['JALIUM_WORKS_DATA'] = $root
        $start.Environment['JALIUM_WORKS_VERIFY_DISPLAY'] = $mode
        $start.Environment['JALIUM_DEBUG_DEVICE_REMOVE'] = if ($mode -eq 'reset') { '1' } else { '0' }
        # A forced backend also overrides the native recovery ladder.
        [void]$start.Environment.Remove('JALIUM_RENDER_BACKEND')
        if ($IsLinux) {
            $start.FileName = 'xvfb-run'
            $start.Environment['JALIUM_WINDOW_SYSTEM'] = 'x11'
            $start.Environment['XDG_SESSION_TYPE'] = 'x11'
            $start.Environment['NO_AT_BRIDGE'] = '1'
            foreach ($argument in @('--auto-servernum','--server-args=-screen 0 1920x1080x24 -dpi 96',$Desktop)) {
                $start.ArgumentList.Add($argument)
            }
        }
        $child = [Diagnostics.Process]::Start($start)
        try {
            $stdout = $child.StandardOutput.ReadToEndAsync()
            $stderr = $child.StandardError.ReadToEndAsync()
            if (!$child.WaitForExit(105000)) {
                $child.Kill($true)
                $child.WaitForExit()
                $stdout.GetAwaiter().GetResult() | Out-Host
                throw 'Display recovery timed out.'
            }
            $code = $child.ExitCode
            $lines = $stdout.GetAwaiter().GetResult() -split '\r?\n'
        } finally {
            $child.Dispose()
            $stderr.GetAwaiter().GetResult() | Out-Host
        }
        $lines | Out-Host
        $marker = if ($mode -eq 'reset') { 'WORKS_DISPLAY_RECOVERY_OK' } else { 'WORKS_DISPLAY_SOFTWARE_OK' }
        if ($code -ne 0 -or $lines -notcontains $marker -or
            ($mode -eq 'reset' -and $lines -notcontains 'WORKS_DISPLAY_CHECKPOINT_OK') -or
            ($mode -eq 'software' -and $lines -notcontains 'WORKS_DISPLAY_WINDOWS_OK')) {
            throw "Display verification failed for $mode (exit $code)."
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
