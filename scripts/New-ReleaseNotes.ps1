# 生成 Release 说明：上一个 v* 标签以来的提交列表（按标题关键词分组）加下载表格。
# 用法：./scripts/New-ReleaseNotes.ps1 -Tag v0.7.3 [-Repo ahdiua/Video2Subtitle] [-Out notes.md]
# 发布工作流在打标签后调用；本地可以对已有标签预览，例如 -Tag v0.7.2。
param(
    [Parameter(Mandatory)] [string] $Tag,
    [string] $Repo = 'ahdiua/Video2Subtitle',
    [string] $Template = (Join-Path $PSScriptRoot '..\.github\release-notes.md'),
    [string] $Out
)
$ErrorActionPreference = 'Stop'
$version = $Tag.TrimStart('v')

# 上一个 v* 标签；没有时（第一次发布）列出全部历史
$previous = git describe --tags --abbrev=0 --match 'v*' "$Tag^" 2>$null
if ($LASTEXITCODE -ne 0) { $previous = $null }
$range = $previous ? "$previous..$Tag" : $Tag
$commits = @(git log --no-merges --format='%H%x09%s' $range | ForEach-Object {
    $sha, $subject = $_ -split "`t", 2
    [pscustomobject]@{ Sha = $sha; Subject = $subject }
})
if ($LASTEXITCODE -ne 0) { throw "读取提交失败：$range" }

# 提交标题是中文、没有 feat/fix 前缀，按关键词归类
$groups = [ordered]@{ '更新内容 / What''s Changed' = @(); '问题修复 / Fixes' = @(); '文档 / Docs' = @() }
foreach ($c in $commits) {
    $key = if ($c.Subject -match '修复|修正') { '问题修复 / Fixes' }
        elseif ($c.Subject -match '^(文档|README)') { '文档 / Docs' }
        else { '更新内容 / What''s Changed' }
    $groups[$key] += $c
}
$changes = foreach ($name in $groups.Keys) {
    if ($groups[$name].Count -eq 0) { continue }
    "## $name"
    ''
    foreach ($c in $groups[$name]) { "- [``$($c.Sha.Substring(0, 7))``](https://github.com/$Repo/commit/$($c.Sha)) $($c.Subject)" }
    ''
}
$changes += if ($previous) { "**Full Changelog**: [$previous...$Tag](https://github.com/$Repo/compare/$previous...$Tag)" }
    else { "**Full Changelog**: [$Tag](https://github.com/$Repo/commits/$Tag)" }

$notes = (Get-Content -Raw $Template).Replace('{changes}', ($changes -join "`n").TrimEnd()).
    Replace('{version}', $version).Replace('{tag}', $Tag).Replace('{repo}', $Repo)
if ($Out) { Set-Content -Encoding utf8NoBOM $Out $notes } else { $notes }
