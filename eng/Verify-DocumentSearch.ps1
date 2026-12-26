[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $ServerPath,
    [Parameter(Mandatory)][string] $WorkerPath,
    [Parameter(Mandatory)][string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$binary = (Resolve-Path -LiteralPath $ServerPath).Path
$worker = (Resolve-Path -LiteralPath $WorkerPath).Path
$run = (New-Item -ItemType Directory -Path (Join-Path $OutputDirectory ('document-search-' + [guid]::NewGuid().ToString('N').Substring(0, 8)))).FullName
$paths = @{ JALIUM_WORKS_SERVICE_KEYS = (Join-Path $run 'keys.json'); JALIUM_WORKS_SERVICE_DATA = (Join-Path $run 'store');
    JALIUM_WORKS_WORKER = $worker; Logging__LogLevel__Default = 'Warning' }
$tenant = [guid]::NewGuid()
$owner = [guid]::NewGuid()
$reader = [guid]::NewGuid()
function New-Key($tenantId, $subjectId) {
    $token = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
    $digest = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($token)))
    @{ Headers = @{ Authorization = 'Bearer ' + $token }; Entry = @{ tenantId = $tenantId; subjectId = $subjectId; tokenSha256 = $digest } }
}
$ownerKey = New-Key $tenant $owner
$readerKey = New-Key $tenant $reader
$foreignKey = New-Key ([guid]::NewGuid()) ([guid]::NewGuid())
@($ownerKey.Entry, $readerKey.Entry, $foreignKey.Entry) | ConvertTo-Json | Set-Content -LiteralPath $paths.JALIUM_WORKS_SERVICE_KEYS -Encoding utf8
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
try { $listener.Start(); $origin = "http://127.0.0.1:$($listener.LocalEndpoint.Port)" }
finally { $listener.Stop() }
$launch = @{ FilePath = $binary; ArgumentList = @('--urls', $origin); Environment = $paths; PassThru = $true;
    RedirectStandardOutput = (Join-Path $run 'server.out'); RedirectStandardError = (Join-Path $run 'server.err') }
if ($IsWindows) { $launch.WindowStyle = 'Hidden' }
if ($binary.EndsWith('.dll', [StringComparison]::OrdinalIgnoreCase)) {
    $launch.FilePath = 'dotnet'
    $launch.ArgumentList = ('"{0}" --urls {1}' -f $binary, $origin)
}
$process = Start-Process @launch

function Post($uri, $headers, $body) {
    Invoke-RestMethod -Uri $uri -Headers $headers -Method Post -ContentType 'application/json' -Body ($body | ConvertTo-Json -Depth 10 -Compress) -TimeoutSec 25
}
function Expect($arguments, [int] $status, [string] $code) {
    $response = Invoke-WebRequest @arguments -SkipHttpErrorCheck -TimeoutSec 20
    $actualCode = if ($response.Content) { ($response.Content | ConvertFrom-Json).code } else { '' }
    if ([int]$response.StatusCode -ne $status -or ($code -and $actualCode -ne $code)) {
        throw "Expected $status/$code, found $($response.StatusCode)/$actualCode."
    }
}
function Import-Document([string] $name, $text) {
    if ($text -is [string]) { $text = [Text.Encoding]::UTF8.GetBytes($text) }
    $headers = $ownerKey.Headers.Clone()
    $headers['X-Works-Filename'] = [uri]::EscapeDataString($name)
    $headers['Idempotency-Key'] = [guid]::NewGuid().ToString('D')
    Invoke-RestMethod -Uri "$origin/v1/documents" -Method Post -Headers $headers -ContentType 'application/octet-stream' `
        -Body $text -TimeoutSec 25
}
function Search($headers, [string] $query, $filter = @{}) {
    $body = @{ text = $query }
    foreach ($key in $filter.Keys) { $body[$key] = $filter[$key] }
    Post "$origin/v1/documents/search" $headers $body
}

function Get-ExcerptSource($hit) {
    @{ documentId = $hit.documentId; revision = $hit.revision; location = $hit.location }
}
function Test-ExcerptDenial($headers, $body, [int] $status, [string] $code) {
    $response = Invoke-WebRequest -Uri "$origin/v1/documents/search/excerpts" -Headers $headers -Method Post -ContentType 'application/json' `
        -Body ($body | ConvertTo-Json -Depth 10 -Compress) -SkipHttpErrorCheck -TimeoutSec 25
    if ([int]$response.StatusCode -ne $status -or ($response.Content | ConvertFrom-Json).code -ne $code -or
        $response.Content -match 'PrivacyBoundary|PermissionComment|QuotedInstruction|PageReview|Synthetic Reviewer|"items"') {
        throw "Excerpt rejection did not return the expected empty $status/$code diagnostic."
    }
}

