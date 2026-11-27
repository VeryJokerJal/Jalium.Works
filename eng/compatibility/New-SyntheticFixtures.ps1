[CmdletBinding()]
param([Parameter(Mandatory)][string] $Destination)

$ErrorActionPreference = 'Stop'
$output = [IO.Path]::GetFullPath($Destination)
[IO.Directory]::CreateDirectory($output) | Out-Null
if ([IO.Directory]::EnumerateFileSystemEntries($output).GetEnumerator().MoveNext()) {
    throw 'Choose an empty directory for generated fixtures.'
}
$utf8 = [Text.UTF8Encoding]::new($false)
$stamp = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
$relationships = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
$packageRelationships = 'http://schemas.openxmlformats.org/package/2006/relationships'
$contentTypes = 'http://schemas.openxmlformats.org/package/2006/content-types'
$officeMime = 'application/vnd.openxmlformats-officedocument'

function Add-Part($archive, [string] $name, [byte[]] $bytes) {
    $entry = $archive.CreateEntry($name, [IO.Compression.CompressionLevel]::NoCompression)
    $entry.LastWriteTime = $stamp
    $stream = $entry.Open()
    try { $stream.Write($bytes) } finally { $stream.Dispose() }
}

function Write-Package([string] $name, [System.Collections.IDictionary] $parts) {
    $file = [IO.File]::Open((Join-Path $output $name), [IO.FileMode]::CreateNew)
    try {
        $archive = [IO.Compression.ZipArchive]::new($file, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($path in $parts.Keys) {
                $bytes = $parts[$path]
                if ($bytes -is [string]) { $bytes = $utf8.GetBytes($bytes.ReplaceLineEndings("`n")) }
                Add-Part $archive $path $bytes
            }
        } finally { $archive.Dispose() }
    } finally { $file.Dispose() }
}

function Get-Types([System.Collections.IDictionary] $parts) {
    $overrides = foreach ($path in $parts.Keys) {
        '<Override PartName="/{0}" ContentType="{1}.{2}+xml" />' -f $path, $officeMime, $parts[$path]
    }
    '<Types xmlns="{0}"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml" />{1}</Types>' -f $contentTypes, ($overrides -join '')
}

function Get-Relations([string] $kind, [string[]] $targets) {
    $items = for ($index = 0; $index -lt $targets.Count; $index++) {
        '<Relationship Id="rId{0}" Type="{1}/{2}" Target="{3}" />' -f ($index + 1), $relationships, $kind, $targets[$index]
    }
    '<Relationships xmlns="{0}">{1}</Relationships>' -f $packageRelationships, ($items -join '')
}

function Write-Word([string] $name, [string] $document) {
    Write-Package $name ([ordered]@{
        '[Content_Types].xml' = Get-Types ([ordered]@{'word/document.xml'='wordprocessingml.document.main'})
        '_rels/.rels' = Get-Relations 'officeDocument' @('word/document.xml')
        'word/document.xml' = $document
    })
}

function Write-Workbook([string] $name, [System.Collections.IDictionary] $sheets) {
    $types = [ordered]@{'xl/workbook.xml'='spreadsheetml.sheet.main'}
    $parts = [ordered]@{'[Content_Types].xml'=''; '_rels/.rels' = Get-Relations 'officeDocument' @('xl/workbook.xml')}
    $sheetEntries = [Collections.Generic.List[string]]::new()
    $targets = [Collections.Generic.List[string]]::new()
    $schema = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    $index = 0
    foreach ($sheet in $sheets.Keys) {
        $index++
        $target = "worksheets/sheet$index.xml"
        $targets.Add($target)
        $types["xl/$target"] = 'spreadsheetml.worksheet'
        $parts["xl/$target"] = '<worksheet xmlns="{0}"><sheetData>{1}</sheetData></worksheet>' -f $schema, $sheets[$sheet]
        $sheetEntries.Add(('<sheet name="{0}" sheetId="{1}" r:id="rId{1}" />' -f $sheet, $index))
    }
    $parts['[Content_Types].xml'] = Get-Types $types
    $parts['xl/_rels/workbook.xml.rels'] = Get-Relations 'worksheet' $targets.ToArray()
    $parts['xl/workbook.xml'] = '<workbook xmlns="{0}" xmlns:r="{1}"><sheets>{2}</sheets></workbook>' -f $schema, $relationships, ($sheetEntries -join '')
    Write-Package $name $parts
}

