[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $Binary,
    [Parameter(Mandatory)] $Fixture,
    [Parameter(Mandatory)][string] $OutputDirectory,
    [int] $StartupRuns,
    [int] $Iterations
)

$ErrorActionPreference = 'Stop'
if (!$IsWindows) { throw 'The desktop measurements require Windows UI Automation.' }
Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
if (!('WorksPerformanceWindow' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class WorksPerformanceWindow
{
    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
}
'@
}

$gridName = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, '工作表网格')
$valuePattern = [Windows.Automation.ValuePattern]::Pattern
$invokePattern = [Windows.Automation.InvokePattern]::Pattern
$startup = [Collections.Generic.List[double]]::new()
$input = [Collections.Generic.List[double]]::new()
$scroll = [Collections.Generic.List[double]]::new()
$maxWorkingSet = 0L
$coreClrLoaded = $false

function Measure-Milliseconds([long] $start) { [Diagnostics.Stopwatch]::GetElapsedTime($start).TotalMilliseconds }

function Read-Cell($cell) { $cell.GetCurrentPattern($valuePattern).Current.Value }

function Find-ById($scope, [string] $id) {
    $property = [Windows.Automation.AutomationElement]::AutomationIdProperty
    $scope.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new($property, $id))
}

function Wait-Cell($scope, [string] $id, [string] $expected) {
    $limit = [Diagnostics.Stopwatch]::StartNew()
    while ($limit.Elapsed.TotalSeconds -lt 8) {
        $cell = Find-ById $scope $id
        if ($cell -and !$cell.Current.IsOffscreen -and (Read-Cell $cell) -eq $expected) { return }
        Start-Sleep -Milliseconds 15
    }
    throw "The realized worksheet cell did not display [$expected]."
}

for ($run = 0; $run -lt $StartupRuns; $run++) {
    $profile = New-Item -ItemType Directory -Path (Join-Path $OutputDirectory "desktop-$($Fixture.inputs)-$run")
    $start = [Diagnostics.Stopwatch]::GetTimestamp()
    $application = Start-Process -FilePath $Binary -ArgumentList ('"' + $Fixture.path + '"') -WindowStyle Hidden -PassThru `
        -Environment @{ JALIUM_WORKS_DATA = $profile.FullName }
    try {
        $grid = $null
        $window = $null
        while ((Measure-Milliseconds $start) -lt 45000 -and !$application.HasExited) {
            $application.Refresh()
            $handle = $application.MainWindowHandle
            if ($handle -ne [IntPtr]::Zero) {
                [uint32] $owner = 0
                [void][WorksPerformanceWindow]::GetWindowThreadProcessId($handle, [ref]$owner)
                if ($owner -ne $application.Id) { throw 'The desktop window is no longer owned by this measurement.' }
                $window ??= [Windows.Automation.AutomationElement]::FromHandle($handle)
                if ($window.Current.ProcessId -ne $application.Id) { throw 'The desktop UIA provider has an unexpected process ID.' }
                $grid = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, $gridName)
                if ($grid -and !$grid.Current.IsOffscreen) {
                    $first = Find-ById $grid 'B1'
                    if ($first -and !$first.Current.IsOffscreen -and (Read-Cell $first) -eq '200') { break }
                }
                $grid = $null
            }
            Start-Sleep -Milliseconds 15
        }
        if (!$grid) { throw 'The owned desktop did not realize the expected workbook.' }
        $startup.Add((Measure-Milliseconds $start))
        $coreClrLoaded = $coreClrLoaded -or $application.Modules.ModuleName -contains 'coreclr.dll'

        if ($run -eq $StartupRuns - 1) {
            $name = [Windows.Automation.AutomationElement]::NameProperty
            $control = $window.FindFirst([Windows.Automation.TreeScope]::Descendants, [Windows.Automation.PropertyCondition]::new($name, '定位到地址'))
            $jump = if ($control) { $control.GetCurrentPattern($invokePattern) }
            $address = (Find-ById $window 'PART_Address').GetCurrentPattern($valuePattern)
            for ($trial = -3; $trial -lt $Iterations; $trial++) {
                $value = 200 + $trial
                $edit = (Find-ById $grid 'A1').GetCurrentPattern($valuePattern)
                $start = [Diagnostics.Stopwatch]::GetTimestamp()
                $edit.SetValue([string]$value)
                Wait-Cell $grid 'B1' ([string]($value * 2))
                $inputTime = Measure-Milliseconds $start
                if ($trial -ge 0) { $input.Add($inputTime) }

                if ($jump) {
                    $address.SetValue('A1048576')
                    $start = [Diagnostics.Stopwatch]::GetTimestamp()
                    $jump.Invoke()
                    Wait-Cell $grid 'A1048576' '41'
                    $scrollTime = Measure-Milliseconds $start
                    $address.SetValue('B1')
                    $jump.Invoke()
                    Wait-Cell $grid 'B1' ([string]($value * 2))
                    if ($trial -ge 0) { $scroll.Add($scrollTime) }
                }
            }
        }
        $application.Refresh()
        $maxWorkingSet = [Math]::Max($maxWorkingSet, $application.PeakWorkingSet64)
    } finally {
        if (!$application.HasExited) {
            $application.Refresh()
            if (!$application.CloseMainWindow() -or !$application.WaitForExit(1500)) { $application.Kill(); $application.WaitForExit() }
        }
        $application.Dispose()
    }
}

[pscustomobject]@{
    fixture = $Fixture.name
    coreClrLoaded = $coreClrLoaded
    peakWorkingSetBytes = $maxWorkingSet
    firstScreenMilliseconds = $startup.ToArray()
    inputToFormulaMilliseconds = $input.ToArray()
    scrollIntoViewMilliseconds = $scroll.ToArray()
}
