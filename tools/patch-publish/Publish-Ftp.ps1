#Requires -Version 5.1
<#
.SYNOPSIS
    815 登入器補丁發布工具 (Windows 輔助版，功能對齊 publish-ftp.sh)
.DESCRIPTION
    掃描指定補丁目錄 → 排除系統雜檔 → 計算 MD5 → 比對現有 update.txt 執行增量上傳 →
    先傳所有異動實體檔，最後才發布 update.txt（支援本機 FTP 目錄直寫或遠端 FTP 上傳）。
.EXAMPLE
    .\Publish-Ftp.ps1 -SourceDir .\patch_files -HostName 127.0.0.1 -User uploader -Password secret
    .\Publish-Ftp.ps1 -SourceDir .\patch_files -LocalFtpRoot D:\ftp_root -DryRun
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$SourceDir,

    [string]$HostName = '',
    [int]$Port = 21,
    [string]$User = 'anonymous',
    [string]$Password = $env:EVE_FTP_PASS,
    [string]$RemoteDir = '/',
    [string]$LocalFtpRoot = '',
    [string]$ManifestName = 'update.txt',
    [switch]$Ssl,
    [switch]$Full,
    [switch]$CheckEncoding,
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $SourceDir -PathType Container)) {
    throw "找不到來源目錄: $SourceDir"
}
if ([string]::IsNullOrWhiteSpace($LocalFtpRoot) -and [string]::IsNullOrWhiteSpace($HostName) -and -not $DryRun) {
    throw '請指定 -HostName 或 -LocalFtpRoot（或使用 -DryRun 試跑）'
}

$ExcludeDirs = @('.git', '.svn', '.hg', '.update', '__MACOSX', '.Spotlight-V100', '.Trashes', '.fseventsd', 'backup_launcher', 'log', 'logs')
$ExcludeGlobs = @('.DS_Store', '._*', '*.bak', '*.tmp', '*.part', '*.log', '*.evelauncher.*', '*.new', 'ui-debug.log', 'EveLauncher.error.log', $ManifestName)

