#requires -Version 7.0
[CmdletBinding()]
param(
    [switch] $Codex,
    [switch] $Shortcut
)
$ErrorActionPreference = 'Stop'
if (-not $IsWindows -or -not [Environment]::Is64BitOperatingSystem) { throw '接收端需要 Windows x64。其他平台请单独使用 skills/photo-relay。' }
$program = Join-Path $PSScriptRoot 'app\PhotoRelay.exe'
if (-not (Test-Path -LiteralPath $program -PathType Leaf)) {
    $program = Join-Path $PSScriptRoot 'PhotoRelay\bin\release-app\PhotoRelay.exe'
}
if (-not (Test-Path -LiteralPath $program -PathType Leaf)) { throw '请先运行 .\PhotoRelay\build.ps1 或下载已编译的便携套件。' }
$root = Join-Path $env:LOCALAPPDATA 'PhotoRelay'
$target = Join-Path $root 'PhotoRelay.exe'
$codexRoot = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
$rules = Join-Path $codexRoot 'AGENTS.md'
$skill = Join-Path $codexRoot 'skills\photo-relay'
$backup = Join-Path $root ('backups\' + (Get-Date -Format 'yyyyMMdd_HHmmss_fff'))
function Save-RelayBackup([string]$SourceFile, [string]$Name) {
    if (Test-Path -LiteralPath $SourceFile -PathType Leaf) {
        $dest = Join-Path $backup $Name
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
        Copy-Item -LiteralPath $SourceFile -Destination $dest
    }
}
if (Get-Process -Name PhotoRelay -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $target }) {
    throw '请先结束等图并退出「拍给电脑」，再运行安装脚本。'
}
if ($Codex) {
    $block = [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'Codex-photo.md')).Trim()
    $text = if (Test-Path -LiteralPath $rules) { [IO.File]::ReadAllText($rules,[Text.UTF8Encoding]::new($false,$true)) } else { '' }
    $begin = '<!-- photo-relay:begin -->'
    $end = '<!-- photo-relay:end -->'
    $i = $text.IndexOf($begin,[StringComparison]::Ordinal)
    $j = $text.IndexOf($end,[StringComparison]::Ordinal)
    if ($i -lt 0 -and $j -lt 0) {
        $newText = $text + $(if ($text) { [Environment]::NewLine * 2 } else { '' }) + $block + [Environment]::NewLine
    } elseif ($i -ge 0 -and $j -gt $i -and $text.LastIndexOf($begin,[StringComparison]::Ordinal) -eq $i -and $text.LastIndexOf($end,[StringComparison]::Ordinal) -eq $j) {
        $newText = $text.Substring(0,$i) + $block + $text.Substring($j + $end.Length)
    } else { throw 'AGENTS.md 的 photo-relay 起止标记不完整或有多组，已停止安装。' }
    $files = 'SKILL.md','agents\openai.yaml','scripts\inbox.py','references\protocol.md'
    foreach ($name in $files) {
        $source = Join-Path $PSScriptRoot "skills\photo-relay\$name"
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) { throw "缺少 $name" }
    }
}
[IO.Directory]::CreateDirectory($root) | Out-Null
Save-RelayBackup $target 'PhotoRelay.exe'
foreach ($license in 'QRCoder-LICENSE.txt','ASP.NET-LICENSE.txt','THIRD-PARTY-NOTICES.TXT') {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "PhotoRelay\$license") -Destination (Join-Path $root $license) -Force
}
$staged = Join-Path $root ('PhotoRelay-' + [guid]::NewGuid().ToString('N') + '.tmp')
Copy-Item -LiteralPath $program -Destination $staged
if ((Get-FileHash -LiteralPath $staged).Hash -ne (Get-FileHash -LiteralPath $program).Hash) { throw '程序文件校验失败。' }
[IO.File]::Move($staged, $target, $true)
Write-Output "已安装 $target"
if ($Codex) {
    Save-RelayBackup $rules 'AGENTS.md'
    foreach ($name in $files) {
        $source = Join-Path $PSScriptRoot "skills\photo-relay\$name"
        $dest = Join-Path $skill $name
        Save-RelayBackup $dest "photo-relay\$name"
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($dest)) | Out-Null
        Copy-Item -LiteralPath $source -Destination $dest -Force
    }
    $pending = Join-Path $codexRoot ('photo-relay-' + [guid]::NewGuid().ToString('N') + '.tmp')
    [IO.File]::WriteAllText($pending,$newText,[Text.UTF8Encoding]::new($false))
    [IO.File]::Move($pending,$rules,$true)
    Write-Output "已更新 $rules 的 photo-relay 规则和 $skill"
}
if ($Shortcut) {
    $link = Join-Path ([Environment]::GetFolderPath('Programs')) '拍给电脑（后台接收）.lnk'
    Save-RelayBackup $link 'Shortcut.lnk'
    $shell = New-Object -ComObject WScript.Shell
    $entry = $shell.CreateShortcut($link)
    $entry.TargetPath = $target
    $entry.Arguments = '--resident'
    $entry.WorkingDirectory = $root
    $entry.Description = '手动开启主动接收。双击托盘图标可查看配对窗口，右键可退出。'
    $entry.IconLocation = "$target,0"
    $entry.Save()
    Write-Output "已创建开始菜单快捷方式 $link"
}
if (Test-Path -LiteralPath $backup) { Write-Output "被替换的文件已备份至 $backup" }
Write-Output '程序未启动。已保留现有配对和照片，未修改开机设置。'
