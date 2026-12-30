# Build an offline Windows plugin. Only the two documented root entries are packaged.
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position=0)] [string]$Source,
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '..\dist\plugins')
)
$ErrorActionPreference = 'Stop'
$sourceFolder = (Resolve-Path -LiteralPath $Source).ProviderPath
$manifestPath = Join-Path $sourceFolder 'plugin.json'
$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding UTF8 | ConvertFrom-Json
if ($manifest.apiVersion -ne 1 -or $manifest.id -cnotmatch '^[a-z][a-z0-9-]{0,30}(\.[a-z][a-z0-9-]{0,30}){1,5}$' -or
    $manifest.id.Length -gt 80 -or $manifest.id.StartsWith('scheduler.') -or
    $manifest.version -cnotmatch '^(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})\.(0|[1-9][0-9]{0,5})$') {
    throw 'Invalid version, identifier or plugin API version'
}
$names = @('plugin.json')
$js = Test-Path -PathType Leaf -LiteralPath (Join-Path $sourceFolder 'main.js')
if ($js -ne ($manifest.permissions -ccontains 'javascript')) { throw 'main.js and the javascript permission must agree' }
if ($js) { $names += 'main.js' }

Add-Type -AssemblyName System.IO.Compression
$buffer = [System.IO.MemoryStream]::new()
try {
    $archive = [System.IO.Compression.ZipArchive]::new($buffer, [System.IO.Compression.ZipArchiveMode]::Create, $true)
    try {
        foreach ($name in $names) {
            $item = Get-Item -LiteralPath (Join-Path $sourceFolder $name)
            $limit = if ($name -eq 'main.js') { 256kb } else { 96kb }
            if ($item.Length -le 0 -or $item.Length -gt $limit -or $item.Attributes.HasFlag([IO.FileAttributes]::ReparsePoint)) {
                throw "Invalid input for $name"
            }
            $entry = $archive.CreateEntry($name)
            $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
            $target = $entry.Open()
            try {
                $bytes = [IO.File]::ReadAllBytes($item.FullName)
                $target.Write($bytes, 0, $bytes.Length)
            } finally { $target.Dispose() }
        }
    } finally { $archive.Dispose() }

    $outDir = [IO.Directory]::CreateDirectory($ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputDirectory))
    $path = Join-Path $outDir.FullName "$($manifest.id)-$($manifest.version).schedplugin"
    $bytes = $buffer.ToArray()
    if (Test-Path -LiteralPath $path) {
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($path)) -cne [Convert]::ToBase64String($bytes)) {
            throw 'A different package already uses this version. Increment the manifest version or choose another output directory.'
        }
    } else {
        $file = [IO.File]::Open($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
        try { $file.Write($bytes, 0, $bytes.Length) } finally { $file.Dispose() }
    }
    Get-Item -LiteralPath $path
} finally { $buffer.Dispose() }