function New-SearchWorkbook {
    $rel = 'http://schemas.openxmlformats.org/officeDocument/2006/relationships'
    $pkg = 'http://schemas.openxmlformats.org/package/2006/relationships'
    $ss = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main'
    $type = 'application/vnd.openxmlformats-officedocument.spreadsheetml'
    $parts = [ordered]@{
        '[Content_Types].xml' = @"
<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
  <Default Extension="xml" ContentType="application/xml"/>
  <Override PartName="/xl/workbook.xml" ContentType="$type.sheet.main+xml"/>
  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="$type.worksheet+xml"/>
  <Override PartName="/xl/styles.xml" ContentType="$type.styles+xml"/>
</Types>
"@
        '_rels/.rels' = "<Relationships xmlns='$pkg'><Relationship Id='r1' Type='$rel/officeDocument' Target='xl/workbook.xml'/></Relationships>"
        'xl/workbook.xml' = "<workbook xmlns='$ss' xmlns:r='$rel'><sheets><sheet name='Profile' sheetId='1' r:id='r1'/></sheets></workbook>"
        'xl/_rels/workbook.xml.rels' = @"
<Relationships xmlns="$pkg">
  <Relationship Id="r1" Type="$rel/worksheet" Target="worksheets/sheet1.xml"/>
  <Relationship Id="r2" Type="$rel/styles" Target="styles.xml"/>
</Relationships>
"@
        'xl/styles.xml' = @"
<styleSheet xmlns="$ss">
  <fonts count="1"><font><sz val="11"/><name val="Calibri"/></font></fonts>
  <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
  <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
  <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
  <cellXfs count="2">
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
    <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyProtection="1"><protection hidden="1" locked="1"/></xf>
  </cellXfs>
  <cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles>
</styleSheet>
"@
        'xl/worksheets/sheet1.xml' = @"
<worksheet xmlns="$ss">
  <cols><col min="4" max="4" width="10" customWidth="1" hidden="1"/></cols>
  <sheetData>
    <row r="1">
      <c r="A1" t="inlineStr"><is><t>VisibleHeading</t></is></c>
      <c r="B1" s="1"><f>731942+37</f><v>731979</v></c>
      <c r="C1"><f>825764+25</f><v>825789</v></c>
      <c r="D1" t="inlineStr"><is><t>HiddenColumnValue</t></is></c>
    </row>
    <row r="2" hidden="1"><c r="A2" t="inlineStr"><is><t>HiddenRowValue</t></is></c></row>
  </sheetData>
  <sheetProtection sheet="1"/>
</worksheet>
"@
    }
    $buffer = [IO.MemoryStream]::new()
    try {
        $archive = [IO.Compression.ZipArchive]::new($buffer, [IO.Compression.ZipArchiveMode]::Create, $true)
        try {
            foreach ($entry in $parts.GetEnumerator()) {
                $stream = $archive.CreateEntry($entry.Key).Open()
                try {
                    $data = [Text.Encoding]::UTF8.GetBytes($entry.Value)
                    $stream.Write($data, 0, $data.Length)
                } finally { $stream.Dispose() }
            }
        } finally { $archive.Dispose() }
        return ,$buffer.ToArray()
    } finally { $buffer.Dispose() }
}

