using System.CommandLine;
using System.Globalization;
using System.Text;
using Video2Subtitle.Core.Llm;
using Video2Subtitle.Core.Media;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Pipeline;
using Video2Subtitle.Core.Projects;
using Video2Subtitle.Core.Segmentation;
using Video2Subtitle.Core.Settings;

internal static class SplitCommand
{
    internal const string BudgetNote = "并发在途请求和供应商实际计价可能使最终费用略超";
    internal static ProjectSegmentation Service(AppSettings s, IProgress<PipelineProgress>? logProgress = null) =>
        new(new ProjectStore(s, new MediaProbe(new(s), new ProcessRunner())), s) { LogProgress = logProgress };

    internal static Option<decimal?> MaxCostOption()
    {
        return new Option<decimal?>("--max-cost")
        {
            Description = $"本次模型调用费用软上限（美元），显式 0 禁止发送新请求。省略时沿用设置，设置为 0 表示不限。{BudgetNote}。Antigravity（agy）、Claude Code（claude）和 Codex 用订阅额度，不受此上限限制，0 也照常发送。Codex 还可能消耗 credits。",
            Arity = ArgumentArity.ExactlyOne,
            CustomParser = result =>
            {
                if (result.Tokens.Count == 1 && decimal.TryParse(result.Tokens[0].Value, NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var limit)) return limit;
                result.AddError("--max-cost 需要非负美元金额，例如 1.50");
                return null;
            }
        };
    }

    internal static Command Create()
    {
        var video = new Argument<string>("video");
        var preset = new Option<string?>("--preset");
        preset.AcceptOnlyFromAmong("anime", "lecture");
        var format = new Option<string>("--format") { DefaultValueFactory = _ => "ids" };
        format.AcceptOnlyFromAmong("ids", "pipe");
        var noLlm = new Option<bool>("--no-llm");
        var force = new Option<bool>("--force");
        var dump = new Option<bool>("--dump");
        var maxCost = MaxCostOption();
        var command = new Command("split", "按预切、模型建议和硬约束断句") { video, preset, format, noLlm, force, dump, maxCost };
        command.SetAction(async (r, ct) =>
        {
            var settings = await CliSettings.LoadAsync(ct);
            var service = Service(settings, new PipelineCommands.ConsoleStages(Console.Out));
            Preset? selected = r.GetValue(preset) is string p ? Enum.Parse<Preset>(p, true) : null;
            var result = await service.RunAsync(r.GetValue(video)!, selected, r.GetValue(noLlm),
                Enum.Parse<SplitFormat>(r.GetValue(format)!, true), r.GetValue(force), ct,
                budget: LlmCostBudget.FromLimits(r.GetValue(maxCost), settings.MaxCostPerRun));
            Console.WriteLine(result.Skipped ? "命中项目缓存。" : "断句完成。");
            if (r.GetValue(dump))
                foreach (var cue in result.Cues)
                    Console.WriteLine($"{TimeSpan.FromMilliseconds(cue.StartMs):hh\\:mm\\:ss\\.fff}–{TimeSpan.FromMilliseconds(cue.EndMs):hh\\:mm\\:ss\\.fff} {cue.Source}");
            var cues = result.Cues;
            Console.WriteLine($"共 {cues.Length} 条，超 16 字 {Long(cues, 16)}，超 24 字 {Long(cues, 24)}，超 7 秒 {cues.Count(c => c.EndMs - c.StartMs > 7000)}，过短 {cues.Count(c => c.EndMs - c.StartMs < 1000)}。");
        });
        return command;
    }
    internal static int Long(Cue[] cues, int limit) => cues.Count(c => c.Source.EnumerateRunes().Count() > limit);
}
