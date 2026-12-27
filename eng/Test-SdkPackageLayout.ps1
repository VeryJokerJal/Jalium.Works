[CmdletBinding()]
param(
    [Parameter(Mandatory)][version] $ReleaseVersion,
    [string] $PackageDirectory = (Join-Path $PSScriptRoot '../artifacts/nuget')
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata

$products = [ordered]@{
    Word = 'WordEditor'
    Excel = 'ExcelEditor'
    PowerPoint = 'PowerPointEditor'
    Pdf = 'PdfReader'
}
if ($ReleaseVersion -ge [version]'0.34.0') {
    $products['Notes'] = 'NotesWorkspace'
    $products['Mail'] = 'MailWorkspace'
}
if ($ReleaseVersion -ge [version]'0.39.0') {
    $products['Project'] = 'ProjectWorkspace'
    $products['Visio'] = 'VisioWorkspace'
    $products['Publisher'] = 'PublisherWorkspace'
}
$shared = 'Jalium.Works.Sdk'
$portable = 'net10.0'
$windows = 'net10.0-windows10.0.19041'
$packageKinds = @('Engine', 'Output', 'Sdk') + @($products.Keys)
$calendarIncluded = $ReleaseVersion -ge [version]'0.35.0'
$knownControls = @($products.Values)
if ($calendarIncluded) { $knownControls += 'CalendarWorkspace', 'CalendarMeetingPlanner', 'MailDelegationPane' }
$remindersIncluded = $ReleaseVersion -ge [version]'0.36.0'
if ($remindersIncluded) { $knownControls += 'CalendarReminderCenter' }
$contactsIncluded = $ReleaseVersion -ge [version]'0.37.0'
if ($contactsIncluded) { $knownControls += 'ContactsWorkspace' }
$tasksIncluded = $ReleaseVersion -ge [version]'0.38.0'
if ($tasksIncluded) { $knownControls += 'TasksWorkspace', 'TaskReminderCenter' }
$packageNames = $packageKinds | ForEach-Object { "Jalium.Works.$_.$ReleaseVersion.nupkg" }
$packages = @(Get-ChildItem -LiteralPath $PackageDirectory -Filter "*.$ReleaseVersion.nupkg" -File)
if (Compare-Object $packageNames @($packages.Name)) {
    throw "Unexpected package set for $ReleaseVersion."
}

if ($ReleaseVersion -ge [version]'0.38.0') {
    $frameworkAssemblies = @(foreach ($runtime in (dotnet --list-runtimes)) {
        if ($runtime -match '^Microsoft\.NETCore\.App (10\.0\.\d+) \[(.+)\]$') {
            (Get-ChildItem -LiteralPath (Join-Path $Matches[2] $Matches[1]) -Filter '*.dll' -File).BaseName
        }
    })
    if (!$frameworkAssemblies.Count) { throw 'The .NET 10 shared runtime is required to verify Engine and Output assembly references.' }
}

function Get-EmbeddedText($reader, $resource) {
    $directory = $reader.PEHeaders.CorHeader.ResourcesDirectory
    $section = $reader.GetSectionData($directory.RelativeVirtualAddress)
    $offset = [int]$resource.Offset
    $blob = $section.GetReader($offset, $directory.Size - $offset)
    $bytes = $blob.ReadBytes($blob.ReadInt32())
    [Text.Encoding]::UTF8.GetString($bytes).TrimStart([char]0xFEFF)
}

function Get-AssemblyContents($entry, [string] $themeResource) {
    if (!$entry) { throw 'Expected package assembly is missing.' }
    $memory = [IO.MemoryStream]::new()
    $input = $entry.Open()
    try {
        $input.CopyTo($memory)
        $memory.Position = 0
        $reader = [Reflection.PortableExecutable.PEReader]::new($memory)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
            $types = [Collections.Generic.List[string]]::new()
            $themeFactories = [Collections.Generic.List[string]]::new()
            foreach ($handle in $metadata.TypeDefinitions) {
                $type = $metadata.GetTypeDefinition($handle)
                if (($type.Attributes -band [Reflection.TypeAttributes]::VisibilityMask) -ne [Reflection.TypeAttributes]::Public) {
                    continue
                }
                $name = "$($metadata.GetString($type.Namespace)).$($metadata.GetString($type.Name))"
                $types.Add($name)
                foreach ($methodHandle in $type.GetMethods()) {
                    $method = $metadata.GetMethodDefinition($methodHandle)
                    if ($metadata.GetString($method.Name) -eq 'CreateTheme' -and
                        $method.Attributes.HasFlag([Reflection.MethodAttributes]::Static) -and
                        ($method.Attributes -band [Reflection.MethodAttributes]::MemberAccessMask) -eq [Reflection.MethodAttributes]::Public) {
                        $signature = $metadata.GetBlobReader($method.Signature)
                        $null = $signature.ReadSignatureHeader()
                        if ($signature.ReadCompressedInteger() -eq 0) { $themeFactories.Add($name) }
                    }
                }
            }
            $resources = [Collections.Generic.List[string]]::new()
            $themeText = $null
            foreach ($handle in $metadata.ManifestResources) {
                $resource = $metadata.GetManifestResource($handle)
                if (!$resource.Implementation.IsNil) { continue }
                $name = $metadata.GetString($resource.Name)
                $resources.Add($name)
                if ($name -eq $themeResource) { $themeText = Get-EmbeddedText $reader $resource }
            }
            $moduleCount = [Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableRowCount($metadata, 'ModuleRef')
            [pscustomobject]@{
                Name = $metadata.GetString($metadata.GetAssemblyDefinition().Name)
                References = @(foreach ($handle in $metadata.AssemblyReferences) {
                    $metadata.GetString($metadata.GetAssemblyReference($handle).Name)
                })
                NativeModules = @(for ($module = 1; $module -le $moduleCount; $module++) {
                    $handle = [Reflection.Metadata.Ecma335.MetadataTokens]::ModuleReferenceHandle($module)
                    $metadata.GetString($metadata.GetModuleReference($handle).Name)
                })
                Types = $types
                ThemeFactories = $themeFactories
                Resources = $resources
                ThemeText = $themeText
            }
        } finally { $reader.Dispose() }
    } finally {
        $input.Dispose()
        $memory.Dispose()
    }
}

function Test-EditorType($node, [string] $value, [string] $id, [string] $control) {
    if ($value -match '^\{([^:}]+):Type\s+(.+)\}$') {
        if ($node.GetNamespaceOfPrefix($Matches[1]) -ne 'http://schemas.microsoft.com/winfx/2006/xaml') { return $false }
        $value = $Matches[2]
    }
    if ($value -notmatch '^([^:]+):(.+)$' -or $Matches[2] -cne $control) { return $false }
    $namespace = $node.GetNamespaceOfPrefix($Matches[1])
    return $namespace -in @("clr-namespace:$id", "clr-namespace:$id;assembly=$id")
}

function Test-EditorTemplate([string] $source, [string] $id, [string] $control, [string] $requiredPart = 'PART_EditorSurface') {
    [xml]$theme = $source
    $namespaces = [Xml.XmlNamespaceManager]::new($theme.NameTable)
    $namespaces.AddNamespace('j', 'http://schemas.jalium.ui/2024')
    $markupNamespace = 'http://schemas.microsoft.com/winfx/2006/xaml'
    $namespaces.AddNamespace('x', $markupNamespace)
    foreach ($style in $theme.SelectNodes('/j:ResourceDictionary/j:Style', $namespaces)) {
        if (!(Test-EditorType $style ($style.GetAttribute('TargetType')) $id $control)) { continue }
        $key = $style.GetAttribute('Key', $markupNamespace)
        if ($key -and !(Test-EditorType $style $key $id $control)) { continue }
        $setter = "j:Setter[@Property='Template']"
        $templates = $style.SelectNodes("$setter/j:ControlTemplate | $setter/j:Setter.Value/j:ControlTemplate", $namespaces)
        foreach ($template in $templates) {
            if (!(Test-EditorType $template ($template.GetAttribute('TargetType')) $id $control)) { continue }
            $surface = $template.SelectSingleNode("j:*[not(contains(local-name(), '.')) and (@x:Name='$requiredPart' or @Name='$requiredPart')]", $namespaces)
            if ($surface) { return $true }
        }
    }
    return $false
}

foreach ($product in $packageKinds) {
    $id = "Jalium.Works.$product"
    $control = $products[$product]
    $theme = if ($product -eq 'Sdk') { 'Foundation' } elseif ($control) { $product }
    $targets = @($portable)
    if ($theme) { $targets += $windows }
    $worksDependencies = @(switch ($product) {
        'Engine' { }
        'Output' { 'Jalium.Works.Engine' }
        'Sdk' { 'Jalium.Works.Engine'; 'Jalium.Works.Output' }
        default { $shared }
    })
    $referenceAllowlist = if ($control) { $worksDependencies + @('Jalium.Works.Engine', 'Jalium.Works.Output') } else { $worksDependencies }
    $zip = [IO.Compression.ZipFile]::OpenRead((Join-Path $PackageDirectory "$id.$ReleaseVersion.nupkg"))
    try {
        $manifestReader = [IO.StreamReader]::new($zip.GetEntry("$id.nuspec").Open())
        try { [xml]$manifest = $manifestReader.ReadToEnd() } finally { $manifestReader.Dispose() }
        $groups = @($manifest.package.metadata.dependencies.group)
        if ($manifest.package.metadata.id -ne $id -or $manifest.package.metadata.version -ne "$ReleaseVersion" -or
            (Compare-Object $targets @($groups.targetFramework))) {
            throw "$id has unexpected NuGet identity or targets."
        }
        $assemblies = @($zip.Entries | Where-Object { $_.Name -like 'Jalium.Works.*.dll' })
        $ownedAssemblies = @($targets | ForEach-Object { "lib/$_/$id.dll" })
        if (Compare-Object $ownedAssemblies @($assemblies.FullName)) {
            throw "$id contains an unexpected Works assembly payload."
        }
        $firstPartyRuntime = $ReleaseVersion -ge [version]'0.38.0' -and $product -in @('Engine', 'Output')
        if ($firstPartyRuntime) {
            $libraries = @($zip.Entries | Where-Object { $_.Name -match '\.(dll|dylib|so(?:\.\d+)*)$' })
            if (Compare-Object $ownedAssemblies @($libraries.FullName)) {
                throw "$id ships an unexpected runtime library."
            }
        }

        foreach ($target in $targets) {
            $dependencies = @(($groups | Where-Object targetFramework -eq $target).dependency |
                Where-Object { $_.id -and ($firstPartyRuntime -or $_.id -like 'Jalium.*') } | ForEach-Object id)
            $expected = @($worksDependencies)
            if ($product -eq 'Mail' -and $target -eq $portable) { $expected = @() }
            if ($target -eq $windows) { $expected += 'Jalium.UI.Desktop' }
            if (Compare-Object $expected $dependencies) { throw "$id has unexpected dependencies for $target." }
            $themeResource = if ($target -eq $windows) { "$id.Themes.$theme.jalxaml" }
            $assembly = Get-AssemblyContents $zip.GetEntry("lib/$target/$id.dll") $themeResource
            $references = @($assembly.References | Where-Object { $_ -like 'Jalium.Works.*' })
            if ($assembly.Name -ne $id -or @($references | Where-Object { $_ -notin $referenceAllowlist }).Count) {
                throw "$id has an unexpected assembly identity or dependency for $target."
            }
            if ($firstPartyRuntime) {
                $allowedAssemblies = $frameworkAssemblies + $worksDependencies
                $allowedNativeModules = switch ($product) {
                    'Engine' { 'libc' } # Exclusive file publication on Unix
                    'Output' { 'dwrite.dll' }
                }
                $unexpected = @($assembly.References | Where-Object { $_ -notin $allowedAssemblies }) +
                    @($assembly.NativeModules | Where-Object { $_ -notin $allowedNativeModules })
                if ($unexpected.Count) { throw "$id references third-party runtime libraries for ${target}: $($unexpected -join ', ')." }
            }
            $editorTypes = @($assembly.Types | Where-Object { ($_ -split '\.')[-1] -in $knownControls })
            $resources = @($assembly.Resources | Where-Object { $_ -match '\.(jalxaml|uic)$' })
            if ($target -eq $portable) {
                if ($resources.Count -or @($assembly.References -like 'Jalium.UI.*').Count -or
                    $editorTypes.Count -or $assembly.ThemeFactories.Count) {
                    throw "$id contains Windows UI in its portable assembly."
                }
                continue
            }
            if (!$assembly.ThemeText -or "$id.$theme.uic" -notin $resources) {
                throw "$id is missing its embedded default theme."
            }
            if (!$control) {
                if ($editorTypes.Count -or $assembly.ThemeFactories.Count) {
                    throw "$id contains a product editor or product theme factory."
                }
                continue
            }
            $expectedEditors = @("$id.$control")
            $expectedFactories = @("$id.${product}Sdk")
            if ($product -eq 'Mail' -and $calendarIncluded) {
                if ("$id.MicrosoftGraphDelegation" -in $assembly.Types -or "$id.MailDelegationPane" -in $assembly.Types) {
                    $expectedEditors += "$id.MailDelegationPane"
                    if ("$id.MicrosoftGraphDelegation" -notin $assembly.Types -or
                        !(Test-EditorTemplate $assembly.ThemeText $id 'MailDelegationPane' 'PART_DelegationSurface')) {
                        throw "$id is missing its delegation API or the default shared mailbox template."
                    }
                }
                $expectedEditors += "$id.CalendarWorkspace"
                $expectedFactories += "$id.CalendarSdk"
                $calendarAssembly = Get-AssemblyContents $zip.GetEntry("lib/$target/$id.dll") "$id.Themes.Calendar.jalxaml"
                if (!$calendarAssembly.ThemeText -or "$id.Calendar.uic" -notin $resources -or
                    !(Test-EditorTemplate $calendarAssembly.ThemeText $id 'CalendarWorkspace')) {
                    throw "$id is missing its default CalendarWorkspace ControlTemplate."
                }
                if ("$id.CalendarMeetingSearch" -in $assembly.Types -or "$id.CalendarMeetingPlanner" -in $assembly.Types) {
                    $expectedEditors += "$id.CalendarMeetingPlanner"
                    if ("$id.CalendarMeetingSearch" -notin $assembly.Types -or
                        !(Test-EditorTemplate $calendarAssembly.ThemeText $id 'CalendarMeetingPlanner' 'PART_PlannerSurface')) {
                        throw "$id is missing its meeting search API or the default meeting planner template."
                    }
                }
                if ($remindersIncluded) {
                    $expectedEditors += "$id.CalendarReminderCenter"
                    if (!(Test-EditorTemplate $calendarAssembly.ThemeText $id 'CalendarReminderCenter' 'PART_ReminderSurface')) {
                        throw "$id is missing its default CalendarReminderCenter ControlTemplate."
                    }
                }
            }
            if ($product -eq 'Mail' -and $contactsIncluded) {
                $expectedEditors += "$id.ContactsWorkspace"
                $expectedFactories += "$id.ContactsSdk"
                $contactsAssembly = Get-AssemblyContents $zip.GetEntry("lib/$target/$id.dll") "$id.Themes.Contacts.jalxaml"
                if (!$contactsAssembly.ThemeText -or "$id.Contacts.uic" -notin $resources -or
                    !(Test-EditorTemplate $contactsAssembly.ThemeText $id 'ContactsWorkspace')) {
                    throw "$id is missing its default ContactsWorkspace ControlTemplate."
                }
            }
            if ($product -eq 'Mail' -and $tasksIncluded) {
                $expectedEditors += "$id.TasksWorkspace", "$id.TaskReminderCenter"
                $expectedFactories += "$id.TasksSdk"
                $taskAssembly = Get-AssemblyContents $zip.GetEntry("lib/$target/$id.dll") "$id.Themes.Tasks.jalxaml"
                if (!$taskAssembly.ThemeText -or "$id.Tasks.uic" -notin $resources -or
                    !(Test-EditorTemplate $taskAssembly.ThemeText $id 'TasksWorkspace') -or
                    !(Test-EditorTemplate $taskAssembly.ThemeText $id 'TaskReminderCenter' 'PART_ReminderSurface')) {
                    throw "$id is missing its default task workspace or reminder ControlTemplate."
                }
            }
            if (Compare-Object $expectedEditors $editorTypes -CaseSensitive) {
                throw "$id does not own its expected public product controls."
            }
            if (Compare-Object $expectedFactories @($assembly.ThemeFactories) -CaseSensitive) {
                throw "$id is missing its expected Windows CreateTheme APIs."
            }
            if (!(Test-EditorTemplate $assembly.ThemeText $id $control)) {
                throw "$id does not embed a default ControlTemplate for its own $control with a PART_EditorSurface root."
            }
        }
    } finally { $zip.Dispose() }
    if ($theme) {
        $themes = if ($product -eq 'Mail' -and $calendarIncluded) { "$theme.jalxaml, Calendar.jalxaml" } else { "$theme.jalxaml" }
        if ($product -eq 'Mail' -and $contactsIncluded) { $themes += ', Contacts.jalxaml' }
        if ($product -eq 'Mail' -and $tasksIncluded) { $themes += ', Tasks.jalxaml' }
        [pscustomobject]@{ Package = $id; PortableTarget = $portable; WindowsTarget = $windows; Theme = $themes }
    }
}