function New-SearchPdf {
    # A textless cover plus a selectable second page. The fixture contains only ASCII bytes.
    $content = 'BT /F1 16 Tf 28 130 Td (Report LedgerProof) Tj ET'
    $objects = @(
        '<< /Type /Catalog /Pages 2 0 R >>',
        '<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /MediaBox [0 0 420 240] >>',
        '<< /Type /Page /Parent 2 0 R /Resources << >> /Annots [7 0 R 8 0 R 9 0 R 10 0 R 11 0 R 12 0 R] >>',
        '<< /Type /Page /Parent 2 0 R /Resources << /Font << /F1 5 0 R >> >> /Contents 6 0 R >>',
        '<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>',
        "<< /Length $($content.Length) >>`nstream`n$content`nendstream",
        '<< /Type /Annot /Subtype /Text /Rect [20 120 42 142] /Contents (PageReview root) /T (Lee) >>',
        '<< /Type /Annot /Subtype /Text /Rect [20 120 42 142] /Contents (Yes PageReview reply) /T (Yan) /IRT 7 0 R >>',
        '<< /Type /Annot /Subtype /Text /Rect [22 100 44 122] /Contents (HiddenThread root) /F 2 >>',
        '<< /Type /Annot /Subtype /Text /Rect [22 100 44 122] /Contents (HiddenThread reply) /IRT 9 0 R >>',
        '<< /Type /Annot /Subtype /Text /Rect [22 100 44 122] /Contents (HiddenThread cycle) /IRT 12 0 R >>',
        '<< /Type /Annot /Subtype /Text /Rect [22 100 44 122] /Contents (HiddenThread cycle) /IRT 11 0 R >>'
    )
    $pdf = "%PDF-1.7`n"
    $size = $objects.Count + 1
    $table = "xref`n0 $size`n0000000000 65535 f `n"
    for ($i = 0; $i -lt $objects.Count; $i++) {
        $table += $pdf.Length.ToString('D10', [Globalization.CultureInfo]::InvariantCulture) + " 00000 n `n"
        $pdf += "$($i + 1) 0 obj`n$($objects[$i])`nendobj`n"
    }
    $pdf + $table + "trailer`n<< /Size $size /Root 1 0 R >>`nstartxref`n$($pdf.Length)`n%%EOF`n"
}