function Normalize-RemoteDir([string]$d) {
    if ([string]::IsNullOrWhiteSpace($d)) { return '/' }
    $d = $d.Replace('\', '/')
    if (-not $d.StartsWith('/')) { $d = '/' + $d }
    if (-not $d.EndsWith('/')) { $d += '/' }
    return $d
}

$RemoteDir = Normalize-RemoteDir $RemoteDir
$BaseFtpUrl = if ($HostName) {
    'ftp://' + $HostName + $(if ($Port -ne 21) { ":$Port" } else { '' }) + $RemoteDir
} else { '' }

function New-FtpReq([string]$Url, [string]$Method) {
    $req = [System.Net.FtpWebRequest]::Create($Url)
    $req.Method = $Method
    $pass = if ([string]::IsNullOrEmpty($Password) -and ($User -eq 'anonymous' -or $User -eq 'ftp')) { 'anonymous@example.com' } else { $Password }
    $req.Credentials = New-Object System.Net.NetworkCredential($User, $pass)
    $req.UseBinary = $true
    $req.UsePassive = $true
    $req.EnableSsl = [bool]$Ssl
    $req.KeepAlive = $false
    return $req
}

function Ensure-FtpDir([string]$RelDir) {
    if ([string]::IsNullOrWhiteSpace($RelDir)) { return }
    $acc = ''
    foreach ($seg in ($RelDir -split '/' | Where-Object { $_ -ne '' })) {
        $acc = if ($acc) { "$acc/$seg" } else { $seg }
        $url = $BaseFtpUrl + (($acc -split '/' | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/')
        try {
            $req = New-FtpReq $url ([System.Net.WebRequestMethods+Ftp]::MakeDirectory)
            $resp = $req.GetResponse()
            $resp.Close()
        } catch {
            # 目錄已存在時 FTP 回傳 550，忽略繼續
        }
    }
}

function Upload-FtpFile([string]$LocalFile, [string]$RelPath) {
    $parent = Split-Path -Parent $RelPath
    if ($parent) { Ensure-FtpDir ($parent.Replace('\', '/')) }
    $encRel = (($RelPath.Replace('\', '/') -split '/') | ForEach-Object { [Uri]::EscapeDataString($_) }) -join '/'
    $req = New-FtpReq ($BaseFtpUrl + $encRel) ([System.Net.WebRequestMethods+Ftp]::UploadFile)
    $bytes = [System.IO.File]::ReadAllBytes($LocalFile)
    $req.ContentLength = $bytes.Length
    $rs = $req.GetRequestStream()
    try { $rs.Write($bytes, 0, $bytes.Length) } finally { $rs.Close() }
    $resp = $req.GetResponse()
    $resp.Close()
}

# 1) 增量模式嘗試讀取現有 update.txt
$OldMd5 = @{}
if (-not $Full) {
    $oldText = $null
    if ($LocalFtpRoot -and (Test-Path -LiteralPath (Join-Path $LocalFtpRoot $ManifestName))) {
        $oldText = [System.IO.File]::ReadAllText((Join-Path $LocalFtpRoot $ManifestName), [System.Text.Encoding]::UTF8)
        Write-Host "[*] 已讀取本機現有清單" -ForegroundColor Cyan
    } elseif ($HostName) {
        try {
            $req = New-FtpReq ($BaseFtpUrl + [Uri]::EscapeDataString($ManifestName)) ([System.Net.WebRequestMethods+Ftp]::DownloadFile)
            $resp = $req.GetResponse()
            $sr = New-Object System.IO.StreamReader($resp.GetResponseStream(), [System.Text.Encoding]::UTF8)
            $oldText = $sr.ReadToEnd()
            $sr.Close()
            $resp.Close()
            Write-Host "[*] 已讀取遠端現有清單" -ForegroundColor Cyan
        } catch {
            Write-Host "[*] 遠端尚無現有清單，將執行全量首次發布" -ForegroundColor Yellow
        }
    }

    if ($oldText) {
        $sec = ''
        $fMap = @{}
        $mMap = @{}
        foreach ($line in ($oldText -split "`r?`n")) {
            $s = $line.Trim()
            if (-not $s -or $s.StartsWith(';') -or $s.StartsWith('#')) { continue }
            if ($s -match '^\[([^\]]+)\]') { $sec = $Matches[1].Trim().ToLowerInvariant(); continue }
            $eq = $s.IndexOf('=')
            if ($eq -le 0) { continue }
            $k = $s.Substring(0, $eq).Trim().ToLowerInvariant()
            $v = ($s.Substring($eq + 1) -split ';', 2)[0].Trim()
            if ($sec -eq 'update') {
                if ($k.StartsWith('file_')) { $fMap[$k.Substring(5)] = $v.Replace('\', '/').TrimStart('/') }
                elseif ($k.StartsWith('md5_')) { $mMap[$k.Substring(4)] = $v.ToLowerInvariant() }
            }
        }
        foreach ($k in $fMap.Keys) {
            if ($mMap.ContainsKey($k) -and $mMap[$k].Length -eq 32) {
                $OldMd5[$fMap[$k]] = $mMap[$k]
            }
        }
    }
}

# 2) 掃描來源目錄
$srcFull = (Resolve-Path -LiteralPath $SourceDir).Path.TrimEnd('\')
$allFiles = Get-ChildItem -LiteralPath $srcFull -Recurse -File | Sort-Object FullName
$entries = [System.Collections.Generic.List[object]]::new()

foreach ($f in $allFiles) {
    $rel = $f.FullName.Substring($srcFull.Length + 1).Replace('\', '/')
    $segs = $rel -split '/'
    if ($segs | Where-Object { $ExcludeDirs -contains $_ -or $_.StartsWith('._') }) { continue }
    $skip = $false
    foreach ($g in $ExcludeGlobs) {
        if ($f.Name -like $g) { $skip = $true; break }
    }
    if ($skip) { continue }

    if ($CheckEncoding) {
        if ($f.Name -ieq 'Encoder.ini') {
            $raw = [System.IO.File]::ReadAllBytes($f.FullName)
            if ($raw.Length -ge 3 -and $raw[0] -eq 0xEF -and $raw[1] -eq 0xBB -and $raw[2] -eq 0xBF) {
                Write-Warning "$rel 含 UTF-8 BOM，Encoder.ini 應為 BIG5 (CP950)"
            }
        } elseif ($f.Name -ieq 'EveLauncher.ini') {
            $raw = [System.IO.File]::ReadAllBytes($f.FullName)
            if ($raw.Length -ge 3 -and $raw[0] -eq 0xEF -and $raw[1] -eq 0xBB -and $raw[2] -eq 0xBF) {
                Write-Warning "$rel 含 UTF-8 BOM，建議改為 UTF-8 無 BOM"
            }
        }
    }

    $hash = (Get-FileHash -LiteralPath $f.FullName -Algorithm MD5).Hash.ToLowerInvariant()
    $changed = ($OldMd5[$rel] -ne $hash)
    $entries.Add([pscustomobject]@{
        Rel     = $rel
        Full    = $f.FullName
        Md5     = $hash
        Changed = $changed
    })
}

$changedList = @($entries | Where-Object { $_.Changed })
Write-Host ("[*] 掃描完成：總計 {0} 個檔案，需上傳異動 {1} 個檔案" -f $entries.Count, $changedList.Count) -ForegroundColor Cyan
foreach ($c in $changedList) {
    Write-Host ("  + {0} ({1})" -f $c.Rel, $c.Md5.Substring(0, 8))
}

$sb = [System.Text.StringBuilder]::new()
[void]$sb.AppendLine('[main]')
[void]$sb.AppendLine("count=$($entries.Count)")
[void]$sb.AppendLine('')
[void]$sb.AppendLine('[update]')
for ($i = 0; $i -lt $entries.Count; $i++) {
    [void]$sb.AppendLine("file_$i=$($entries[$i].Rel)")
    [void]$sb.AppendLine("md5_$i=$($entries[$i].Md5)")
}
$manifestText = $sb.ToString()

if ($DryRun) {
    Write-Host "--- [DryRun] 產生的 $ManifestName ---" -ForegroundColor Yellow
    Write-Output $manifestText
    exit 0
}

$tmpManifest = Join-Path ([System.IO.Path]::GetTempPath()) ("eve815_" + [Guid]::NewGuid().ToString('N') + "_$ManifestName")
try {
    [System.IO.File]::WriteAllText($tmpManifest, $manifestText, (New-Object System.Text.UTF8Encoding($false)))

    if ($LocalFtpRoot) {
        New-Item -ItemType Directory -Path $LocalFtpRoot -Force | Out-Null
        foreach ($c in $changedList) {
            $dst = Join-Path $LocalFtpRoot ($c.Rel.Replace('/', '\'))
            New-Item -ItemType Directory -Path (Split-Path -Parent $dst) -Force | Out-Null
            Copy-Item -LiteralPath $c.Full -Destination "$dst.tmp" -Force
            Move-Item -LiteralPath "$dst.tmp" -Destination $dst -Force
            Write-Host "[OK] 本機寫入: $($c.Rel)" -ForegroundColor Green
        }
        $dstMan = Join-Path $LocalFtpRoot $ManifestName
        Copy-Item -LiteralPath $tmpManifest -Destination "$dstMan.tmp" -Force
        Move-Item -LiteralPath "$dstMan.tmp" -Destination $dstMan -Force
        Write-Host "[OK] 清單已原子更新: $dstMan" -ForegroundColor Green
    } else {
        foreach ($c in $changedList) {
            Upload-FtpFile $c.Full $c.Rel
            Write-Host "[OK] FTP 上傳: $($c.Rel)" -ForegroundColor Green
        }
        $tmpRemote = "$ManifestName.tmp"
        Upload-FtpFile $tmpManifest $tmpRemote
        try {
            $renReq = New-FtpReq ($BaseFtpUrl + [Uri]::EscapeDataString($tmpRemote)) ([System.Net.WebRequestMethods+Ftp]::Rename)
            $renReq.RenameTo = $ManifestName
            $renResp = $renReq.GetResponse()
            $renResp.Close()
            Write-Host "[OK] 清單已原子改名發布: $BaseFtpUrl$ManifestName" -ForegroundColor Green
        } catch {
            Upload-FtpFile $tmpManifest $ManifestName
            Write-Host "[OK] 清單已覆蓋發布: $BaseFtpUrl$ManifestName" -ForegroundColor Green
        }
    }
} finally {
    if (Test-Path -LiteralPath $tmpManifest) { Remove-Item -LiteralPath $tmpManifest -Force -ErrorAction SilentlyContinue }
}
