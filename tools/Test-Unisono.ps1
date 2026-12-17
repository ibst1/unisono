<#
.SYNOPSIS
  End-to-end tests for Unisono against the real Google Drive and/or Synology NAS of the signed-in user.

.DESCRIPTION
  Runs the published UnisonoCli.exe / Unisono.exe with UNISONO_DATA pointed at throwaway folders, so the real
  settings, pairs and sync state are never touched (sign-ins are shared: they live in %LOCALAPPDATA%\Unisono).
  Two local folders ("computer A" and "computer B") sync with one temporary remote folder, which is removed at the end
  (Drive: moved to the trash; NAS: deleted, i.e. into the shared folder's recycle bin if that is on).

  Suites:
    writeback  Google Docs exports edited locally go back into the document (also part of "drive")
    drive   sync both ways, conflicts, deletions, renames and moves, ignore rules, versions, dry run, selective sync,
            download-only
    nas     the same core on a NAS folder (needs -NasServer, -NasUser and a stored login for them)
    box     the same core on a Box folder (needs the Box app and a signed-in account; the folder goes to Box's trash after)
    folder  the same core with an ordinary folder as the other side (-OtherFolder, default a scratch folder), and
            sync groups (several folders kept in step through a hub, on two simulated computers); "groups" runs only those
    ondemand  files on demand: placeholders, download on open, keep / free up space, edits, deletes, renames, turning it off
              (registers a temporary sync root in Explorer; removed at the end)
    ui      starts the window on a scratch config and checks that every part of the page renders without errors
    autosave  starts the window with Office AutoSave on, edits documents in Word, Excel and PowerPoint (opened
              minimized) and checks that those in the synced folder are saved and synced, and others are not
    liveoffice  starts the window, keeps a Word document and an Excel workbook open in the synced folder and changes
              them on the other side: unchanged here, the open document is opened again with the new version; changed
              on both, the other side's change is made in the open document and the merged file reaches the other side

.EXAMPLE
  powershell -ExecutionPolicy Bypass -File tools\Test-Unisono.ps1
  powershell -ExecutionPolicy Bypass -File tools\Test-Unisono.ps1 -Suite drive,nas,ui -NasServer myid -NasUser me -NasFolder "/home/tests"
#>
param(
    [string[]]$Suite = @("drive", "ui"),
    [string]$Bin = "$env:USERPROFILE\Program\Unisono",
    [string]$NasServer,
    [string]$NasUser,
    [string]$NasFolder,
    [string]$OtherFolder,
    [switch]$KeepFiles,
    # Runs UnisonoCli.dll from -Bin through dotnet: for a build that is not published (where policy blocks exes elsewhere).
    [switch]$ViaDotnet
)

$ErrorActionPreference = 'Continue'
# 'powershell -File' passes '-Suite drive,ui' as one string.
$Suite = @($Suite | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim().ToLowerInvariant() } | Where-Object { $_ })
$cli = Join-Path $Bin "UnisonoCli.exe"
if ($ViaDotnet) {
    $dotnetExe = if (Test-Path "$env:LOCALAPPDATA\dotnet\dotnet.exe") { "$env:LOCALAPPDATA\dotnet\dotnet.exe" } else { "dotnet" }
    $cliDll = Join-Path $Bin "UnisonoCli.dll"
    $cli = { & $dotnetExe $cliDll @args }.GetNewClosure()
}
$app = Join-Path $Bin "Unisono.exe"
$stamp = Get-Date -Format "yyyyMMdd-HHmmss"
$work = Join-Path $env:TEMP "unisono-tests\$stamp"
New-Item -ItemType Directory -Force $work | Out-Null
$script:pass = 0; $script:fail = 0; $script:failures = @()

function Section($t) { Write-Host "`n=== $t" -ForegroundColor Cyan }
function Check([string]$name, [scriptblock]$test) {
    $ok = $false
    try { $ok = [bool](& $test) } catch { $ok = $false }
    if ($ok) { $script:pass++; Write-Host "  PASS  $name" -ForegroundColor Green }
    else { $script:fail++; $script:failures += $name; Write-Host "  FAIL  $name" -ForegroundColor Red }
}
# (Not named "Dir": that is a built-in alias, and aliases win over functions.)
function New-TestDir([string]$path) { New-Item -ItemType Directory -Force $path | Out-Null; $path }
# Every CLI or app run goes through this: never against the real settings folder.
function Use-Data([string]$dir) {
    if (-not $dir -or -not (Test-Path -LiteralPath $dir) -or -not ([IO.Path]::GetFullPath($dir).StartsWith([IO.Path]::GetFullPath($work), [StringComparison]::OrdinalIgnoreCase))) {
        throw "refusing to run: data folder '$dir' is not a test folder under $work"
    }
    $env:UNISONO_DATA = $dir
}
function Wipe([string]$path) {
    # WebView2's helper processes let go of their profile a moment after the window closes.
    for ($i = 0; $i -lt 20 -and (Test-Path -LiteralPath $path); $i++) {
        try { [IO.Directory]::Delete($path, $true) } catch { Start-Sleep -Milliseconds 500 }
    }
    if (Test-Path -LiteralPath $path) { Write-Host "  (could not remove $path; delete it later)" -ForegroundColor DarkGray }
}

# One simulated computer: its own data dir (config, state, log, versions) and local folder.
function Computer([string]$name, [hashtable]$pair) {
    $c = @{ Name = $name; Data = (New-TestDir "$work\$name-data"); Local = (New-TestDir "$work\$name") }
    $p = @{ LocalPath = $c.Local; PollSeconds = 30 } + $pair
    @{ Pairs = @($p); Options = @{ KeepVersions = 5; KeepVersionsDays = 30; PauseOnMetered = $false } } |
        ConvertTo-Json -Depth 6 | Set-Content "$($c.Data)\config.json" -Encoding UTF8
    $c
}
# One sync cycle; returns the log lines it produced.
function Sync($c, [switch]$DryRun) {
    Use-Data $c.Data
    $cmd = @("sync"); if ($DryRun) { $cmd += "--dry-run" }
    $out = & $cli @cmd 2>&1 | ForEach-Object { "$_" }
    $out | Where-Object { $_ -match ' (warn|error) ' } | ForEach-Object { Write-Host "        $($c.Name): $_" -ForegroundColor DarkYellow }
    $out
}
# A second look on the other computer: Drive's change feed can take more than a few seconds to report a change.
function Both($a, $b) { Sync $a | Out-Null; Start-Sleep 3; $first = Sync $b; Start-Sleep 5; @($first) + @(Sync $b) }
# Syncs the given computers every 5 s until $done holds or $seconds have passed, and returns what those syncs logged.
# Drive's change feed can lag a minute or more, and Google answers now and then with a passing 500: a check judges the
# outcome once things had time to settle, so a red result means it never happened, not that it was late. A check that
# something happens "at once" passes a short time instead.
function Settle([scriptblock]$done, [object[]]$sync, [int]$seconds = 300) {
    $out = @(); $t = [Diagnostics.Stopwatch]::StartNew()
    while (-not $(try { & $done } catch { $false }) -and $t.Elapsed.TotalSeconds -lt $seconds) {
        Start-Sleep 5
        foreach ($c in $sync) { $out += Sync $c }
    }
    $out
}
function Has($c, $rel) { Test-Path -LiteralPath (Join-Path $c.Local $rel) }
function Text($c, $rel) { (Get-Content -LiteralPath (Join-Path $c.Local $rel) -Raw).Trim() }
function Put($c, $rel, $text) { $f = Join-Path $c.Local $rel; New-Item -ItemType Directory -Force (Split-Path $f) | Out-Null; Set-Content -LiteralPath $f $text }

# ------------------------------------------------------------------ core
function Test-Core([hashtable]$pair, [string]$label) {
    $a = Computer "$label-A" $pair
    $b = Computer "$label-B" $pair

    Section "${label}: basic sync"
    Put $a "hello.txt" "hello"
    Put $a "sub\note.txt" "in a folder"
    $null = Both $a $b
    $null = Settle { (Text $b "hello.txt") -eq "hello" -and (Text $b "sub\note.txt") -eq "in a folder" } @($b)
    Check "$label new file reaches the other computer" { (Text $b "hello.txt") -eq "hello" }
    Check "$label new folder with file reaches the other computer" { (Text $b "sub\note.txt") -eq "in a folder" }

    Put $b "hello.txt" "hello from B"
    $null = Both $b $a
    $null = Settle { (Text $a "hello.txt") -eq "hello from B" } @($a)
    Check "$label change travels back" { (Text $a "hello.txt") -eq "hello from B" }
    Check "$label the replaced file was kept as a version" { @(Get-ChildItem "$($a.Data)\versions" -Recurse -File -ErrorAction SilentlyContinue).Count -ge 1 }

    Section "${label}: a file changed on both sides (the newer version is used)"
    # B saves last, so B's version is the one both computers end up with; A's goes among the previous versions.
    Put $a "hello.txt" "edit on A"; Start-Sleep 2; Put $b "hello.txt" "edit on B"
    Start-Sleep 3 # past the moment a file counts as still being saved
    $outNewer = @(Sync $a); Start-Sleep 3; $outNewer += Sync $b; Start-Sleep 3; $outNewer += Sync $a
    # Drive's change feed can take longer than the pauses above: give it a few more rounds before judging.
    $outNewer += Settle { (Text $a "hello.txt") -eq "edit on B" -and (Text $b "hello.txt") -eq "edit on B" } @($b, $a)
    $keptVersion = { param($c, $text) @(Get-ChildItem -LiteralPath ("\\?\" + "$($c.Data)\versions") -Recurse -File -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq "hello.txt" -and (Get-Content -LiteralPath $_.FullName -Raw).Trim() -eq $text }).Count -ge 1 }
    Check "$label the version saved last is used on both computers" { (Text $a "hello.txt") -eq "edit on B" -and (Text $b "hello.txt") -eq "edit on B" }
    Check "$label ... without a conflict copy" { @(Get-ChildItem $a.Local, $b.Local -Filter "hello (conflict*" -File).Count -eq 0 }
    Check "$label ... the older version is kept among the previous versions" { (& $keptVersion $a "edit on A") -or (& $keptVersion $b "edit on A") }
    Check "$label ... and it is logged" { ($outNewer -join "`n") -match "newer version used \(changed on both sides\)" }

    Section "${label}: a file changed on both sides, with 'keep both versions' on"
    foreach ($c in $a, $b) {
        $cfg = Get-Content "$($c.Data)\config.json" -Raw | ConvertFrom-Json
        $cfg.Options | Add-Member ConflictCopies $true -Force
        $cfg | ConvertTo-Json -Depth 6 | Set-Content "$($c.Data)\config.json" -Encoding UTF8
    }
    Put $a "hello.txt" "second edit on A"; Put $b "hello.txt" "second edit on B"
    Start-Sleep 3
    $null = Sync $a; Start-Sleep 3; $null = Sync $b; Start-Sleep 3; $null = Sync $a
    $null = Settle { @(Get-ChildItem $a.Local -Filter "hello (conflict*" -File).Count -ge 1 } @($b, $a)
    Check "$label both edits survive as a conflict copy" { @(Get-ChildItem $a.Local -Filter "hello (conflict*" -File).Count -ge 1 }

    Section "${label}: a file programs write, changed on both sides ('keep both versions' still on)"
    # A status file each computer keeps writing has no two edits to choose between: the one saved last is used.
    Put $a "status\state.json" '{"by":"nobody"}'
    $null = Both $a $b
    $null = Settle { (Has $b "status\state.json") } @($b)
    Put $a "status\state.json" '{"by":"A"}'; Start-Sleep 2; Put $b "status\state.json" '{"by":"B"}'
    Start-Sleep 3
    $outState = @(Sync $a); Start-Sleep 3; $outState += Sync $b; Start-Sleep 3; $outState += Sync $a
    $outState += Settle { (Text $a "status\state.json") -eq '{"by":"B"}' -and (Text $b "status\state.json") -eq '{"by":"B"}' } @($b, $a)
    Check "$label the status file saved last is used on both computers" { (Text $a "status\state.json") -eq '{"by":"B"}' -and (Text $b "status\state.json") -eq '{"by":"B"}' }
    Check "$label ... without a conflict copy, although both versions are kept of other files" { @(Get-ChildItem "$($a.Local)\status", "$($b.Local)\status" -Filter "state (conflict*" -File).Count -eq 0 }
    Check "$label ... and it is logged" { ($outState -join "`n") -match "newer version used \(changed on both sides\): status/state.json" }

    Section "${label}: notes changed on both sides are merged"
    $lines = 1..6 | ForEach-Object { "line $_" }
    Put $a "note.md" ($lines -join "`n")
    $null = Both $a $b
    # Both must know the note first: an edit on B before it arrived would be a new file there, not an edit.
    $null = Settle { ((Text $b "note.md") -replace "`r", "") -eq ($lines -join "`n") } @($b)
    Put $a "note.md" ((@("line 1 from A") + $lines[1..5]) -join "`n")
    Put $b "note.md" (($lines[0..4] + @("line 6 from B")) -join "`n")
    $merged = (@("line 1 from A") + $lines[1..4] + @("line 6 from B")) -join "`n"
    function NoteIs($c, $want) { (Has $c "note.md") -and ((Text $c "note.md") -replace "`r", "") -eq $want }
    Start-Sleep 3 # past the moment a file counts as still being saved
    # Drive keeps earlier versions itself: without the locally kept base, the merge must find it there.
    if ($pair.Kind -eq "Drive" -and (Test-Path -LiteralPath "$($b.Data)\base")) { [IO.Directory]::Delete("\\?\" + "$($b.Data)\base", $true) }
    $null = Sync $a; Start-Sleep 3; $outB = Sync $b; Start-Sleep 3; $null = Sync $a
    $outB += Settle { (NoteIs $a $merged) -and (NoteIs $b $merged) } @($b, $a)
    Check "$label edits in different places end up in one file on both computers" { (NoteIs $a $merged) -and (NoteIs $b $merged) }
    Check "$label ... without a conflict copy" { @(Get-ChildItem $a.Local, $b.Local -Filter "note (conflict*" -File).Count -eq 0 }
    Check "$label ... and the merge is logged" { ($outB -join "`n") -match "merged \(changed on both sides" }
    Check "$label ... both earlier versions are kept" { @(Get-ChildItem -LiteralPath ("\\?\" + "$($b.Data)\versions") -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.Directory.Name -eq "note.md" }).Count -ge 2 } # the long-path prefix: deeper than 260 characters
    Put $a "note.md" ($merged -replace "line 3", "line 3 from A")
    Put $b "note.md" ($merged -replace "line 3", "line 3 from B")
    Start-Sleep 3
    $null = Sync $a; Start-Sleep 3; $null = Sync $b; Start-Sleep 3; $null = Sync $a
    $null = Settle { @(Get-ChildItem $a.Local, $b.Local -Filter "note (conflict*" -File).Count -ge 1 } @($b, $a)
    # ('keep both versions' is still on from the section above)
    Check "$label edits of the same line are kept as a conflict copy" { @(Get-ChildItem $a.Local, $b.Local -Filter "note (conflict*" -File).Count -ge 1 }

    Section "${label}: renames and moves"
    Rename-Item (Join-Path $a.Local "sub\note.txt") "renamed.txt"
    $outA = Sync $a; Start-Sleep 3; $outB = Sync $b
    $outB += Settle { (Has $b "sub\renamed.txt") -and -not (Has $b "sub\note.txt") } @($b)
    Check "$label file rename is a remote move" { ($outA -join "`n") -match "moved remotely" }
    Check "$label ... and a local move on the other computer" { (($outB -join "`n") -match "moved locally") -and (Has $b "sub\renamed.txt") -and -not (Has $b "sub\note.txt") }
    Rename-Item (Join-Path $a.Local "sub") "folder2"
    $outA = Sync $a; Start-Sleep 3; $outB = Sync $b
    $outB += Settle { (Has $b "folder2\renamed.txt") -and -not (Has $b "sub") } @($b)
    Check "$label folder rename is one remote move" { ($outA -join "`n") -match "moved folder remotely" }
    Check "$label ... and a local folder move on the other computer" { (Has $b "folder2\renamed.txt") -and -not (Has $b "sub") -and -not (($outB -join "`n") -match "downloaded.*renamed\.txt") } # a late download from an earlier step is fine

    Section "${label}: deletion"
    [IO.File]::Delete((Join-Path $a.Local "folder2\renamed.txt"))
    $null = Both $a $b
    $null = Settle { -not (Has $b "folder2\renamed.txt") } @($b)
    Check "$label deletion reaches the other computer" { -not (Has $b "folder2\renamed.txt") }

    Section "${label}: ignore rules"
    Put $a ".unisonoignore" "*.log`ncache/"
    Put $a "debug.log" "ignored"; Put $a "cache\tmp.bin" "ignored"; Put $a "kept.txt" "kept"
    $null = Both $a $b
    $null = Settle { (Has $b "kept.txt") -and (Has $b ".unisonoignore") } @($b)
    Check "$label ignored files stay local" { -not (Has $b "debug.log") -and -not (Has $b "cache") }
    Check "$label other files and the ignore file itself sync" { (Has $b "kept.txt") -and (Has $b ".unisonoignore") }

    Section "${label}: dry run"
    Put $a "dry.txt" "only planned"
    $dry = Sync $a -DryRun; Start-Sleep 3; $null = Sync $b
    Check "$label dry run plans the upload" { ($dry -join "`n") -match "would upload: dry.txt" }
    Check "$label dry run changes nothing" { -not (Has $b "dry.txt") }
    $null = Both $a $b
    $null = Settle { Has $b "dry.txt" } @($b)
    Check "$label a real run afterwards does it" { Has $b "dry.txt" }

    Section "${label}: one-way (download only)"
    $d = Computer "$label-D" ($pair + @{ Direction = "DownloadOnly" })
    $null = Sync $d
    Put $d "local-only.txt" "stays here"
    Put $d "kept.txt" "edited on D"
    $null = Sync $d; Start-Sleep 3; $null = Sync $a
    Check "$label download-only uploads nothing" { -not (Has $a "local-only.txt") -and (Text $a "kept.txt") -eq "kept" }

    Section "${label}: selective sync"
    Put $a "skip\secret.txt" "not for E"; Put $a "take\ok.txt" "for E"
    $null = Sync $a; Start-Sleep 3
    $e = Computer "$label-E" ($pair + @{ ExcludeFolders = @("skip") })
    $null = Sync $e
    Check "$label excluded folder is not synced" { (Has $e "take\ok.txt") -and -not (Has $e "skip") }
    Put $e "skip\local.txt" "local only"
    $null = Sync $e; Start-Sleep 3; $null = Sync $a
    Check "$label ... nor uploaded from there" { -not (Has $a "skip\local.txt") }

    Section "${label}: idle"
    $idle = Sync $a
    Check "$label an idle cycle changes nothing" { -not (($idle -join "`n") -match "(uploaded|downloaded|moved|deleted|recycled)") }
}

# ------------------------------------------------------------ Google Docs write-back
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
function New-Docx([string]$path, [string]$text) {
    if (Test-Path -LiteralPath $path) { Set-ItemProperty -LiteralPath $path -Name IsReadOnly -Value $false; [IO.File]::Delete($path) }
    $zip = [IO.Compression.ZipFile]::Open($path, "Create")
    $parts = [ordered]@{
        "[Content_Types].xml" = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/word/document.xml" ContentType="application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml"/></Types>'
        "_rels/.rels" = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="word/document.xml"/></Relationships>'
        "word/document.xml" = "<?xml version=`"1.0`" encoding=`"UTF-8`" standalone=`"yes`"?><w:document xmlns:w=`"http://schemas.openxmlformats.org/wordprocessingml/2006/main`"><w:body><w:p><w:r><w:t>$text</w:t></w:r></w:p></w:body></w:document>"
    }
    foreach ($k in $parts.Keys) { $e = $zip.CreateEntry($k); $w = New-Object IO.StreamWriter($e.Open()); $w.Write($parts[$k]); $w.Dispose() }
    $zip.Dispose()
}
function Docx-Text([string]$path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try { $r = New-Object IO.StreamReader(($zip.Entries | Where-Object FullName -eq "word/document.xml").Open()); $r.ReadToEnd() } finally { $zip.Dispose() }
}
function Docx-Decimals([string]$path) {
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try { ($zip.Entries | Where-Object { $_.FullName -like "word/*.xml" } | ForEach-Object { [regex]::Matches((New-Object IO.StreamReader($_.Open())).ReadToEnd(), 'w:\w+="-?\d+\.\d+"').Count } | Measure-Object -Sum).Sum }
    finally { $zip.Dispose() }
}
function Test-WriteBack([string]$remote) {
    Section "drive: Google Docs exports and local edits"
    Use-Data (Join-Path $work "init-data"); & $cli drive-newdoc $remote "WB doc" | Out-Null
    $w1 = Computer "wb-1" @{ Kind = "Drive"; RemotePath = $remote }
    $null = Sync $w1
    $doc = Join-Path $w1.Local "WB doc.docx"
    Check "drive a Google document is exported as a writable docx" { (Test-Path -LiteralPath $doc) -and -not (Get-Item -LiteralPath $doc).IsReadOnly }
    Check "drive ... repaired for Word (no fractional sizes, which make Word drop styles)" { (Docx-Decimals $doc) -eq 0 }
    New-Docx $doc "written back from wb-1"; (Get-Item -LiteralPath $doc).LastWriteTime = (Get-Date).AddMinutes(-1)
    $out = (Sync $w1) -join "`n"
    $w2 = Computer "wb-2" @{ Kind = "Drive"; RemotePath = $remote }
    Start-Sleep 5; $null = Sync $w1; $null = Sync $w2
    if ($out -match "wrote back into the Google document") {
        Write-Host "        (the Docs API is enabled: the edit went back into the document)" -ForegroundColor DarkGray
        $null = Settle { (Docx-Text (Join-Path $w2.Local "WB doc.docx")) -match "written back from wb-1" } @($w2)
        Check "drive ... another computer's export has the new text" { (Docx-Text (Join-Path $w2.Local "WB doc.docx")) -match "written back from wb-1" }
        $idle = Sync $w1
        Check "drive ... without exporting it again over the edited file" { -not (($idle -join "`n") -match "exported|wrote back") }
        # A change made elsewhere must arrive within a cycle, not when Drive's change feed gets round to it (minutes).
        New-Docx (Join-Path $w2.Local "WB doc.docx") "changed on wb-2"; (Get-Item -LiteralPath (Join-Path $w2.Local "WB doc.docx")).LastWriteTime = (Get-Date).AddMinutes(-1)
        $null = Sync $w2; Start-Sleep 3; $null = Sync $w1
        $null = Settle { (Docx-Text $doc) -match "changed on wb-2" } @($w1) 30 # "at once": a passing Google error may cost a cycle, not minutes
        Check "drive a document changed elsewhere is exported again at once" { (Docx-Text $doc) -match "changed on wb-2" }
        # An edit in Google Docs itself: Drive's modified time trails it by a minute or two, the Docs revision does not.
        Use-Data (Join-Path $work "init-data"); & $cli drive-docedit $remote "WB doc" "typed in Google Docs" | Out-Null
        Start-Sleep 2; $null = Sync $w1
        $null = Settle { (Docx-Text $doc) -match "typed in Google Docs" } @($w1) 30
        Check "drive an edit in Google Docs reaches the export in the next cycle" { (Docx-Text $doc) -match "typed in Google Docs" }
    }
    else {
        Write-Host "        (the Docs API is not enabled: tabs cannot be checked, so edits are kept as their own file)" -ForegroundColor DarkGray
        Check "drive an edit that cannot safely go back is kept as its own file" { $out -match "not written back into the Google document" -and @(Get-ChildItem -LiteralPath $w1.Local -Filter "WB doc (edited*.docx").Count -eq 1 }
        $null = Settle { @(Get-ChildItem -LiteralPath $w2.Local -Filter "WB doc (edited*.docx").Count -eq 1 } @($w2)
        Check "drive ... which reaches the other computer as an ordinary file" { $f = @(Get-ChildItem -LiteralPath $w2.Local -Filter "WB doc (edited*.docx"); $f.Count -eq 1 -and (Docx-Text $f[0].FullName) -match "written back from wb-1" }
        Check "drive ... and the Google document is unchanged" { -not ((Docx-Text (Join-Path $w2.Local "WB doc.docx")) -match "written back from wb-1") -and -not ((Docx-Text $doc) -match "written back from wb-1") }
    }
}
# Edits the document part of a docx in place with a script block (string in, string out).
function Edit-Docx([string]$path, [scriptblock]$edit) {
    $zip = [IO.Compression.ZipFile]::Open($path, "Update")
    try {
        $e = $zip.GetEntry("word/document.xml"); $r = New-Object IO.StreamReader($e.Open()); $xml = $r.ReadToEnd(); $r.Dispose()
        $new = & $edit $xml; $e.Delete()
        $w = New-Object IO.StreamWriter($zip.CreateEntry("word/document.xml").Open(), (New-Object Text.UTF8Encoding $false)); $w.Write($new); $w.Dispose()
    } finally { $zip.Dispose() }
}
function Test-TabWriteBack([string]$remote) {
    Section "drive: Word edits of a document with tabs go back tab by tab"
    Use-Data (Join-Path $work "init-data"); & $cli drive-newtabdoc $remote "Tabs doc" | Out-Null
    $t1 = Computer "tabs-1" @{ Kind = "Drive"; RemotePath = $remote }
    $null = Sync $t1
    $doc = Join-Path $t1.Local "Tabs doc.docx"
    Check "drive the tabbed document is exported" { Test-Path -LiteralPath $doc }
    Edit-Docx $doc {
        param($xml)
        $xml = $xml.Replace("Text in the second tab", "Text in the second tab, edited in Word")
        # A new paragraph after the first tab's text: a copy of that paragraph with other words.
        $i = $xml.IndexOf("Text in the first tab"); $s = $xml.LastIndexOf("<w:p ", $i); $e = $xml.IndexOf("</w:p>", $i) + 6
        $para = $xml.Substring($s, $e - $s)
        $xml = $xml.Insert($e, $para.Replace("Text in the first tab", "A new paragraph from Word"))
        # The heading one level down: Heading 1 in Word is Heading 1 in Google, so Heading 2 is Heading 2.
        $h = $xml.IndexOf("Heading one"); $hs = $xml.LastIndexOf("<w:p ", $h)
        $xml.Substring(0, $hs) + $xml.Substring($hs, $h - $hs).Replace('w:val="Heading1"', 'w:val="Heading2"') + $xml.Substring($h)
    }
    (Get-Item -LiteralPath $doc).LastWriteTime = (Get-Date).AddMinutes(-1)
    $out = (Sync $t1) -join "`n"
    Check "drive the edit is written back tab by tab" { $out -match "wrote back into the Google document, tab by tab" }
    Use-Data (Join-Path $work "init-data"); $text = (& $cli drive-doctext $remote "Tabs doc") -join "`n"
    Check "drive ... both tabs are still there" { @([regex]::Matches($text, "\[tab\]")).Count -eq 2 -and $text -match "\[tab\] First" -and $text -match "\[tab\] Second" }
    Check "drive ... the second tab has the edited text" { $text -match "Text in the second tab, edited in Word" }
    Check "drive ... the first tab has the new paragraph after its text" { $text -match "NORMAL_TEXT: Text in the first tab\s+NORMAL_TEXT: A new paragraph from Word" }
    Check "drive ... and the heading is one level down" { $text -match "HEADING_2: Heading one" }
    $idle = Sync $t1
    Check "drive ... and nothing is exported again over the edited file" { -not (($idle -join "`n") -match "exported|wrote back") }
}

# ------------------------------------------------------------ files on demand
function Attr($c, $rel) { [int][IO.File]::GetAttributes((Join-Path $c.Local $rel)) }
function IsOnline($c, $rel) { $a = Attr $c $rel; ($a -band 0x400) -ne 0 -and ($a -band (0x400000 -bor 0x40000 -bor 0x1000)) -ne 0 }
# Windows' own view of a placeholder: 1 = in sync (no pending arrows in Explorer), 0 = not, negative = not a placeholder.
function InSync([string]$path) {
    if (-not ("CfProbe.Api" -as [type])) {
        Add-Type -Namespace CfProbe -Name Api -MemberDefinition @"
[DllImport("cldapi.dll", CharSet = CharSet.Unicode)] static extern int CfOpenFileWithOplock(string p, int f, out IntPtr h);
[DllImport("cldapi.dll")] static extern IntPtr CfGetWin32HandleFromProtectedHandle(IntPtr h);
[DllImport("cldapi.dll")] static extern void CfCloseHandle(IntPtr h);
[DllImport("cldapi.dll")] static extern int CfGetPlaceholderInfo(IntPtr h, int c, byte[] b, int l, out int r);
public static int InSync(string p) {
  IntPtr ph; if (CfOpenFileWithOplock(p, 0, out ph) < 0) return -1;
  try { var b = new byte[4096]; int r; if (CfGetPlaceholderInfo(CfGetWin32HandleFromProtectedHandle(ph), 0, b, 4096, out r) != 0) return -2; return BitConverter.ToInt32(b, 4); }
  finally { CfCloseHandle(ph); }
}
"@
    }
    [CfProbe.Api]::InSync($path)
}
function Test-OnDemand([hashtable]$pair) {
    $a = Computer "od-A" $pair
    $b = Computer "od-B" ($pair + @{ OnDemand = $true })
    try {
        Section "ondemand: placeholders"
        Put $a "hello.txt" "hello"; Put $a "sub\note.txt" "a note"; Put $a "big\data.bin" ("x" * 100000)
        $null = Sync $a; Start-Sleep 2; $outB = Sync $b
        Check "ondemand remote files appear locally" { (Has $b "hello.txt") -and (Has $b "sub\note.txt") -and (Has $b "big\data.bin") }
        Check "ondemand ... as online-only placeholders, nothing downloaded" { (IsOnline $b "hello.txt") -and (IsOnline $b "big\data.bin") -and -not (($outB -join "`n") -match "downloaded") }
        Check "ondemand ... with the right size" { (Get-Item -LiteralPath (Join-Path $b.Local "big\data.bin")).Length -eq (Get-Item -LiteralPath (Join-Path $a.Local "big\data.bin")).Length }

        Section "ondemand: open an online-only file"
        Use-Data $b.Data
        $run = Start-Process $cli -ArgumentList "run" -PassThru -WindowStyle Hidden
        Start-Sleep 6
        $text = try { (Get-Content -LiteralPath (Join-Path $b.Local "hello.txt") -Raw).Trim() } catch { "ERR $_" }
        Stop-Process -Id $run.Id -Force -ErrorAction SilentlyContinue; Start-Sleep 2
        Check "ondemand opening downloads the content" { $text -eq "hello" }
        Check "ondemand ... and it stays on this computer" { -not (IsOnline $b "hello.txt") }

        Section "ondemand: always keep on this device"
        attrib +P (Join-Path $b.Local "sub") | Out-Null
        $out = Sync $b
        Check "ondemand a kept folder's files are downloaded" { -not (IsOnline $b "sub\note.txt") -and (Text $b "sub\note.txt") -eq "a note" }
        Put $a "sub\later.txt" "added later"; $null = Sync $a; Start-Sleep 2; $null = Sync $b
        Check "ondemand ... new files in it too" { (Has $b "sub\later.txt") -and -not (IsOnline $b "sub\later.txt") }
        Check "ondemand folders are in sync after the cycle (no pending arrows)" { (InSync (Join-Path $b.Local "sub")) -eq 1 -and (InSync $b.Local) -eq 1 }

        Section "ondemand: free up space"
        attrib -P +U (Join-Path $b.Local "sub\note.txt") | Out-Null
        $out = Sync $b
        Check "ondemand freeing up space makes it online-only again" { (IsOnline $b "sub\note.txt") -and (($out -join "`n") -match "freed up space") }

        Section "ondemand: edits, remote changes, deletes, renames"
        Put $b "hello.txt" "edited on B"
        $null = Sync $b; Start-Sleep 2; $null = Sync $a
        Check "ondemand a local edit is uploaded" { (Text $a "hello.txt") -eq "edited on B" }
        Put $a "big\data.bin" ("y" * 200000); $null = Sync $a; Start-Sleep 2; $outB = Sync $b
        Check "ondemand a remote change updates the placeholder only" { (IsOnline $b "big\data.bin") -and (Get-Item -LiteralPath (Join-Path $b.Local "big\data.bin")).Length -eq (Get-Item -LiteralPath (Join-Path $a.Local "big\data.bin")).Length -and -not (($outB -join "`n") -match "downloaded") }
        [IO.File]::Delete((Join-Path $b.Local "big\data.bin"))
        $null = Sync $b; Start-Sleep 2; $null = Sync $a
        Check "ondemand deleting an online-only file deletes it remotely" { -not (Has $a "big\data.bin") }
        Rename-Item (Join-Path $b.Local "sub\note.txt") "renamed.txt"
        $outB = Sync $b; Start-Sleep 2; $null = Sync $a
        Check "ondemand renaming an online-only file is a remote move" { (($outB -join "`n") -match "moved remotely") -and (Has $a "sub\renamed.txt") -and -not (Has $a "sub\note.txt") }
        Check "ondemand ... without downloading it" { IsOnline $b "sub\renamed.txt" }
        Put $b "fromB.txt" "new on B"; Put $b "readonly.txt" "read-only"
        (Get-Item -LiteralPath (Join-Path $b.Local "fromB.txt")).LastWriteTime = (Get-Date).AddMinutes(-1); (Get-Item -LiteralPath (Join-Path $b.Local "readonly.txt")).LastWriteTime = (Get-Date).AddMinutes(-1); Set-ItemProperty -LiteralPath (Join-Path $b.Local "readonly.txt") -Name IsReadOnly -Value $true
        $null = Sync $b; Start-Sleep 2; $null = Sync $a
        Check "ondemand a new local file is uploaded" { (Text $a "fromB.txt") -eq "new on B" }
        $idle = Sync $b
        Check "ondemand an idle cycle changes nothing" { -not (($idle -join "`n") -match "(uploaded|downloaded|moved|deleted|recycled|online-only)") }
        Check "ondemand every file and folder is in sync (Explorer shows no pending arrows)" { @(Get-ChildItem -LiteralPath $b.Local -Recurse -Force | Where-Object { (InSync $_.FullName) -ne 1 }).Count -eq 0 }

        Section "ondemand: turning it off"
        Use-Data $b.Data; & $cli ondemand-off 2>&1 | Out-Null
        $null = Sync $b
        Check "ondemand after turning it off every file is a real local file" { (Text $b "sub\renamed.txt") -eq "a note" -and -not (IsOnline $b "sub\renamed.txt") -and (Text $b "hello.txt") -eq "edited on B" }
        Check "ondemand ... and nothing was deleted remotely" { (Has $a "sub\renamed.txt") -and (Has $a "sub\later.txt") -and (Has $a "fromB.txt") }
    }
    finally { Use-Data $b.Data; & $cli ondemand-off 2>&1 | Out-Null }
}

# ------------------------------------------------------------------ sync groups
# Two computers, each with two "vaults" (W, M) synced with a shared cloud folder, and the vaults' .obsidian settings in a
# group whose hub is W's. Each computer has its own home folder (USERPROFILE), so the group file's %USERPROFILE% paths
# mean the same folders on both, as on real computers.
# (The block sees the caller's variables, so this function's own names must not hide them.)
function As([string]$asHome, [scriptblock]$asBlock) {
    $asSaved = $env:USERPROFILE, $env:LOCALAPPDATA
    $env:USERPROFILE = $asHome; $env:LOCALAPPDATA = "$asHome\AppData\Local" # not a prefix of the home's folders
    try { & $asBlock } finally { $env:USERPROFILE, $env:LOCALAPPDATA = $asSaved }
}
function GroupComputer([string]$name, [string]$cloud) {
    $c = @{ Name = $name; Data = (New-TestDir "$work\$name-data"); Home = (New-TestDir "$work\$name-home") }
    $c.Local = $c.Home
    $pairs = @("W", "M") | ForEach-Object { New-TestDir "$($c.Home)\$_" | Out-Null; New-TestDir "$cloud\$_" | Out-Null
        @{ Kind = "Folder"; RemotePath = "$cloud\$_"; LocalPath = "$($c.Home)\$_"; PollSeconds = 30 } }
    @{ Pairs = $pairs; Options = @{ KeepVersions = 5; KeepVersionsDays = 30; PauseOnMetered = $false } } |
        ConvertTo-Json -Depth 6 | Set-Content "$($c.Data)\config.json" -Encoding UTF8
    $c
}
# Files written in the last 2 s are left for the next cycle (still being saved): give them that.
function GSync($c) { Start-Sleep -Milliseconds 2100; As $c.Home { Sync $c } }
function Groups($c, [string[]]$what) { As $c.Home { Use-Data $c.Data; (& $cli groups @what 2>&1 | ForEach-Object { "$_" }) -join "`n" } }
function GroupsOf($c) { @((Get-Content "$($c.Data)\config.json" -Raw | ConvertFrom-Json).Groups) | Where-Object { $_ } }

function Test-Groups {
    Section "groups: several folders kept in step through a hub"
    $cloud = New-TestDir "$work\grp-cloud"
    $a = GroupComputer "grp-A" $cloud
    Put $a "W\.obsidian\hotkeys.json" "hub"; Put $a "W\.obsidian\plugins\p\main.js" "plugin"; Put $a "W\note.md" "a note"
    Put $a "M\.obsidian\hotkeys.json" "M's own"; Put $a "M\.obsidian\only-m.json" "only in M"; Put $a "M\note.md" "M note"
    New-TestDir "$($a.Home)\F" | Out-Null # a vault never opened in Obsidian: no .obsidian yet
    $out = Groups $a @("create", "Settings", "$($a.Home)\W\.obsidian", "$($a.Home)\M\.obsidian", "$($a.Home)\F\.obsidian")
    Check "groups a group is created, with its file in the hub" { $out -match "2 folder" -and (Has $a "W\.obsidian\.unisono-group.json") }
    Check "groups ... which names the folders portably" { (Get-Content "$($a.Home)\W\.obsidian\.unisono-group.json" -Raw) -match '%USERPROFILE%\\\\M\\\\.obsidian' }
    $null = GSync $a; $null = GSync $a
    Check "groups a member's differing file takes the hub's version" { (Text $a "M\.obsidian\hotkeys.json") -eq "hub" }
    Check "groups ... and its own is kept among the previous versions" { @(Get-ChildItem "$($a.Data)\versions" -Recurse -File -ErrorAction SilentlyContinue | Where-Object { $_.DirectoryName -like "*hotkeys.json" -and (Get-Content -LiteralPath $_.FullName -Raw).Trim() -eq "M's own" }).Count -ge 1 }
    Check "groups a missing member folder is created and filled" { (Text $a "F\.obsidian\plugins\p\main.js") -eq "plugin" }
    Check "groups a file only one member has reaches the hub and the others" { (Text $a "W\.obsidian\only-m.json") -eq "only in M" -and (Text $a "F\.obsidian\only-m.json") -eq "only in M" }
    Check "groups every folder holds the same group file" { $h = Text $a "W\.obsidian\.unisono-group.json"; (Text $a "M\.obsidian\.unisono-group.json") -eq $h -and (Text $a "F\.obsidian\.unisono-group.json") -eq $h }
    Check "groups only the hub goes to the cloud with its vault (the others only with their group file)" {
        (Test-Path "$cloud\W\.obsidian\hotkeys.json") -and (Test-Path "$cloud\M\note.md") -and
        (@(Get-ChildItem "$cloud\M\.obsidian" -Recurse -File | ForEach-Object Name) -join ",") -eq ".unisono-group.json" }
    Put $a "F\.obsidian\hotkeys.json" "changed in F"; $null = GSync $a; $null = GSync $a
    Check "groups a change in one member reaches the others" { (Text $a "M\.obsidian\hotkeys.json") -eq "changed in F" -and (Text $a "W\.obsidian\hotkeys.json") -eq "changed in F" }

    Section "groups: another computer finds the group in the hub and joins it"
    $b = GroupComputer "grp-B" $cloud
    Put $b "M\.obsidian\hotkeys.json" "B's own"
    $null = GSync $b
    $out = Groups $b @()
    Check "groups the other computer offers to join" { $out -match "can join: Settings" -and $out -match "1 of 2 folder" }
    $null = Groups $b @("join", "$($b.Home)\W\.obsidian")
    Check "groups ... joins it" { @(GroupsOf $b).Count -eq 1 }
    $null = GSync $b; $null = GSync $b
    Check "groups ... and its members take the hub's version" { (Text $b "M\.obsidian\hotkeys.json") -eq "changed in F" }
    Check "groups ... folders it does not have are left out" { -not (Has $b "F") }
    Put $b "M\.obsidian\hotkeys.json" "changed on B"; $null = GSync $b; $null = GSync $b
    $null = GSync $a; $null = GSync $a
    Check "groups a change on the other computer reaches every member here" { (Text $a "M\.obsidian\hotkeys.json") -eq "changed on B" -and (Text $a "F\.obsidian\hotkeys.json") -eq "changed on B" }

    Section "groups: the hub moves to another folder"
    $null = Groups $a @("hub", "Settings", "$($a.Home)\M\.obsidian")
    Check "groups the new hub takes the old one's place among the folders" { $g = @(GroupsOf $a)[0]; $g.Hub -like "*\M\.obsidian" -and @($g.Members | Where-Object { $_ -like "*\W\.obsidian" }).Count -eq 1 }
    $null = GSync $a; $null = GSync $a
    $noCopies = { param($c) @(Get-ChildItem "$($c.Home)\*\.obsidian" -Recurse -File | Where-Object Name -match "conflict").Count -eq 0 }
    Check "groups the new hub goes to the cloud, over the older copy there, without conflict copies" { (Get-Content "$cloud\M\.obsidian\hotkeys.json" -Raw).Trim() -eq "changed on B" -and (& $noCopies $a) }
    Put $a "W\.obsidian\hotkeys.json" "after the move"; $null = GSync $a; $null = GSync $a
    Check "groups the old hub, now one of the folders, is still kept in step" { (Text $a "F\.obsidian\hotkeys.json") -eq "after the move" -and (Get-Content "$cloud\M\.obsidian\hotkeys.json" -Raw).Trim() -eq "after the move" }
    $null = GSync $b; $null = Groups $b @(); $null = GSync $b; $null = GSync $b
    Check "groups the other computer follows the move" { (@(GroupsOf $b)[0].Hub) -like "*\M\.obsidian" }
    Check "groups ... and gets the changes, without conflict copies" { (Text $b "M\.obsidian\hotkeys.json") -eq "after the move" -and (Text $b "W\.obsidian\hotkeys.json") -eq "after the move" -and (& $noCopies $b) }

    Section "groups: changes to the group follow it to the other computer"
    $null = Groups $a @("members", "Settings", "$($a.Home)\W\.obsidian")
    $null = GSync $a; $null = GSync $b
    $out = Groups $b @()
    Check "groups a member taken out on one computer is taken out on the other" { $g = @(GroupsOf $b); $g.Count -eq 1 -and @($g[0].Members).Count -eq 1 }
    Check "groups ... and the folder it left keeps its files" { (Text $a "F\.obsidian\hotkeys.json") -eq "after the move" }
    $null = Groups $a @("remove", "Settings", "--everywhere")
    $null = GSync $a; $null = GSync $b
    $out = Groups $b @()
    Check "groups a group removed everywhere is removed on the other computer" { @(GroupsOf $b).Count -eq 0 -and $out -notmatch "can join" }
    # The folders are part of their vaults' pairs again; where the cloud has an older copy from before, both are kept.
    $kept = { param($c) @(Get-ChildItem "$($c.Home)\M\.obsidian" -Filter "hotkeys*.json" | Where-Object { (Get-Content -LiteralPath $_.FullName -Raw).Trim() -eq "after the move" }).Count -ge 1 }
    Check "groups ... and nothing is lost" { (& $kept $a) -and (& $kept $b) }

    Section "groups: ignore patterns of the group (only some items of a folder are kept in step)"
    # A settings folder that also holds a sign-in and logs: the group keeps only its instruction file and skills in step.
    $cloud2 = New-TestDir "$work\grp-cloud2"
    $c = GroupComputer "grp-C" $cloud2
    New-TestDir "$($c.Home)\W\shared" | Out-Null
    Put $c "M\cfg\CLAUDE.md" "rules"; Put $c "M\cfg\skills\s\SKILL.md" "skill"; Put $c "M\cfg\secret.json" "C secret"; Put $c "M\cfg\logs\a.log" "log"
    $out = Groups $c @("create", "Shared", "$($c.Home)\W\shared", "$($c.Home)\M\cfg", "--ignore", "/*", "!/CLAUDE.md", "!/skills/")
    Check "groups a group is created with ignore patterns, which its file holds" { $out -match "1 folder" -and (Get-Content "$($c.Home)\W\shared\.unisono-group.json" -Raw) -match '"!/CLAUDE.md"' }
    $null = GSync $c; $null = GSync $c
    Check "groups what the patterns name reaches the hub" { (Text $c "W\shared\CLAUDE.md") -eq "rules" -and (Text $c "W\shared\skills\s\SKILL.md") -eq "skill" }
    Check "groups ... and nothing else does" { -not (Has $c "W\shared\secret.json") -and -not (Has $c "W\shared\logs") }
    Check "groups the hub's own pair still takes the group file to the cloud, and nothing that is ignored" {
        (Test-Path "$cloud2\W\shared\.unisono-group.json") -and (Test-Path "$cloud2\W\shared\CLAUDE.md") -and
        @(Get-ChildItem $cloud2 -Recurse -File | Where-Object { $_.Name -in "secret.json", "a.log" }).Count -eq 0 }
    $d = GroupComputer "grp-D" $cloud2
    $null = GSync $d # the hub arrives with its vault; the folder to join with gets its files after that, as one outside every pair has them
    Put $d "M\cfg\secret.json" "D secret"; Put $d "M\cfg\CLAUDE.md" "D's own"
    $null = Groups $d @("join", "$($d.Home)\W\shared")
    $null = GSync $d; $null = GSync $d; $null = GSync $c; $null = GSync $c
    Check "groups a computer that joins has the patterns before its first sync: its other files stay where they are" {
        (Text $d "M\cfg\CLAUDE.md") -eq "rules" -and (Text $d "M\cfg\secret.json") -eq "D secret" -and -not (Has $d "W\shared\secret.json") -and
        (Text $c "M\cfg\secret.json") -eq "C secret" -and @(Get-ChildItem $cloud2 -Recurse -File | Where-Object Name -eq "secret.json").Count -eq 0 }
    Check "groups ... and shows them" { (Groups $d @("ignore", "Shared")) -match "(?m)^/\*$" }
    $null = Groups $c @("ignore", "Shared", "/*", "!/CLAUDE.md")
    $null = GSync $c; $null = GSync $d; $null = Groups $d @()
    Check "groups patterns changed on one computer are changed on the other" { @(@(GroupsOf $d)[0].IgnorePatterns).Count -eq 2 }
    Put $d "M\cfg\skills\s\SKILL.md" "changed on D"; $null = GSync $d; $null = GSync $d
    Check "groups ... and what they now leave out is no longer kept in step" { (Text $d "W\shared\skills\s\SKILL.md") -eq "skill" }

    Section "groups: a pair whose folder was deleted"
    $go = New-TestDir "$work\gone-other"
    $g = Computer "folder-G" @{ Kind = "Folder"; RemotePath = $go }
    Put $g "keep.txt" "kept"; Start-Sleep 2; $null = Sync $g
    Remove-Item -LiteralPath $g.Local -Recurse -Force
    $out = (Sync $g) -join "`n"
    Check "groups a deleted local folder is reported and nothing is done" { $out -match "does not exist" -and (Test-Path -LiteralPath "$go\keep.txt") }
    $go2 = New-TestDir "$work\gone-other2"
    $g2 = Computer "folder-G2" @{ Kind = "Folder"; RemotePath = $go2 }
    Put $g2 "keep.txt" "kept"; Start-Sleep 2; $null = Sync $g2
    Remove-Item -LiteralPath $go2 -Recurse -Force
    $out = (Sync $g2) -join "`n"
    Check "groups a deleted other folder is reported and nothing is deleted here" { $out -match "does not exist any more" -and (Has $g2 "keep.txt") }
}

# ------------------------------------------------------------------ Office AutoSave
# The window app on a scratch config with AutoSave on, and Word, Excel and PowerPoint (minimized) with documents in the
# pair's folder and one outside it. Office's undo after such a save cannot be checked from here: try that by hand.
function DocText([string]$path) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($path)
    try { ($zip.Entries | ForEach-Object { $r = New-Object IO.StreamReader($_.Open()); try { $r.ReadToEnd() } finally { $r.Dispose() } }) -join "" }
    finally { $zip.Dispose() }
}
function Test-AutoSave {
    Section "autosave: open Office documents in synced folders are saved"
    $other = New-TestDir "$work\as-other"
    $c = Computer "as" @{ Kind = "Folder"; RemotePath = $other }
    $cfg = Get-Content "$($c.Data)\config.json" -Raw | ConvertFrom-Json
    $cfg.Options | Add-Member AutoSaveOffice $true -Force; $cfg.Options | Add-Member AutoSaveSeconds 5 -Force
    $cfg | ConvertTo-Json -Depth 6 | Set-Content "$($c.Data)\config.json" -Encoding UTF8
    $outside = New-TestDir "$work\as-outside"
    Use-Data $c.Data; $env:UNISONO_AUTOSAVE_ROUND = "1"
    $p = Start-Process $app -ArgumentList "--tray" -PassThru
    $env:UNISONO_AUTOSAVE_ROUND = ""
    $officeBefore = @(Get-Process WINWORD, EXCEL, POWERPNT -ErrorAction SilentlyContinue | ForEach-Object Id)
    $ours = { @(Get-CimInstance Win32_Process -Filter "Name='WINWORD.EXE' or Name='EXCEL.EXE' or Name='POWERPNT.EXE'" |
        Where-Object { $officeBefore -notcontains $_.ProcessId -and $_.CommandLine -match '/automation' }) }
    # Office is driven from a PowerShell of its own, which ends when done: PowerShell's own references keep Office
    # running until its process ends, and afterwards only Unisono could still be holding on to it.
    $results = "$work\as-results.json"
    $script = @'
param($synced, $outside, $results)
$r = @{}
$word = New-Object -ComObject Word.Application; $word.Visible = $true; $word.WindowState = 2
$d = $word.Documents.Add(); $d.SaveAs2("$synced\note.docx"); $null = $d.Content.InsertAfter("autosaved words")
$r.startUnsaved = -not $d.Saved
$o = $word.Documents.Add(); $o.SaveAs2("$outside\outside.docx"); $null = $o.Content.InsertAfter("not in a synced folder")
$xl = New-Object -ComObject Excel.Application; $xl.Visible = $true; $xl.WindowState = -4140
$wb = $xl.Workbooks.Add(); $wb.SaveAs("$synced\sheet.xlsx", 51); $wb.Worksheets.Item(1).Range("A1").Value2 = "autosaved cell"
$pp = New-Object -ComObject PowerPoint.Application
$pr = $pp.Presentations.Add(-1); $pp.WindowState = 2; $pr.SaveAs("$synced\deck.pptx")
$slide = $pr.Slides.Add(1, 12); $slide.Shapes.AddTextbox(1, 10, 10, 300, 50).TextFrame.TextRange.Text = "autosaved slide"
for ($i = 0; $i -lt 40 -and -not ($d.Saved -and $wb.Saved -and $pr.Saved -eq -1); $i++) { Start-Sleep 1 }
$r.word = [bool]$d.Saved; $r.excel = [bool]$wb.Saved; $r.powerpoint = $pr.Saved -eq -1; $r.outsideLeft = -not $o.Saved
$r | ConvertTo-Json | Set-Content $results
# One by one: closing documents while enumerating Office's collection fails half-way.
$errs = @()
foreach ($x in @($o, $d)) { try { $x.Close([ref]0) } catch { $errs += "word close: $_" } } # Word's optional arguments go by reference
try { $word.Quit([ref]0) } catch { $errs += "word quit: $_" }
try { $wb.Close($false) } catch { $errs += "excel close: $_" }
try { $xl.DisplayAlerts = $false; $xl.Quit() } catch { $errs += "excel quit: $_" }
try { $pr.Saved = -1; $pr.Close(); $pp.Quit() } catch { $errs += "powerpoint: $_" }
$errs | Set-Content "$results.errors"
'@
    Set-Content "$work\as-office.ps1" $script
    try {
        Start-Process powershell -ArgumentList "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$work\as-office.ps1`"", "`"$($c.Local)`"", "`"$outside`"", "`"$results`"" -Wait -WindowStyle Hidden
        $r = Get-Content $results -Raw | ConvertFrom-Json
        Check "autosave the document starts out with unsaved changes" { $r.startUnsaved }
        Check "autosave Word: the document in the synced folder is saved" { $r.word }
        Check "autosave Excel: the workbook is saved" { $r.excel }
        Check "autosave PowerPoint: the presentation is saved" { $r.powerpoint }
        Check "autosave a document outside the synced folders is left alone" { $r.outsideLeft }
        for ($i = 0; $i -lt 30 -and -not ((Test-Path "$other\note.docx") -and (DocText "$other\note.docx") -match "autosaved words"); $i++) { Start-Sleep 1 }
        Check "autosave ... and the saved file reaches the other side" { (DocText "$other\note.docx") -match "autosaved words" -and (DocText "$other\sheet.xlsx") -match "autosaved cell" }
        Check "autosave it is logged" { (Get-Content "$($c.Data)\log\*.log" -Raw) -match "saved automatically" }
        # Unisono is still running here: Office must close all the same (no reference to it is kept between rounds).
        for ($i = 0; $i -lt 20 -and @(& $ours).Count -gt 0; $i++) { Start-Sleep 1 }
        $leftOver = @(& $ours).Count
        if ($leftOver) { Write-Host "        still running: $((@(& $ours) | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')" -ForegroundColor DarkGray }
        Check "autosave Office closes although Unisono reached into it" { $leftOver -eq 0 }
    }
    finally {
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
        if ($leftOver) { Start-Sleep 8; Write-Host "        after Unisono stopped: $((@(& $ours) | ForEach-Object { "$($_.Name) $($_.ProcessId)" }) -join ', ')" -ForegroundColor DarkGray }
        # Last resort, only for the Office processes this test started.
        & $ours | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    }
}

# ------------------------------------------------------------------ open Office documents
# The window app on a scratch config (it reaches Office; the command line does not), a Word document and an Excel
# workbook open in the pair's folder, and the other side's copies changed by a second Word and Excel.
function Test-LiveOffice {
    Section "liveoffice: new versions come into open Office documents"
    $other = New-TestDir "$work\lo-other"
    $c = Computer "lo" @{ Kind = "Folder"; RemotePath = $other }
    Use-Data $c.Data
    $p = Start-Process $app -ArgumentList "--tray" -PassThru
    $officeBefore = @(Get-Process WINWORD, EXCEL -ErrorAction SilentlyContinue | ForEach-Object Id)
    $ours = { @(Get-CimInstance Win32_Process -Filter "Name='WINWORD.EXE' or Name='EXCEL.EXE'" |
        Where-Object { $officeBefore -notcontains $_.ProcessId -and $_.CommandLine -match '/automation' }) }
    $results = "$work\lo-results.json"
    $script = @'
param($synced, $other, $results)
$r = @{}
function WaitFor([scriptblock]$cond, [int]$seconds = 90) {
    for ($i = 0; $i -lt $seconds; $i++) { try { if (& $cond) { return $true } } catch { }; Start-Sleep 1 }
    return $false
}
function OpenDoc($app, $path) { foreach ($x in @($app.Documents)) { if ($x.FullName -eq $path) { return $x } }; $null }
function Para($doc, $n) { $doc.Paragraphs.Item($n).Range.Text.TrimEnd("`r") }
function SetPara($doc, $n, $text) { $rg = $doc.Paragraphs.Item($n).Range; $null = $rg.MoveEnd(1, -1); $rg.Text = $text }
$errs = @()
try {
    # Word: this computer's window, and a second Word for the other side.
    $word = New-Object -ComObject Word.Application; $word.Visible = $true; $word.WindowState = 2
    $there = New-Object -ComObject Word.Application; $there.Visible = $false
    $path = "$synced\live.docx"
    $d = $word.Documents.Add(); $null = $d.Content.InsertAfter("first`rsecond`rthird"); $d.SaveAs2($path)
    $r.wordSynced = WaitFor { Test-Path "$other\live.docx" } 60
    Start-Sleep 6
    # 1. Unchanged here: the other side changes paragraph 3.
    $o = $there.Documents.Open("$other\live.docx"); SetPara $o 3 "third from the other side"; $o.Save(); $o.Close([ref]0)
    $r.wordReopened = WaitFor { $x = OpenDoc $word $path; $x -and (Para $x 3) -eq "third from the other side" }
    Start-Sleep 6
    # 2. Changed on both: paragraph 2 there, then at once paragraph 1 here (before the other side is next looked at).
    $d = OpenDoc $word $path
    $o = $there.Documents.Open("$other\live.docx"); SetPara $o 2 "second from the other side"; $o.Save(); $o.Close([ref]0)
    SetPara $d 1 "first from here"; $d.Save()
    $r.wordMerged = WaitFor { $x = OpenDoc $word $path; $x -and (Para $x 2) -eq "second from the other side" -and (Para $x 1) -eq "first from here" }
    $r.wordStillOpen = [bool](OpenDoc $word $path)

    # Excel: the same, cell by cell (a second Excel, since one Excel cannot open two workbooks of the same name).
    $xl = New-Object -ComObject Excel.Application; $xl.Visible = $true; $xl.WindowState = -4140
    $xl2 = New-Object -ComObject Excel.Application; $xl2.Visible = $false; $xl2.DisplayAlerts = $false
    $book = "$synced\live.xlsx"
    $wb = $xl.Workbooks.Add(); $ws = $wb.Worksheets.Item(1); $ws.Range("A1").Value2 = "a"; $ws.Range("B1").Value2 = 1; $wb.SaveAs($book, 51)
    $r.excelSynced = WaitFor { Test-Path "$other\live.xlsx" } 60
    Start-Sleep 6
    $o = $xl2.Workbooks.Open("$other\live.xlsx"); $o.Worksheets.Item(1).Range("B1").Value2 = 2; $o.Save(); $o.Close($false)
    $ws.Range("A1").Value2 = "a from here"; $wb.Save()
    $r.excelMerged = WaitFor { $w = @($xl.Workbooks) | Where-Object { $_.FullName -eq $book } | Select-Object -First 1
        $w -and $w.Worksheets.Item(1).Range("B1").Value2 -eq 2 -and $w.Worksheets.Item(1).Range("A1").Value2 -eq "a from here" }
}
catch { $errs += "$_" }
$r | ConvertTo-Json | Set-Content $results
foreach ($x in @($word, $there)) { if ($x) { try { foreach ($doc in @($x.Documents)) { $doc.Close([ref]0) }; $x.Quit([ref]0) } catch { $errs += "word: $_" } } }
foreach ($x in @($xl, $xl2)) { if ($x) { try { $x.DisplayAlerts = $false; foreach ($w in @($x.Workbooks)) { $w.Close($false) }; $x.Quit() } catch { $errs += "excel: $_" } } }
$errs | Set-Content "$results.errors"
'@
    Set-Content "$work\lo-office.ps1" $script
    try {
        Start-Process powershell -ArgumentList "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$work\lo-office.ps1`"", "`"$($c.Local)`"", "`"$other`"", "`"$results`"" -Wait -WindowStyle Hidden
        $r = Get-Content $results -Raw | ConvertFrom-Json
        $errs = Get-Content "$results.errors" -ErrorAction SilentlyContinue
        if ($errs) { Write-Host "        $($errs -join '; ')" -ForegroundColor DarkGray }
        Check "liveoffice the Word document reaches the other side" { $r.wordSynced }
        Check "liveoffice unchanged here: the open document is opened again with the other side's version" { $r.wordReopened }
        Check "liveoffice changed on both: the other side's paragraph is made in the open document, this computer's kept" { $r.wordMerged }
        Check "liveoffice ... and the document stays open" { $r.wordStillOpen }
        for ($i = 0; $i -lt 30 -and -not ((DocText "$other\live.docx") -match "first from here"); $i++) { Start-Sleep 1 }
        Check "liveoffice ... and the merged document reaches the other side" { (DocText "$other\live.docx") -match "first from here" -and (DocText "$other\live.docx") -match "second from the other side" }
        Check "liveoffice no conflict copy" { @(Get-ChildItem $c.Local, $other -Filter "*(conflict*" -File).Count -eq 0 }
        Check "liveoffice the workbook reaches the other side" { $r.excelSynced }
        Check "liveoffice changed on both: the other side's cell is set in the open workbook, this computer's kept" { $r.excelMerged }
        Check "liveoffice it is logged" { (Get-Content "$($c.Data)\log\*.log" -Raw) -match "merged into the open document" }
    }
    finally {
        if (-not $p.HasExited) { Stop-Process -Id $p.Id -Force }
        & $ours | ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    }
}

# ------------------------------------------------------------------ UI
function Test-Ui {
    Section "ui: window renders"
    # A Drive pair on an account that is not signed in (it fails without touching any Drive) and a folder pair,
    # so both kinds of card are drawn.
    $c = Computer "ui" @{ Kind = "Drive"; RemotePath = "Unisono-tests-$stamp-ui"; Account = "nobody@example.invalid" }
    $cfg = Get-Content "$($c.Data)\config.json" -Raw | ConvertFrom-Json
    $cfg.Pairs += [pscustomobject]@{ Kind = "Folder"; RemotePath = (New-TestDir "$($c.Local)-other"); LocalPath = (New-TestDir "$($c.Local)-2") }
    # Build output in the folder pair, for the ignore suggestion card.
    New-Item -ItemType Directory -Force "$($c.Local)-2\proj\bin" | Out-Null
    Set-Content "$($c.Local)-2\proj\App.csproj" "<Project />"; Set-Content "$($c.Local)-2\proj\bin\App.dll" "binary"
    $cfg | ConvertTo-Json -Depth 6 | Set-Content "$($c.Data)\config.json" -Encoding UTF8
    Use-Data $c.Data; $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = "--remote-debugging-port=9339"
    $p = Start-Process $app -PassThru; Start-Sleep 15
    $env:WEBVIEW2_ADDITIONAL_BROWSER_ARGUMENTS = ""
    try {
        $page = (Invoke-RestMethod "http://127.0.0.1:9339/json" -TimeoutSec 5) | Where-Object type -eq 'page' | Select-Object -First 1
        $ws = New-Object Net.WebSockets.ClientWebSocket
        $ws.ConnectAsync([Uri]$page.webSocketDebuggerUrl, [Threading.CancellationToken]::None).Wait()
        $js = @"
(() => {
  const errors = [];
  for (const f of [renderHeader, renderAccounts, renderPairs, renderSettings]) { try { f(); } catch (e) { errors.push(f.name + ': ' + e.message); } }
  return JSON.stringify({ errors, pairs: document.querySelectorAll('#pairList .card').length,
    google: document.querySelectorAll('#googleList .card').length, nas: document.querySelectorAll('#nasList .card').length });
})()
"@
        $msg = @{ id = 1; method = "Runtime.evaluate"; params = @{ expression = $js; returnByValue = $true } } | ConvertTo-Json -Depth 5 -Compress
        $ws.SendAsync([ArraySegment[byte]][Text.Encoding]::UTF8.GetBytes($msg), 'Text', $true, [Threading.CancellationToken]::None).Wait()
        $buf = New-Object byte[] 65536; $r = $ws.ReceiveAsync([ArraySegment[byte]]$buf, [Threading.CancellationToken]::None).Result
        $res = ([Text.Encoding]::UTF8.GetString($buf, 0, $r.Count) | ConvertFrom-Json).result.result.value | ConvertFrom-Json
        Check "ui every part renders without errors" { $res.errors.Count -eq 0 }
        Check "ui the scratch pairs are listed" { $res.pairs -eq 2 }
        Check "ui stored accounts are listed" { ($res.google + $res.nas) -ge 1 }
        $js = "(() => { const b = document.querySelector('[data-sugpair]'); if (!b) return 'no card'; b.click(); const n = document.querySelectorAll('#sugList [data-sugpat]:checked').length; document.querySelector('#sugOk').click(); return String(n); })()"
        $msg = @{ id = 2; method = "Runtime.evaluate"; params = @{ expression = $js; returnByValue = $true } } | ConvertTo-Json -Depth 5 -Compress
        $ws.SendAsync([ArraySegment[byte]][Text.Encoding]::UTF8.GetBytes($msg), 'Text', $true, [Threading.CancellationToken]::None).Wait()
        $r = $ws.ReceiveAsync([ArraySegment[byte]]$buf, [Threading.CancellationToken]::None).Result
        $sug = ([Text.Encoding]::UTF8.GetString($buf, 0, $r.Count) | ConvertFrom-Json).result.result.value
        Check "ui build output is suggested on the pair's card, ticked" { $sug -eq "1" }
        Start-Sleep 2
        Check "ui ... and ""Ignore checked"" writes it to .unisonoignore" { (Get-Content -LiteralPath "$($c.Local)-2\.unisonoignore" -Raw -ErrorAction SilentlyContinue) -match "(?m)^/proj/bin/\r?$" }
    }
    catch { Check "ui debug connection" { $false } }
    finally { Stop-Process -Id $p.Id -ErrorAction SilentlyContinue }
    $log = Get-ChildItem "$($c.Data)\log\*.log" -ErrorAction SilentlyContinue | Get-Content -ErrorAction SilentlyContinue
    Check "ui no page errors were logged" { -not (($log -join "`n") -match "error window:") }
}

# ------------------------------------------------------------------ run
if (-not (Test-Path $cli)) { throw "UnisonoCli.exe not found in $Bin; run build.ps1 first" }
& $cli version | Select-Object -First 1 | ForEach-Object { Write-Host $_ }

if ($Suite -contains "drive") {
    $remote = "Unisono-tests-$stamp"
    Use-Data (New-TestDir "$work\init-data")
    & $cli init $remote (New-TestDir "$work\init") --create | Out-Null
    try { Test-Core @{ Kind = "Drive"; RemotePath = $remote } "drive"; Test-WriteBack $remote; Test-TabWriteBack $remote }
    finally { if (-not $KeepFiles) { & $cli drive-trash $remote | Out-Null } }
}
if ($Suite -contains "writeback" -and $Suite -notcontains "drive") {
    $remote = "Unisono-tests-$stamp-wb"
    Use-Data (New-TestDir "$work\init-data")
    & $cli init $remote (New-TestDir "$work\init") --create | Out-Null
    try { Test-WriteBack $remote; Test-TabWriteBack $remote }
    finally { if (-not $KeepFiles) { Use-Data "$work\init-data"; & $cli drive-trash $remote | Out-Null } }
}
if ($Suite -contains "nas") {
    if (-not $NasServer -or -not $NasUser -or -not $NasFolder) { throw "the nas suite needs -NasServer, -NasUser and -NasFolder (a folder inside a shared folder)" }
    $server = if ($NasServer -notmatch '[./:]') { "https://$($NasServer.ToLower()).quickconnect.to" } else { $NasServer }
    $remote = "$($NasFolder.TrimEnd('/'))/unisono-tests-$stamp"
    Use-Data (New-TestDir "$work\init-nas-data")
    & $cli init $remote (New-TestDir "$work\init-nas") --create --nas $server $NasUser | Out-Null
    try { Test-Core @{ Kind = "Synology"; RemotePath = $remote; Server = $server; User = $NasUser } "nas" }
    finally { if (-not $KeepFiles) { & $cli nas api $server entry.cgi api=SYNO.FileStation.Delete version=2 method=delete "path=$remote" recursive=true | Out-Null } }
}
if ($Suite -contains "box") {
    # Needs the Box app and a signed-in account ('UnisonoCli box app <id>', 'UnisonoCli box login'); the first account is used.
    $remote = "Unisono-tests-$stamp"
    Use-Data (New-TestDir "$work\init-box-data")
    & $cli init $remote (New-TestDir "$work\init-box") --box --create | Out-Null
    try {
        Test-Core @{ Kind = "Box"; RemotePath = $remote } "box"
        Section "box: names Windows cannot hold"
        $bn = Computer "box-N" @{ Kind = "Box"; RemotePath = $remote }
        Set-Content "$work\colon-source.txt" "made on Box"
        & $cli box put "$work\colon-source.txt" $remote "Canvas 14:28:23.txt" | Out-Null
        $out1 = (Sync $bn) -join "`n"; $out2 = (Sync $bn) -join "`n"
        Check "box a name with ':' is left out with a warning, not an error every cycle" { $out1 -match "which Windows does not allow" -and $out1 -notmatch "[1-9]\d* errors" -and $out2 -notmatch "[1-9]\d* errors" }
        Check "box ... the rest still syncs" { Has $bn "kept.txt" }
        Use-Data $bn.Data; & $cli box exists $remote "Canvas 14:28:23.txt" | Out-Null; $there = $LASTEXITCODE -eq 0
        Check "box ... and it stays on Box" { $there }
    }
    finally { if (-not $KeepFiles) { Use-Data "$work\init-box-data"; & $cli box trash $remote | Out-Null } }
}
if ($Suite -contains "folder") {
    # The other side may be a network folder (-OtherFolder \\server\share\tests); a subfolder is created and removed.
    $other = if ($OtherFolder) { Join-Path $OtherFolder "unisono-tests-$stamp" } else { "$work\other-folder" }
    New-TestDir $other | Out-Null
    try {
        Test-Core @{ Kind = "Folder"; RemotePath = $other } "folder"
        Check "folder the files are plain files in the other folder" { (Test-Path -LiteralPath "$other\kept.txt") -and (Test-Path -LiteralPath "$other\folder2") }
        Check "folder no temporary copies are left behind" { @(Get-ChildItem -LiteralPath $other -Recurse -Filter "*.unisono-part").Count -eq 0 }
        Section "folder: files open in another program are not replaced"
        $o = Computer "folder-O" @{ Kind = "Folder"; RemotePath = $other }
        $null = Sync $o
        $held = [IO.File]::Open((Join-Path $o.Local "kept.txt"), "Open", "Read", "Read")
        Set-Content -LiteralPath "$other\kept.txt" "newer on the other side"; (Get-Item -LiteralPath "$other\kept.txt").LastWriteTime = (Get-Date).AddMinutes(-2)
        $out = Sync $o
        Check "folder a file open in another program is left alone" { ($out -join "`n") -match "open in another program" -and (Text $o "kept.txt") -ne "newer on the other side" }
        $held.Dispose(); $null = Sync $o
        Check "folder ... and updated once it is closed" { (Text $o "kept.txt") -eq "newer on the other side" }
        Section "folder: a running program gets its new version"
        $pr = Computer "folder-P" @{ Kind = "Folder"; RemotePath = $other }
        Set-Content -LiteralPath "$other\prog.exe" "version 1"; (Get-Item -LiteralPath "$other\prog.exe").LastWriteTime = (Get-Date).AddMinutes(-3)
        $null = Sync $pr
        # Windows holds a running .exe like this: others may read and rename it, but not write it.
        $run = [IO.File]::Open((Join-Path $pr.Local "prog.exe"), "Open", "Read", [IO.FileShare]"Read, Delete")
        Set-Content -LiteralPath "$other\prog.exe" "version 2"; (Get-Item -LiteralPath "$other\prog.exe").LastWriteTime = (Get-Date).AddMinutes(-2)
        $out = (Sync $pr) -join "`n"
        Check "folder a running program's new version is put in place" { $out -match "prog\.exe was running" -and (Text $pr "prog.exe") -eq "version 2" }
        Check "folder ... the running one is parked, not synced" { (Test-Path -LiteralPath (Join-Path $pr.Local "prog.exe.unisono-old")) -and -not (Test-Path -LiteralPath "$other\prog.exe.unisono-old") }
        $run.Dispose(); $null = Sync $pr
        Check "folder ... and deleted once nothing runs from it" { -not (Test-Path -LiteralPath (Join-Path $pr.Local "prog.exe.unisono-old")) }
        Remove-Item -LiteralPath "$other\prog.exe"
        Section "folder: previous versions in a folder of your choice"
        $v = Computer "folder-V" @{ Kind = "Folder"; RemotePath = $other }
        $vdir = New-TestDir "$work\my-versions"
        $cfg = Get-Content "$($v.Data)\config.json" -Raw | ConvertFrom-Json; $cfg.Options | Add-Member VersionsFolder $vdir -Force
        $cfg | ConvertTo-Json -Depth 6 | Set-Content "$($v.Data)\config.json" -Encoding UTF8
        $null = Sync $v
        Set-Content -LiteralPath "$other\kept.txt" "changed on the other side"; (Get-Item -LiteralPath "$other\kept.txt").LastWriteTime = (Get-Date).AddMinutes(-1)
        $null = Sync $v
        Check "folder a replaced file is kept in the chosen versions folder" { @(Get-ChildItem $vdir -Recurse -File).Count -ge 1 -and -not (Test-Path "$($v.Data)\versions") }
        Section "folder: a new computer follows the ignore file from its first sync"
        $io = New-TestDir "$work\ign-other"
        $ia = Computer "folder-IA" @{ Kind = "Folder"; RemotePath = $io }
        Put $ia "keep.txt" "synced"; Put $ia "cache\big.bin" "uploaded before it was ignored"
        $null = Sync $ia
        Put $ia ".unisonoignore" "cache/"; $null = Sync $ia
        $ib = Computer "folder-IB" @{ Kind = "Folder"; RemotePath = $io }
        Put $ib "cache\mine.bin" "the new computer's own cache"
        $null = Sync $ib
        Check "folder a new computer does not download what the ignore file leaves out" { (Has $ib "keep.txt") -and (Has $ib ".unisonoignore") -and -not (Has $ib "cache\big.bin") }
        Check "folder ... nor upload it" { -not (Test-Path -LiteralPath "$io\cache\mine.bin") }
        Section "folder: names Windows cannot open (made in WSL)"
        $wo = New-TestDir "$work\wsl-other"
        $w = Computer "folder-W" @{ Kind = "Folder"; RemotePath = $wo }
        [IO.File]::WriteAllText("\\?\$($w.Local)\junk.", "a log a Linux tool wrote")
        Put $w "fine.txt" "ok"
        $out1 = (Sync $w) -join "`n"; $out2 = (Sync $w) -join "`n"
        Check "folder a name ending with a dot is left out with a warning, not an error each cycle" { $out1 -match "ends with a dot" -and $out1 -notmatch "[1-9]\d* errors" -and $out2 -notmatch "[1-9]\d* errors" -and (Test-Path -LiteralPath "$wo\fine.txt") }
        [IO.File]::Delete("\\?\$($w.Local)\junk.")
        Section "folder: a mass deletion is held back"
        $mo = New-TestDir "$work\mass-other"
        $m = Computer "folder-M" @{ Kind = "Folder"; RemotePath = $mo }
        1..10 | ForEach-Object { Put $m "f$_.txt" "file $_" }; Start-Sleep 2; $null = Sync $m
        Remove-Item -LiteralPath "$($m.Local)\f1.txt"; Start-Sleep 2; $null = Sync $m
        Check "folder deleting one file of many still reaches the other side" { -not (Test-Path -LiteralPath "$mo\f1.txt") -and (Test-Path -LiteralPath "$mo\f2.txt") }
        # The folder deleted and made again, empty: what this guards against.
        Remove-Item -LiteralPath $m.Local -Recurse -Force; New-TestDir $m.Local | Out-Null
        $out = (Sync $m) -join "`n"; $null = Sync $m
        Check "folder a folder made again empty does not empty the other side" { $out -match "9 of 9 synced files are gone from this computer" -and @(Get-ChildItem $mo -File).Count -eq 9 }
        Use-Data $m.Data; $out = (& $cli sync --allow-deletes 2>&1 | ForEach-Object { "$_" }) -join "`n"
        Check "folder ... until the deletion is confirmed" { $out -match "as confirmed" -and @(Get-ChildItem $mo -File).Count -eq 0 }
        1..6 | ForEach-Object { Put $m "g$_.txt" "file $_" }; Start-Sleep 2; $null = Sync $m
        Get-ChildItem $mo -File | Remove-Item
        $null = Sync $m
        Check "folder the other side emptied does not empty this computer" { @(Get-ChildItem $m.Local -File).Count -eq 6 }
        Section "folder: ignore suggestions"
        $s = Computer "folder-S" @{ Kind = "Folder"; RemotePath = (New-TestDir "$work\sug-other") }
        Put $s "proj\App.csproj" "<Project />"; Put $s "proj\bin\App.dll" "binary"; Put $s "proj\obj\cache.json" "{}"; Put $s "run.log" "log"
        Put $s "tool\Tool.csproj" "<Project />"; Put $s "tool\bin\Release\Tool.exe" "the only copy of a program"
        Put $s "repo\.gitignore" "out/`nsecret.json`n"; Put $s "repo\out\gen.txt" "generated"; Put $s "repo\secret.json" "{}"; Put $s "repo\.git\logs\HEAD" "history"
        $out = (Sync $s) -join "`n"
        Check "folder build output, .gitignore entries and logs are suggested" { $out -match "suggests ignoring: .*/proj/bin/" -and $out -match "/proj/obj/" -and $out -match "\*\.log" -and $out -match "/repo/\*\*/out/" }
        Check "folder ... but not the only copy of a program" { $out -notmatch "/tool/bin/" }
        Check "folder ... but not what might be wanted, nor anything in .git" { $line = ($out -split "`n" | Where-Object { $_ -match "suggests ignoring" }) -join " "; $line -and $line -notmatch "secret\.json" -and $line -notmatch "\.git" }
        Check "folder ... and nothing is ignored until the user chooses" { Test-Path -LiteralPath "$work\sug-other\proj\bin\App.dll" }
        Put $s "proj\bin\App2.dll" "more"
        Check "folder ... and each is told once" { ((Sync $s) -join "`n") -notmatch "suggests ignoring" }
        Test-Groups
    }
    finally { if (-not $KeepFiles -and $OtherFolder) { Wipe $other } }
}
if ($Suite -contains "groups" -and $Suite -notcontains "folder") { Test-Groups }
if ($Suite -contains "ondemand") {
    $other = "$work\od-other"; New-TestDir $other | Out-Null
    Test-OnDemand @{ Kind = "Folder"; RemotePath = $other }
    Section "ondemand: a pair with a very long remote path"
    # The pair's id holds the whole remote path; Windows refuses long sync root ids.
    $longOther = New-TestDir ("$work\" + ("long-remote-folder-name-" * 6))
    Set-Content -LiteralPath "$longOther\far.txt" "far away"
    $lp = Computer "od-long" @{ Kind = "Folder"; RemotePath = $longOther; OnDemand = $true }
    $out = (Sync $lp) -join "`n"
    try { Check "ondemand a long remote path still registers and syncs" { $out -notmatch "cycle failed" -and (Has $lp "far.txt") } }
    finally { Use-Data $lp.Data; & $cli ondemand-off 2>&1 | Out-Null }
}
if ($Suite -contains "ui") { Test-Ui }
if ($Suite -contains "autosave") { Test-AutoSave }
if ($Suite -contains "liveoffice") { Test-LiveOffice }

if (-not $KeepFiles) { Wipe $work }
Write-Host ""
Write-Host ("{0} passed, {1} failed" -f $script:pass, $script:fail) -ForegroundColor $(if ($script:fail) { "Red" } else { "Green" })
$script:failures | ForEach-Object { Write-Host "  - $_" -ForegroundColor Red }
exit $script:fail
