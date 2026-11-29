# The runtime archives of setup-engine.ps1 and setup-rewrite.ps1, dot-sourced by both and by install.ps1. A runtime folder holds the
# marker .archive-sha256: the SHA-256 of every pinned archive unpacked into it, one per line in the order unpacked, then every file
# they hold as "<bytes> <path>". A runtime is in place while its marker names exactly the archives a setup needs and every file it
# lists is there with its size: nothing is downloaded or unpacked then, so a running speech worker or local model server keeps its
# files. An archive is deleted once it is unpacked and checked. Markers of earlier versions list no files, so their runtime is checked
# against its archive once more, and an archive such a marker names is kept for that check.

function Test-RuntimeInPlace([string]$Runtime, [string[]]$Hashes) {
    $marker = Join-Path $Runtime '.archive-sha256'
    if (-not (Test-Path -LiteralPath $marker -PathType Leaf)) { return $false }
    $lines = @(Get-Content -LiteralPath $marker -Encoding UTF8 | ForEach-Object { $_.Trim() } | Where-Object { $_ })
    $files = @($lines | Where-Object { $_ -match '^\d+ ' })
    if ($files.Count -eq 0 -or (@($lines | Where-Object { $_ -notmatch '^\d+ ' }) -join ',') -ne ($Hashes -join ',')) { return $false }
    foreach ($line in $files) {
        $bytes, $name = $line -split ' ', 2
        $file = Get-Item -LiteralPath (Join-Path $Runtime $name) -Force -ErrorAction SilentlyContinue
        if (-not $file -or $file.PSIsContainer -or $file.Length -ne [long]$bytes) { return $false }
    }
    $true
}

# Unpacks the verified archives into the runtime folder, a later archive's file over an earlier one's of the same path. Only files that
# are missing or differ from the archive's are written: a runtime from before the marker, or one with a file gone, keeps the files that
# match, also those a running process holds. Then the marker is written and the runtime checked against it; Remove-RuntimeArchives
# deletes the archives.
function Install-RuntimeArchives([string]$Runtime, [string[]]$Archives, [string[]]$Hashes) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $marker = Join-Path $Runtime '.archive-sha256'
    if (Test-Path -LiteralPath $marker) { Remove-Item -LiteralPath $marker -Force }
    $folder = [IO.Path]::GetFullPath($Runtime).TrimEnd('\') + '\'
    $zips = @(foreach ($archive in $Archives) { [IO.Compression.ZipFile]::OpenRead($archive) })
    try {
        $entries = [ordered]@{}
        foreach ($zip in $zips) { foreach ($entry in $zip.Entries) { if ($entry.Name) { $entries[$entry.FullName.Replace('/', '\')] = $entry } } }
        foreach ($name in @($entries.Keys)) {
            $target = [IO.Path]::GetFullPath((Join-Path $Runtime $name))
            if (-not $target.StartsWith($folder, [StringComparison]::OrdinalIgnoreCase)) { throw "The archive holds $name, outside its runtime folder; nothing was unpacked." }
            $file = Get-Item -LiteralPath $target -Force -ErrorAction SilentlyContinue
            $same = $false
            if ($file -and $file.Length -eq $entries[$name].Length) {
                $stream = $entries[$name].Open()
                try { $same = (Get-FileHash -InputStream $stream).Hash -eq (Get-FileHash -LiteralPath $target).Hash } finally { $stream.Dispose() }
            }
            if (-not $same) {
                New-Item -ItemType Directory -Force -Path (Split-Path $target -Parent) | Out-Null
                [IO.Compression.ZipFileExtensions]::ExtractToFile($entries[$name], $target, $true)
            }
        }
        $listed = @(foreach ($name in $entries.Keys) { "$($entries[$name].Length) $name" })
    } finally { foreach ($zip in $zips) { $zip.Dispose() } }
    Set-Content -LiteralPath $marker -Value (@($Hashes) + $listed) -Encoding UTF8
    if (-not (Test-RuntimeInPlace $Runtime $Hashes)) { Remove-Item -LiteralPath $marker -Force; throw 'The verified runtime archive did not unpack completely.' }
}

# Deletes each pinned runtime archive in the downloads folder: those a setup has just unpacked and those earlier versions kept after
# unpacking them. Only by its pinned name and with its pinned hash and never through a link; anything else stays, and so does an
# archive an earlier version's marker names until a setup has checked its runtime against it. One that cannot be read or deleted now
# is tried again by the next setup or update.
function Remove-RuntimeArchives([string]$DataRoot, [object[]]$Runtimes) {
    $downloads = Get-Item -LiteralPath (Join-Path $DataRoot 'downloads') -Force -ErrorAction SilentlyContinue
    if (-not $downloads -or $downloads.Attributes -band [IO.FileAttributes]::ReparsePoint) { return }
    $unchecked = @(Get-ChildItem -LiteralPath (Join-Path $DataRoot 'runtime') -Directory -Force -ErrorAction SilentlyContinue | ForEach-Object {
        $lines = @(Get-Content -LiteralPath (Join-Path $_.FullName '.archive-sha256') -Encoding UTF8 -ErrorAction SilentlyContinue | ForEach-Object { $_.Trim() })
        if (-not ($lines -match '^\d+ ')) { $lines }
    })
    foreach ($runtime in $Runtimes) {
        $archive = Get-Item -LiteralPath (Join-Path $downloads.FullName $runtime.File) -Force -ErrorAction SilentlyContinue
        if ($archive -and -not $archive.PSIsContainer -and -not ($archive.Attributes -band [IO.FileAttributes]::ReparsePoint) -and $archive.Length -eq [long]$runtime.Bytes `
            -and $unchecked -notcontains $runtime.Sha256 -and (Get-FileHash -LiteralPath $archive.FullName -Algorithm SHA256 -ErrorAction SilentlyContinue).Hash -eq $runtime.Sha256) {
            Remove-Item -LiteralPath $archive.FullName -Force -ErrorAction SilentlyContinue
        }
    }
}