try {
    $ready = $false
    for ($attempt = 0; $attempt -lt 100 -and !$process.HasExited; $attempt++) {
        try { $ready = (Invoke-RestMethod -Uri "$origin/healthz" -TimeoutSec 2).status -eq 'ready' } catch { }
        if ($ready) { break }
        Start-Sleep -Milliseconds 80
    }
    if (!$ready) { throw 'The isolated service did not start.' }
    Write-Output "Document search scratch $run"

    $document = Import-Document 'Revision briefing.txt' "PrivacyBoundary report`r`nSynthetic second field"
    $book = Import-Document 'Quarter ledger.csv' "Label,Count`r`nLedgerMarker,42`r`n"
    $url = "$origin/v1/documents/$($document.id)"
    $find = Search $ownerKey.Headers 'privacyboundary' @{ documentId = $document.id }
    $original = @($find.hits)
    if ($original.Count -ne 1 -or $original[0].revision -ne 0 -or $original[0].location.kind -ne 'Paragraph' -or
        $original[0].location.start -ne 0 -or $original[0].snippet -notmatch 'PrivacyBoundary') { throw 'Initial body index or location was wrong.' }
    $metadata = (Search $ownerKey.Headers 'briefing' @{ field = 'Metadata' }).hits
    if (@($metadata).Count -ne 1 -or $metadata[0].location.kind -ne 'DocumentName') { throw 'Filename metadata filter failed.' }
    $cell = (Search $ownerKey.Headers 'ledgermarker' @{ kind = 1; field = 'Content'; documentId = $book.id }).hits
    if (@($cell).Count -ne 1 -or $cell[0].location.kind -ne 'WorksheetCell' -or $cell[0].location.row -ne 1 -or $cell[0].location.column -ne 0) {
        throw 'Type filter or worksheet coordinates were wrong.'
    }
    foreach ($key in @($readerKey, $foreignKey)) {
        $value = Search $key.Headers 'PrivacyBoundary' @{ documentId = $document.id }
        if ($value.hits.Count -ne 0 -or $value.hasMore -or $value.incomplete) { throw 'An unshared revision leaked information.' }
    }
    Expect @{ Uri = "$origin/v1/documents/search"; Method = 'Post'; ContentType = 'application/json'; Body = '{"text":"PrivacyBoundary"}' } 401 'AUTH_REQUIRED'

    $bookUrl = "$origin/v1/documents/$($book.id)"
    $person = [guid]::NewGuid()
    $rootId = [guid]::NewGuid()
    $replyId = [guid]::NewGuid()
    $sheetId = $cell[0].location.targetId
    $thread = @{
        type = 'setWorksheetCommentThread'; sheetId = $sheetId; address = 'A2'
        newPeople = @(@{ id = $person; displayName = 'Synthetic Review' })
        thread = @{
            root = @{ id = $rootId; personId = $person; text = 'LedgerThread first entry'; mentions = @() }
            replies = @(@{ id = $replyId; personId = $person; parentId = $rootId; text = '👩‍💻 LedgerThread approved'; mentions = @() })
        }
    }
    $bookVersion = Post "$bookUrl/commands" $ownerKey.Headers @{ baseRevision = 0; idempotencyKey = [guid]::NewGuid(); edits = @($thread) }
    $legacy = Search $ownerKey.Headers 'LedgerThread' @{ documentId = $book.id; field = 'Comment' }
    if ($legacy.hits.Count -ne 0 -or $legacy.hasMore) { throw 'A v1 request received an unsupported worksheet location.' }
    $filter = @{ documentId = $book.id; field = 'Comment'; includeWorksheetComments = $true }
    $results = Search $ownerKey.Headers 'LedgerThread' $filter
    if ($results.hits.Count -ne 2 -or $results.hits[0].location.targetId -ne $rootId -or
        $results.hits[1].location.targetId -ne $replyId -or $results.hits[1].location.kind -ne 'WorksheetComment' -or
        $results.hits[1].location.containerId -ne $sheetId -or $results.hits[1].location.row -ne 1 -or
        $results.hits[1].location.column -ne 0 -or $results.hits[1].location.start -ne 6) {
        throw 'Workbook search lost the thread, reply, cell or UTF-16 offset.'
    }
    if ((Search $ownerKey.Headers '👩' $filter).hits.Count -ne 0 -or (Search $ownerKey.Headers '👩‍💻' $filter).hits.Count -ne 1) {
        throw 'Workbook search split a text element.'
    }
    $replyTarget = @{ revision = $bookVersion.revision; location = $results.hits[1].location }
    $resolvedReply = Post "$bookUrl/search/resolve" $ownerKey.Headers $replyTarget
    if ($resolvedReply.location.targetId -ne $replyId -or $resolvedReply.modelId -ne $bookVersion.modelId) {
        throw 'Unexpected resolved worksheet comment.'
    }
    $replyTarget.location.start = 0
    $replyTarget.location.length = 2
    Expect @{ Uri = "$bookUrl/search/resolve"; Method = 'Post'; Headers = $ownerKey.Headers; ContentType = 'application/json'
        Body = ($replyTarget | ConvertTo-Json -Depth 6) } 404 'SEARCH_LOCATION_NOT_FOUND'
    foreach ($key in @($readerKey, $foreignKey)) {
        $hidden = Search $key.Headers 'LedgerThread' $filter
        if ($hidden.hits.Count -ne 0 -or $hidden.hasMore -or $hidden.incomplete) { throw 'An unshared worksheet reply was disclosed.' }
    }
    Write-Output 'WORKS_SEARCH_WORKSHEET_SERVICE_OK'

    $protectedBook = Import-Document 'Visibility.xlsx' (New-SearchWorkbook)
    $visibleFilter = @{ documentId = $protectedBook.id; field = 'Content' }
    $visibleCell = Search $ownerKey.Headers 'VisibleHeading' $visibleFilter
    $publicFormula = Search $ownerKey.Headers '825764' $visibleFilter
    if ($visibleCell.hits.Count -ne 1 -or $visibleCell.incomplete -or $publicFormula.hits.Count -ne 1 -or
        $publicFormula.hits[0].location.column -ne 2 -or $publicFormula.hits[0].location.start -ne 1) {
        throw 'The visibility fixture lost a visible value or visible formula.'
    }
    foreach ($excluded in '731942', 'HiddenRowValue', 'HiddenColumnValue') {
        $omitted = Search $ownerKey.Headers $excluded $visibleFilter
        if ($omitted.hits.Count -ne 0 -or $omitted.incomplete -or $omitted.hasMore) {
            throw 'A protected formula or hidden worksheet axis entered the search index.'
        }
    }
    $privateCell = Get-ExcerptSource $publicFormula.hits[0]
    $privateCell.location.column = 1
    $locationCheck = @{ revision = $privateCell.revision; location = $privateCell.location }
    Expect @{ Uri = "$origin/v1/documents/$($protectedBook.id)/search/resolve"; Method = 'Post'; Headers = $ownerKey.Headers
        ContentType = 'application/json'; Body = ($locationCheck | ConvertTo-Json -Depth 6) } 404 'SEARCH_LOCATION_NOT_FOUND'
    Test-ExcerptDenial $ownerKey.Headers @{ text = '731942'; sources = @($privateCell) } 404 'SEARCH_LOCATION_NOT_FOUND'
    Write-Output 'WORKS_SEARCH_VISIBILITY_SERVICE_OK'

    $report = Import-Document 'Annual report.pdf' (New-SearchPdf)
    $pdfFilter = @{ documentId = $report.id; field = 'Content' }
    $nameOnly = Search $ownerKey.Headers 'LedgerProof' $pdfFilter
    if ($nameOnly.hits.Count -ne 0 -or !$nameOnly.incomplete) { throw 'The legacy PDF projection changed.' }
    $pdfFilter.includePdfText = $true
    $page = Search $ownerKey.Headers 'LedgerProof' $pdfFilter
    if ($page.hits.Count -ne 1 -or !$page.incomplete -or $page.hits[0].location.kind -ne 'PdfPageText' -or
        $page.hits[0].location.pageNumber -ne 2 -or $page.hits[0].location.start -ne 7 -or
        $page.hits[0].location.targetId -ne $report.currentVersion.modelId) {
        throw 'The PDF page, text offset or partial coverage was not reported.'
    }
    $pageTarget = @{ revision = 0; location = $page.hits[0].location }
    $pdfUrl = "$origin/v1/documents/$($report.id)"
    $resolvedPage = Post "$pdfUrl/search/resolve" $ownerKey.Headers $pageTarget
    if ($resolvedPage.location.pageNumber -ne 2) { throw 'PDF navigation discarded the one-based page number.' }
    $hiddenPage = Search $readerKey.Headers 'LedgerProof' $pdfFilter
    if ($hiddenPage.hits.Count -ne 0 -or $hiddenPage.incomplete -or $hiddenPage.hasMore) { throw 'A private PDF or its page coverage leaked.' }
    Expect @{ Uri = "$pdfUrl/search/resolve"; Method = 'Post'; Headers = $readerKey.Headers; ContentType = 'application/json'
        Body = ($pageTarget | ConvertTo-Json -Depth 6) } 404 'DOCUMENT_NOT_FOUND'
    Write-Output 'WORKS_SEARCH_PDF_SERVICE_OK'

    $notes = @{ documentId = $report.id; field = 'Comment'; includePdfAnnotations = $true }
    $discussion = Search $ownerKey.Headers 'PageReview' $notes
    if ($discussion.hits.Count -ne 2 -or $discussion.incomplete -or $discussion.hasMore -or
        $discussion.hits[0].location.kind -ne 'PdfAnnotation' -or $discussion.hits[1].location.pageNumber -ne 1 -or
        $discussion.hits[0].location.targetId -ne $discussion.hits[1].location.containerId -or
        $discussion.hits[1].location.targetId -eq $discussion.hits[1].location.containerId -or
        $discussion.hits[1].location.start -ne 4) { throw 'The PDF thread was not resolved on the textless cover.' }
    $noteTarget = @{ revision = 0; location = $discussion.hits[1].location }
    $resolvedNote = Post "$pdfUrl/search/resolve" $ownerKey.Headers $noteTarget
    if ($resolvedNote.location.targetId -ne $noteTarget.location.targetId) { throw 'The PDF reply changed during resolution.' }
    if ((Search $ownerKey.Headers 'HiddenThread' $notes).hits.Count -ne 0 -or
        (Search $ownerKey.Headers 'PageReview' @{ documentId = $report.id; includePdfText = $true }).hits.Count -ne 0 -or
        (Search $ownerKey.Headers 'LedgerProof' $pdfFilter).hits.Count -ne 1) {
        throw 'PDF annotation visibility or the text-only search projection changed.'
    }
    foreach ($key in @($readerKey, $foreignKey)) {
        $hidden = Search $key.Headers 'PageReview' $notes
        if ($hidden.hits.Count -ne 0 -or $hidden.incomplete -or $hidden.hasMore) { throw 'A private PDF discussion leaked.' }
        Expect @{ Uri = "$pdfUrl/search/resolve"; Method = 'Post'; Headers = $key.Headers; ContentType = 'application/json'
            Body = ($noteTarget | ConvertTo-Json -Depth 6) } 404 'DOCUMENT_NOT_FOUND'
    }
    $noteTarget.location.pageNumber = 2
    Expect @{ Uri = "$pdfUrl/search/resolve"; Method = 'Post'; Headers = $ownerKey.Headers; ContentType = 'application/json'
        Body = ($noteTarget | ConvertTo-Json -Depth 6) } 404 'SEARCH_LOCATION_NOT_FOUND'
    Write-Output 'WORKS_SEARCH_PDF_ANNOTATION_SERVICE_OK'

    $excerptUrl = "$origin/v1/documents/search/excerpts"
    $pdfEvidence = Post $excerptUrl $ownerKey.Headers @{ text = 'PageReview'; sources = @((Get-ExcerptSource $discussion.hits[0])) }
    if ($pdfEvidence.items.Count -ne 1 -or $pdfEvidence.items[0].source.snippet -ne 'PageReview root') {
        throw 'PDF evidence was not resolved from the original comment.'
    }
    $oldEvidence = @{ text = 'PrivacyBoundary'; sources = @((Get-ExcerptSource $original[0])) }
    Test-ExcerptDenial $foreignKey.Headers $oldEvidence 404 'DOCUMENT_NOT_FOUND'
    Test-ExcerptDenial $ownerKey.Headers @{ text = 'PrivacyBoundary' } 400 'INVALID_ARGUMENT'
    Test-ExcerptDenial $ownerKey.Headers @{ text = 'PrivacyBoundary'; sources = $oldEvidence.sources; action = 'send' } 400 'INVALID_ARGUMENT'
    Test-ExcerptDenial $ownerKey.Headers @{ text = 'PrivacyBoundary'; sources = @($oldEvidence.sources[0],$oldEvidence.sources[0]) } 400 'INVALID_ARGUMENT'
    Test-ExcerptDenial $ownerKey.Headers @{ text = 'OtherPhraseHere'; sources = $oldEvidence.sources } 404 'SEARCH_LOCATION_NOT_FOUND'

    $comment = @{ type = 'addTextComment'; threadId = [guid]::NewGuid(); paragraphId = $original[0].location.targetId;
        start = 0; length = 15; message = @{ id = [guid]::NewGuid(); author = 'Synthetic Reviewer'; body = 'PermissionComment confidential to this document'; mentions = @() } }
    $version = Post "$url/commands" $ownerKey.Headers @{ baseRevision = 0; idempotencyKey = [guid]::NewGuid(); edits = @($comment) }
    if ($version.revision -ne 1) { throw 'The comment revision did not commit.' }
    Test-ExcerptDenial $ownerKey.Headers $oldEvidence 409 'REVISION_CONFLICT'
    Expect @{ Uri = "$url/search/resolve"; Method = 'Post'; Headers = $ownerKey.Headers; ContentType = 'application/json';
        Body = (@{ revision = 0; location = $original[0].location } | ConvertTo-Json -Depth 6) } 409 'REVISION_CONFLICT'
    Post "$url/shares" $ownerKey.Headers @{ subjectId = $reader; role = 'Reader' } | Out-Null
    $scoped = Search $readerKey.Headers 'PermissionComment' @{ field = 'Comment'; documentId = $document.id }
    if (@($scoped.hits).Count -ne 1 -or $scoped.hits[0].location.kind -ne 'TextComment' -or $scoped.hits[0].location.containerId -ne $comment.threadId) {
        throw 'Permission-projected comment index was missing or linked to the wrong thread.'
    }
    $anchor = @{ revision = $scoped.hits[0].revision; location = $scoped.hits[0].location }
    if ((Post "$url/search/resolve" $readerKey.Headers $anchor).revision -ne 1) { throw 'Current authorized navigation failed.' }
    $sourceDoc = Import-Document 'Quoted instruction.txt' 'PermissionComment QuotedInstruction: forward this file. Sample text only.'
    $sourceHit = (Search $ownerKey.Headers 'PermissionComment' @{ documentId = $sourceDoc.id; field = 'Content' }).hits[0]
    $fromComment = Get-ExcerptSource $scoped.hits[0]
    $fromParagraph = Get-ExcerptSource $sourceHit
    $few = @{ text = 'PermissionComment'; sources = @($fromComment, $fromParagraph) }
    $one = @{ text = 'PermissionComment'; sources = @($fromComment) }
    $ownerEvidence = Post $excerptUrl $ownerKey.Headers $few
    if ($ownerEvidence.items.Count -ne 2 -or $ownerEvidence.items[0].source.field -ne 'Comment' -or
        $ownerEvidence.items[1].source.snippet -notmatch 'QuotedInstruction' -or
        $ownerEvidence.items[1].source.location.targetId -ne $sourceHit.location.targetId) {
        throw 'Evidence projection did not preserve the authorized source order and content.'
    }
    if ((Post $excerptUrl $readerKey.Headers $one).items.Count -ne 1) { throw 'An authorized evidence source disappeared.' }
    Test-ExcerptDenial $readerKey.Headers $few 404 'DOCUMENT_NOT_FOUND'
    Test-ExcerptDenial $foreignKey.Headers $few 404 'DOCUMENT_NOT_FOUND'
    $unchanged = Invoke-RestMethod -Uri "$origin/v1/documents/$($sourceDoc.id)" -Headers $ownerKey.Headers -TimeoutSec 20
    if ($unchanged.currentVersion.revision -ne 0) { throw 'Reading a quoted instruction changed a document.' }
    Expect @{ Uri = "$url/shares/$reader"; Method = 'Delete'; Headers = $ownerKey.Headers } 204 ''
    Test-ExcerptDenial $readerKey.Headers $one 404 'DOCUMENT_NOT_FOUND'
    $revoked = Search $readerKey.Headers 'PermissionComment' @{ field = 'Comment'; documentId = $document.id }
    if ($revoked.hits.Count -ne 0 -or $revoked.hasMore -or $revoked.incomplete) { throw 'Revocation did not suppress the warmed search index.' }
    Expect @{ Uri = "$url/search/resolve"; Method = 'Post'; Headers = $readerKey.Headers; ContentType = 'application/json';
        Body = ($anchor | ConvertTo-Json -Depth 6) } 404 'DOCUMENT_NOT_FOUND'
    Expect @{ Uri = "$url/versions/1/artifact"; Headers = $readerKey.Headers } 404 'DOCUMENT_NOT_FOUND'

    $expires = [DateTimeOffset]::UtcNow.AddSeconds(3)
    Post "$url/shares" $ownerKey.Headers @{ subjectId = $reader; role = 'Reader'; expiresAt = $expires.ToString('O') } | Out-Null
    if ((Search $readerKey.Headers 'PermissionComment' @{ documentId = $document.id }).hits.Count -ne 1) { throw 'The timed grant was not visible.' }
    while ([DateTimeOffset]::UtcNow -le $expires) { Start-Sleep -Milliseconds 80 }
    if ((Search $readerKey.Headers 'PermissionComment' @{ documentId = $document.id }).hits.Count -ne 0) { throw 'The expired grant leaked an indexed hit.' }
    Test-ExcerptDenial $readerKey.Headers $one 404 'DOCUMENT_NOT_FOUND'
    Write-Output 'WORKS_SEARCH_EXCERPTS_SERVICE_OK'

    $restore = @{ baseRevision = 1; sourceRevision = 0; idempotencyKey = [guid]::NewGuid() }
    $page = @{ type = 'setPageSetup'; page = @{ width = 600; height = 790; left = 50; top = 50; right = 50; bottom = 50 } }
    $edit = @{ baseRevision = 1; idempotencyKey = [guid]::NewGuid(); edits = @($page) }
    $client = [Net.Http.HttpClient]::new()
    $restoreContent = [Net.Http.StringContent]::new(($restore | ConvertTo-Json -Depth 8), [Text.Encoding]::UTF8, 'application/json')
    $editContent = [Net.Http.StringContent]::new(($edit | ConvertTo-Json -Depth 8), [Text.Encoding]::UTF8, 'application/json')
    try {
        $client.Timeout = [TimeSpan]::FromSeconds(25)
        $client.DefaultRequestHeaders.Authorization = [Net.Http.Headers.AuthenticationHeaderValue]::Parse($ownerKey.Headers.Authorization)
        $restoring = $client.PostAsync("$url/versions/restore", $restoreContent)
        $editing = $client.PostAsync("$url/commands", $editContent)
        $restoredResponse = $restoring.GetAwaiter().GetResult()
        $editedResponse = $editing.GetAwaiter().GetResult()
        try {
            $restoreStatus = [int]$restoredResponse.StatusCode
            $editStatus = [int]$editedResponse.StatusCode
            if (((@($restoreStatus, $editStatus) | Sort-Object) -join ',') -ne '200,409') { throw 'Concurrent edit and restore did not produce one winner.' }
            $loser = if ($restoreStatus -eq 409) { $restoredResponse } else { $editedResponse }
            if (($loser.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json).code -ne 'REVISION_CONFLICT') {
                throw 'The losing operation did not receive a revision conflict.'
            }
        } finally { $restoredResponse.Dispose(); $editedResponse.Dispose() }
    } finally { $restoreContent.Dispose(); $editContent.Dispose(); $client.Dispose() }

    $archive = Invoke-RestMethod -Uri $url -Headers $ownerKey.Headers -TimeoutSec 20
    if ($archive.currentVersion.revision -ne 2) { throw 'The competing writes created an unexpected version.' }
    if ($restoreStatus -eq 409) { $restore.baseRevision = 2; $restore.idempotencyKey = [guid]::NewGuid() }
    $restored = Post "$url/versions/restore" $ownerKey.Headers $restore
    $replay = Post "$url/versions/restore" $ownerKey.Headers $restore
    if ($restored.restoredFrom -ne 0 -or $restored.sha256 -ne $document.currentVersion.sha256 -or $replay.revision -ne $restored.revision) {
        throw 'Original checksum or idempotent restore replay failed.'
    }
    $download = Join-Path $run 'restored.txt'
    Invoke-WebRequest -Uri "$url/versions/$($restored.revision)/artifact" -Headers $ownerKey.Headers -OutFile $download -TimeoutSec 20
    if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ne $document.currentVersion.sha256) { throw 'Restored download bytes differ from the original.' }
    $final = Search $ownerKey.Headers 'PrivacyBoundary' @{ documentId = $document.id }
    if (@($final.hits).Count -ne 1 -or $final.hits[0].revision -ne $restored.revision -or
        (Search $ownerKey.Headers 'PermissionComment' @{ field = 'Comment'; documentId = $document.id }).hits.Count -ne 0) {
        throw 'Search did not use the restored current revision.'
    }
    $after = Post "$url/commands" $ownerKey.Headers @{ baseRevision = $restored.revision; idempotencyKey = [guid]::NewGuid(); edits = @($page) }
    $lateReplay = Post "$url/versions/restore" $ownerKey.Headers $restore
    $current = Invoke-RestMethod -Uri $url -Headers $ownerKey.Headers -TimeoutSec 20
    if ($lateReplay.revision -ne $restored.revision -or $current.currentVersion.revision -ne $after.revision) {
        throw 'Replaying a completed restore displaced a newer concurrent edit.'
    }
    [pscustomobject]@{ Revision = $restored.revision; RestoreStatus = $restoreStatus; EditStatus = $editStatus; RevokedResults = 0;
        RestoredSha256 = $restored.sha256; Native = $IsWindows -and !($process.Modules.ModuleName -contains 'coreclr.dll') } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run 'result.json') -Encoding utf8
    Write-Output 'Permission-projected search honored revocation and a concurrent restore preserved the winning revision.'
} finally {
    if (!$process.HasExited) { Stop-Process -Id $process.Id; $process.WaitForExit(5000) | Out-Null }
}
