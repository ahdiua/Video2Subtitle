using System.CommandLine;
using Video2Subtitle.Core.Settings;

internal sealed class TranslationModeOptions(string batchDescription, string realtimeDescription)
{
    internal Option<bool> Batch { get; } = new("--batch") { Description = batchDescription };
    internal Option<bool> Realtime { get; } = new("--realtime") { Description = realtimeDescription };
    internal Option<bool> FullContext { get; } = new("--full-context") { Description = "按顺序翻译，每批参考全片原文和之前的已定译文" };

    internal void AddTo(Command command)
    {
        command.Add(Batch);
        command.Add(Realtime);
        command.Add(FullContext);
        command.Validators.Add(result =>
        {
            try { AppSettings.TranslationModeOverride(result.GetValue(Batch), result.GetValue(Realtime), result.GetValue(FullContext)); }
            catch (ArgumentException ex) { result.AddError(ex.Message); }
        });
    }
}
