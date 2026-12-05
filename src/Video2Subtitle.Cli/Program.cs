using System.CommandLine;
using Video2Subtitle.Core.Diagnostics;

var mpv = new Option<string?>("--mpv") { Description = "指定 mpv 可执行文件路径" };
var doctor = new Command("doctor", "检查外部工具的路径、版本和 OR_API 状态") { mpv };
doctor.SetAction(async (result, cancellationToken) =>
{
    var report = await EnvironmentProbe.CheckAsync(result.GetValue(mpv), cancellationToken);
    foreach (var tool in report.Tools)
    {
        Console.WriteLine($"{tool.Name}：{tool.Path ?? "未找到"}（{tool.Version ?? tool.Error}）");
    }
    Console.WriteLine($"OR_API：{(report.IsApiKeySet ? "已设置" : "未设置")}");
});

var root = new RootCommand("Video2Subtitle 字幕工具") { doctor };
return await root.Parse(args).InvokeAsync();