function Write-Pdf([string] $name, [string] $commands, [int] $rotation = 0) {
    $objects = @(
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Count 1 /Kids [3 0 R] >>',
        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 360 480] /Rotate $rotation /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>",
        '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>',
        "<< /Length $($commands.Length) >>`nstream`n$commands`nendstream"
    )
    $body = [Text.StringBuilder]::new("%PDF-1.4`n")
    $offsets = for ($i = 0; $i -lt $objects.Count; $i++) {
        $body.Length
        [void]$body.Append("$($i + 1) 0 obj`n$($objects[$i])`nendobj`n")
    }
    $xref = $body.Length
    [void]$body.Append("xref`n0 $($objects.Count + 1)`n0000000000 65535 f `n")
    foreach ($offset in $offsets) {
        [void]$body.Append($offset.ToString('0000000000', [cultureinfo]::InvariantCulture)).Append(" 00000 n `n")
    }
    [void]$body.Append("trailer`n<< /Root 1 0 R /Size $($objects.Count + 1) >>`nstartxref`n$xref`n%%EOF`n")
    $file = [IO.File]::Open((Join-Path $output $name), [IO.FileMode]::CreateNew)
    try { $file.Write([Text.Encoding]::ASCII.GetBytes($body.ToString())) } finally { $file.Dispose() }
}

Write-Word 'word-report.docx' @'
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
<w:p><w:r><w:t>Corpus Word report</w:t></w:r></w:p>
<w:p><w:r><w:t>Quarterly orders were confirmed.</w:t></w:r></w:p>
<w:sectPr><w:pgSz w:w="12240" w:h="15840" /></w:sectPr></w:body></w:document>
'@

Write-Word 'word-odd-section.docx' @'
<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body>
<w:p><w:pPr><w:sectPr><w:pgSz w:w="12240" w:h="15840" /></w:sectPr></w:pPr><w:r><w:t>First section marker</w:t></w:r></w:p>
<w:p><w:r><w:t>Odd section marker</w:t></w:r></w:p>
<w:sectPr><w:type w:val="oddPage" /><w:pgSz w:w="15840" w:h="12240" w:orient="landscape" /><w:pgNumType w:start="7" /></w:sectPr>
</w:body></w:document>
'@
Write-Word 'word-missing-body.docx' '<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main" />'

Write-Workbook 'workbook-budget.xlsx' ([ordered]@{
    Budget='<row r="1"><c r="A1"><v>19</v></c></row><row r="2"><c r="A2"><v>21</v></c><c r="B2"><f>SUM(A1:A2)</f><v>40</v></c></row>'
})
Write-Workbook 'workbook-last-address.xlsx' ([ordered]@{
    Inputs='<row r="1"><c r="A1"><v>5</v></c></row><row r="1048576"><c r="A1048576"><v>37</v></c><c r="XFD1048576"><v>79</v></c></row>'
    Summary='<row r="2"><c r="B2"><f>SUM(Inputs!A:A)</f><v>42</v></c><c r="C2"><f>Inputs!XFD1048576</f><v>79</v></c></row>'
})
Write-Workbook 'workbook-duplicate-address.xlsx' ([ordered]@{
    Duplicate='<row r="1"><c r="A1"><v>2</v></c><c r="A1"><v>3</v></c></row>'
})

$base = Join-Path $PSScriptRoot 'brand-review.pptx'
$profile = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'powerpoint-20625.zh-CN.json') -Raw | ConvertFrom-Json
if ((Get-FileHash -LiteralPath $base).Hash -ne $profile.fixtureSha256) { throw 'The frozen PowerPoint source digest does not match.' }
$original = [IO.Compression.ZipFile]::OpenRead($base)
try {
    $hiddenFirst = [ordered]@{}
    foreach ($entry in $original.Entries) {
        $source = $entry.Open()
        $memory = [IO.MemoryStream]::new()
        try {
            $source.CopyTo($memory)
            $hiddenFirst[$entry.FullName] = $memory.ToArray()
        } finally { $memory.Dispose(); $source.Dispose() }
    }
} finally { $original.Dispose() }
$firstSlide = 'ppt/slides/slide1.xml'
$slide = [Xml.Linq.XDocument]::Parse($utf8.GetString($hiddenFirst[$firstSlide]))
$slide.Root.SetAttributeValue('show', '0')
$hiddenFirst[$firstSlide] = $slide.ToString([Xml.Linq.SaveOptions]::DisableFormatting)
Write-Package 'deck-hidden-first.pptx' $hiddenFirst
$hiddenFirst.Remove($firstSlide)
Write-Package 'deck-missing-slide.pptx' $hiddenFirst

Write-Pdf 'pdf-searchable.pdf' 'BT /F1 18 Tf 45 360 Td (Corpus shipping ledger) Tj ET'
Write-Pdf 'pdf-vector-only.pdf' '0.1 0.3 0.4 rg 45 300 270 70 re f' 90
$truncated = [IO.File]::Open((Join-Path $output 'pdf-truncated.pdf'), [IO.FileMode]::CreateNew)
try { $truncated.Write([Text.Encoding]::ASCII.GetBytes("%PDF-1.4`n1 0 obj`n")) } finally { $truncated.Dispose() }
