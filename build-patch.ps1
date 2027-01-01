param(
    [string]$Tag = "",
    [string]$PublishDir = "",
    [string]$OutDir = ""
)

$ErrorActionPreference = 'Stop'
try {
    if ([string]::IsNullOrWhiteSpace($Tag)) { throw '必须指定 -Tag 参数，例如 -Tag r27' }
    if ($Tag -notmatch '^[A-Za-z0-9._-]+$') { throw 'Tag 只能包含字母、数字、点、下划线、横线' }
    $tagMatch = [regex]::Match($Tag, '(\d+)$')
    if (-not $tagMatch.Success) { throw 'Tag 末尾必须带数字编号，例如 r27' }
    $version = [int]$tagMatch.Groups[1].Value

    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $projRoot = $PSScriptRoot
    $auFile = Join-Path $projRoot 'AppUpdater.cs'
    $auText = [IO.File]::ReadAllText($auFile, [Text.Encoding]::UTF8)
    $auMatch = [regex]::Match($auText, 'BuildRevision\s*=\s*(\d+)')
    if (-not $auMatch.Success) { throw '未在 AppUpdater.cs 里找到 BuildRevision 常量' }
    $buildRev = [int]$auMatch.Groups[1].Value
    if ($version -lt $buildRev) { # r59: 源码 BuildRevision 与发版 tag 相等是正常状态，只有 tag 落后于代码才拒绝
        throw "Tag 版本号 $version 必须大于 AppUpdater.cs 里的 BuildRevision ($buildRev)，否则客户端会按防降级规则拒绝安装。发版前请先把 BuildRevision 改成 $version。"
    }

    if ([string]::IsNullOrWhiteSpace($PublishDir)) {
        $latest = Get-ChildItem (Join-Path $projRoot 'bin') -Directory -Filter 'publish_*' |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
        if (-not $latest) { throw 'bin 下找不到 publish_* 目录，请先 dotnet publish 或指定 -PublishDir' }
        $PublishDir = $latest.FullName
    }
    if (-not (Test-Path -LiteralPath $PublishDir)) { throw "PublishDir 不存在：$PublishDir" }
    $PublishDir = (Resolve-Path -LiteralPath $PublishDir).Path

    $relFiles = @('猫影.dll', '猫影.exe', 'ui/index.html', 'ui/player.html')
    foreach ($rel in $relFiles) {
        $p = Join-Path $PublishDir ($rel -replace '/', '\')
        if (-not (Test-Path -LiteralPath $p)) { throw "发布目录缺少文件：$p" }
    }

    $stamp = Get-Date -Format 'yyyyMMdd_HHmmss'
    $stageRoot = Join-Path $env:TEMP "MaoyingPatchStage_$stamp"
    $stageDir = Join-Path $stageRoot 'stage'
    New-Item -ItemType Directory -Force -Path $stageDir | Out-Null

    try {
        $fileEntries = @()
        foreach ($rel in $relFiles) {
            $src = Join-Path $PublishDir ($rel -replace '/', '\')
            $dst = Join-Path $stageDir ($rel -replace '/', '\')
            New-Item -ItemType Directory -Force -Path ([IO.Path]::GetDirectoryName($dst)) | Out-Null
            Copy-Item -LiteralPath $src -Destination $dst -Force
            $hash = (Get-FileHash -LiteralPath $dst -Algorithm SHA256).Hash.ToUpperInvariant()
            $fileEntries += [ordered]@{ path = $rel; sha256 = $hash }
        }

        $manifest = [ordered]@{
            version = $version
            tag     = $Tag
            builtAt = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
            files   = $fileEntries
        }
        $manifestJson = $manifest | ConvertTo-Json -Depth 5
        [System.IO.File]::WriteAllText((Join-Path $stageDir 'patch.json'), $manifestJson, (New-Object System.Text.UTF8Encoding($false)))

        if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = $PublishDir }
        if (-not (Test-Path -LiteralPath $OutDir)) { New-Item -ItemType Directory -Force -Path $OutDir | Out-Null }
        $zipPath = Join-Path $OutDir 'MaoyingPatch.zip'
        if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

        [System.IO.Compression.ZipFile]::CreateFromDirectory(
            $stageDir, $zipPath,
            [System.IO.Compression.CompressionLevel]::Optimal, $false)

        $zipSizeKb = [Math]::Round((Get-Item -LiteralPath $zipPath).Length / 1024.0, 1)
        Write-Host "已生成小补丁包：$zipPath ($zipSizeKb KB)" -ForegroundColor Green
        Write-Host "对应版本：$Tag (version=$version)  发 GitHub Release 时把此 zip 一起上传即可" -ForegroundColor Cyan
    } finally {
        if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue }
    }
    exit 0
} catch {
    Write-Host ("[build-patch 失败] " + $_.Exception.Message + "  位置: " + $_.InvocationInfo.PositionMessage) -ForegroundColor Red
    exit 1
}