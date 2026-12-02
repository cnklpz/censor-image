# 把 lexicon\*.txt 打成一个 gzip 资源：每个文件以 \x01文件名\n 开头，后接内容（UTF-8）。
param([string]$Src = "lexicon", [string]$Dst = "build\lexicon.gz")
$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding($false)
$sb = New-Object System.Text.StringBuilder
$files = Get-ChildItem -Path $Src -Filter *.txt | Sort-Object { [string]$_.BaseName } -Culture ""
foreach ($f in $files) {
    [void]$sb.Append([char]1).Append($f.BaseName).Append("`n")
    [void]$sb.Append([System.IO.File]::ReadAllText($f.FullName, $utf8))
}
New-Item -ItemType Directory -Force -Path (Split-Path $Dst) | Out-Null
$bytes = $utf8.GetBytes($sb.ToString())
$out = [System.IO.File]::Create($Dst)
$gz = New-Object System.IO.Compression.GZipStream($out, [System.IO.Compression.CompressionLevel]::Optimal)
$gz.Write($bytes, 0, $bytes.Length)
$gz.Close(); $out.Close()
Write-Host ("{0} files -> {1} ({2} bytes)" -f $files.Count, $Dst, (Get-Item $Dst).Length)
