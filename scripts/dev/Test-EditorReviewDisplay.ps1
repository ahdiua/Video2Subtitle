# 在隔离加载上下文中验证真实 VM，无需启动 WinUI。
param([string]$AppDirectory = (Join-Path $PSScriptRoot '../../src/Video2Subtitle.App/bin/unpackaged/Debug/net10.0-windows10.0.26100.0/win-x64'))
$ErrorActionPreference = 'Stop'
$folder = (Resolve-Path -LiteralPath $AppDirectory).Path
if (-not ('ReviewDisplayContext' -as [type])) {
    Add-Type -TypeDefinition @'
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
public sealed class ReviewDisplayContext(string folder) : AssemblyLoadContext(true) {
    protected override Assembly Load(AssemblyName name) {
        if (name.Name.StartsWith("System.") || name.Name == "System" || name.Name == "netstandard") return null;
        string candidate = Path.Combine(folder, name.Name + ".dll");
        return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
    }
}
'@
}
$context = [ReviewDisplayContext]::new($folder)
$app = $context.LoadFromAssemblyPath((Join-Path $folder 'Video2Subtitle.App.dll'))
$core = $context.LoadFromAssemblyPath((Join-Path $folder 'Video2Subtitle.Core.dll'))
$failures = @()
try {
    $sample = $app.GetType('Video2Subtitle.App.ViewModels.SampleData').GetMethod('Editor').Invoke($null, $null)
    if ($sample.EditStartText -cne $sample.SelectedCue.StartText -or $sample.EditEndText -cne $sample.SelectedCue.EndText) {
        $failures += 'SampleInspectorUsesSelectedTimecodes'
    }
    $docType = $core.GetType('Video2Subtitle.Core.Editing.BibleDocument')
    $vmType = $app.GetType('Video2Subtitle.App.ViewModels.BibleViewModel')
    $vm = [Activator]::CreateInstance($vmType)
    $flags = [Reflection.BindingFlags]'NonPublic,Instance'
    foreach ($evidence in 'stamp', 'log', 'unknown') {
        $project = @{ Id='example'; VideoPath='example.mkv'; Stages=@{Analyze=@{Status=2;UpdatedUtc='2026-12-06T23:18:00+00:00'}} }
        $actual = [DateTimeOffset]::Parse('2026-12-06T22:23:00+00:00')
        if ($evidence -eq 'stamp') { $project.LastAnalysis = @{Time=$actual;Model='analysis-model'} }
        $data = @{Project=$project;Bible=@{Synopsis='概要';Tone='平和';Characters=@();Terms=@()};Cues=@();FileHash='file';CuesHash='cues'}
        if ($evidence -eq 'log') { $data.LastLoggedAnalysis = @{Time=$actual;Model='logged-model'} }
        $doc = [Text.Json.JsonSerializer]::Deserialize(($data | ConvertTo-Json -Depth 10), $docType)
        $vmType.GetField('document',$flags).SetValue($vm,$doc)
        $vmType.GetField('draft',$flags).SetValue($vm,$doc.Bible)
        [void]$vmType.GetMethod('RefreshInfo',$flags).Invoke($vm,$null)
        # 只显示生成模型，不显示时间；模型依次取分析记录、调用日志、项目路由
        $model = @{ stamp = 'analysis-model'; log = 'logged-model'; unknown = 'gemini-4-argon' }[$evidence]
        # 样例 bible 没有生成记录，会带「 · 已手动修改」后缀
        if (-not $vm.AnalyzedText.StartsWith("$model 生成") -or $vm.AnalyzedText -match '\d{2}:\d{2}') {
            $failures += "AnalysisDisplayShowsModelOnly($evidence)"
        }
    }
    if ($failures.Count) { throw ($failures -join ', ') }
    '通过 SampleInspectorUsesSelectedTimecodes、AnalysisDisplayShowsModelOnly'
} finally {
    $context.Unload()
}
