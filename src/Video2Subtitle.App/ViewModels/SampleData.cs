using System.Text.Json;
using Video2Subtitle.App.Controls;

namespace Video2Subtitle.App.ViewModels;

/// <summary>
/// 设计期样例数据：在 codex 接入真实流水线之前，用来校验视觉效果。
/// 设置环境变量 V2S_DEMO=empty 可查看空状态。
/// </summary>
internal static class SampleData
{
    public static ProjectViewModel Project()
    {
        var vm = new ProjectViewModel();
        vm.Recent.Add(new("Re Zero kara Hajimeru Isekai Seikatsu - 66", "24:10  已导出 ASS", "昨天", ""));
        vm.Recent.Add(new("Re Zero kara Hajimeru Isekai Seikatsu - 65", "24:12  校对中  418 条", "12 月 3 日", ""));
        vm.Recent.Add(new("CS336 Lecture 7  Parallelism", "1:21:47  已导出 ASS、SRT", "11 月 28 日", ""));
        if (Environment.GetEnvironmentVariable("V2S_DEMO") == "empty")
        {
            return vm;
        }

        const long duration = 1_420_063;
        vm.HasProject = true;
        vm.Title = "Re Zero kara Hajimeru Isekai Seikatsu - 67";
        vm.FilePath = @"D:\Videos\Re Zero kara Hajimeru Isekai Seikatsu - 67.mkv";
        vm.DurationText = "23:40";
        vm.VideoText = "1920 × 1080  23.976 fps";
        vm.AudioText = "日语 AAC 立体声";
        vm.DurationMs = duration;
        if (LoadRealVad() is { } real)
        {
            (vm.Speech, vm.Density) = real;
        }
        else
        {
            vm.Speech = [.. Speech(duration)];
        }
        vm.Transcribed = [new(0, duration)];
        // 翻译按 4 段并行推进，每段各自从段首往后显影
        vm.Translated =
        [
            new(0, 262_000),
            new(355_000, 571_000),
            new(710_000, 902_000),
            new(1_065_000, 1_236_000),
        ];

        vm.Stages.Add(new() { Index = 1, Name = "抽取音频", State = StageVisualState.Done, Progress = 1, Detail = "0.9 秒" });
        vm.Stages.Add(new() { Index = 2, Name = "检测人声", State = StageVisualState.Done, Progress = 1, Detail = "514 段  4.0 秒" });
        vm.Stages.Add(new() { Index = 3, Name = "语音转文字", State = StageVisualState.Done, Progress = 1, Detail = "5 块  17 秒" });
        vm.Stages.Add(new() { Index = 4, Name = "断句", State = StageVisualState.Done, Progress = 1, Detail = "412 条" });
        vm.Stages.Add(new() { Index = 5, Name = "全片分析", State = StageVisualState.Done, Progress = 1, Detail = "角色 14  术语 23" });
        vm.Stages.Add(new() { Index = 6, Name = "翻译", State = StageVisualState.Running, Progress = 0.62, Detail = "10 / 16 批" });
        vm.Stages.Add(new() { Index = 7, Name = "导出", State = StageVisualState.Pending, Progress = 0, Detail = "" });

        vm.AudioTracks = ["日语 AAC 立体声"];
        vm.SttModelText = "MAI-Transcribe 2.5";
        vm.LlmModelText = "Gemini 4 Argon";
        vm.IsRunning = true;
        vm.ElapsedText = "2:47";
        vm.CostText = "$0.31";
        return vm;
    }

    public static EditorViewModel Editor()
    {
        var vm = new EditorViewModel { DurationMs = 1_420_063 };
        if (LoadRealVad() is { } real)
        {
            (vm.Speech, vm.Density) = real;
        }

        vm.Translated = [new(0, vm.DurationMs)];
        // 原文取自第 67 话 16:01–17:42 的实际识别结果（含一处识别错误「櫻井」），译文为样例
        (string Start, string End, string Ja, string Zh)[] lines =
        [
            ("16:01.97", "16:03.40", "考えていたんだ", "我一直在想"),
            ("16:03.70", "16:07.80", "忘れられることと 忘れること", "被遗忘 和遗忘"),
            ("16:08.30", "16:13.27", "どちらの方が辛いのだろうね", "哪一种更痛苦呢"),
            ("16:14.85", "16:16.40", "そんなこと俺が知るかよ", "我哪知道啊"),
            ("16:16.60", "16:18.90", "ふざけんな 浸ってんじゃねえ！", "别开玩笑了 少在那自我陶醉！"),
            ("16:19.20", "16:22.60", "忘れるのも忘れられるのも どっちもクソくらいだ", "遗忘和被遗忘 都去他妈的"),
            ("16:22.90", "16:26.16", "辛いことに順番なんかつけようとすんな", "痛苦哪有什么先后之分"),
            ("16:27.22", "16:28.20", "スバル", "昴"),
            ("16:28.34", "16:30.50", "弱気な面してんじゃねえ", "别摆出一副窝囊相"),
            ("16:30.80", "16:32.40", "忘れたのか ユリウス", "你忘了吗 尤里乌斯"),
            ("16:32.70", "16:34.60", "いや 忘れるな ユリウス", "不对 不准忘 尤里乌斯"),
            ("16:35.00", "16:38.10", "お前の強さは俺の目が知ってる", "你有多强 我亲眼见过"),
            ("16:38.30", "16:40.00", "俺の恥が知ってる", "我的耻辱也记得"),
            ("16:40.20", "16:42.24", "誰が忘れたとしてもだ", "就算所有人都忘了"),
            ("16:47.94", "16:51.20", "いや 君は本当にとんでもない男だ", "你真是个了不得的男人"),
            ("16:51.40", "16:53.60", "それを改めて実感して", "我又一次体会到了"),
            ("16:54.00", "16:56.20", "そうか そうだな", "是吗 也是啊"),
            ("16:56.50", "17:01.68", "何もかもに置き去りにされたわけではなかったのだね", "我并没有被一切抛下啊"),
            ("17:02.36", "17:04.20", "置いてけぼりっていうが", "你说被落下"),
            ("17:04.30", "17:06.48", "三馬身櫻井でお前の方が前だ", "可你领先我三个马身"),
            ("17:07.12", "17:08.78", "三馬身で足りるだろうか", "只领先三个马身吗"),
            ("17:09.12", "17:11.20", "ぶっ飛ばすぞ お前！", "小心我揍飞你！"),
            ("17:11.40", "17:13.81", "俺とベア子のペアなら前と全然違うからな", "我和贝子搭档 可跟以前完全不一样"),
            ("17:25.29", "17:26.30", "ラム", "拉姆"),
            ("17:26.45", "17:29.20", "旅立ちの準備をしていたの", "我在帮她做出发的准备"),
            ("17:29.40", "17:31.60", "着替えさせて 体を拭いてあげて", "帮她换衣服 擦身子"),
            ("17:32.00", "17:34.85", "鼻の下が伸びているわよ いやらしい", "你脸都笑歪了 真下流"),
            ("17:35.49", "17:37.87", "コメントしづらいから黙ってたのにそれかよ", "我不好评价才没吭声 你还说"),
            ("17:39.13", "17:40.90", "今度は死ぬかもしれないわよ", "这次可能会死哦"),
            ("17:41.00", "17:42.64", "どうしてバルスが行くの？", "为什么非得巴鲁斯去？"),
        ];
        var index = 211;
        foreach (var (start, end, ja, zh) in lines)
        {
            vm.Cues.Add(new CueRowViewModel { Index = index++, StartMs = ParseClock(start), EndMs = ParseClock(end), Source = ja, Translation = zh });
        }

        vm.Cues[19].Issue = "原文疑似识别错误";
        vm.Cues[19].SourceFix = "三馬身差でお前の方が前だ";
        vm.Cues[22].Issue = "读速 6.6 字/秒，译文 16 字超过 15 字";
        vm.Cues[5].Issue = "原文疑似识别错误";
        vm.Cues[5].SourceFix = "忘れるのも忘れられるのも どっちもクソくらえだ";
        vm.SelectedCue = vm.Cues[19];
        vm.CountText = "412 条";
        vm.IssueCountText = "7 条待处理";
        vm.IsMpvConnected = true;
        vm.MpvStatusText = "mpv 已连接";
        vm.SavedText = "已自动保存";
        return vm;
    }

    public static BibleViewModel Bible()
    {
        var vm = new BibleViewModel
        {
            Synopsis = "名字被「暴食」夺走后，尤里乌斯被所有人遗忘，只有昴还记得他。昴一边自嘲一边逼尤里乌斯振作，两人重新并肩。另一边，拉姆在为出发做准备，质问昴为什么非要亲自去。",
            Tone = "热血、直来直去的激励对白。昴说话粗鲁随意，尤里乌斯措辞文雅克制，拉姆毒舌。",
            AnalyzedText = "12 月 6 日 01:43 分析  Gemini 4 Argon",
            IsDirty = true,
        };
        (string, string, string, string)[] characters =
        [
            ("スバル", "昴", "男", "主角，对尤里乌斯直呼其名"),
            ("ユリウス", "尤里乌斯", "男", "骑士，说话文雅"),
            ("ベアトリス", "碧翠丝", "女", "昴叫她「ベア子」，译作「贝子」"),
            ("ラム", "拉姆", "女", "称昴为「巴鲁斯」"),
            ("エミリア", "爱蜜莉雅", "女", ""),
        ];
        foreach (var (s, tg, g, n) in characters)
        {
            vm.Characters.Add(new CharacterRow { Source = s, Target = tg, Gender = g, Notes = n });
        }

        (string, string, string)[] terms =
        [
            ("死に戻り", "死亡回归", "昴的能力"),
            ("暴食", "暴食", "大罪司教，会吃掉名字和记忆"),
            ("バルス", "巴鲁斯", "拉姆对昴的称呼"),
            ("馬身", "马身", "赛马用语，比喻领先的距离"),
        ];
        foreach (var (s, tg, n) in terms)
        {
            vm.Terms.Add(new TermRow { Source = s, Target = tg, Note = n });
        }

        return vm;
    }

    public static SettingsViewModel Settings()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var vm = new SettingsViewModel
        {
            OpenRouterKeyStatus = "已从环境变量 OR_API 读取",
            VertexCredentialsPath = @"D:\Keys\vertex-service-account.json",
            VertexCredentialsStatus = "服务账号有效",
            FfmpegStatus = "从 PATH 找到 ffmpeg 9.0.2",
            MpvPath = Path.Combine(local, "Programs", "mpv", "mpv.exe"),
            MpvStatus = "mpv v0.42.0-dev",
            ProjectsRoot = Path.Combine(local, "Video2Subtitle", "projects"),
        };
        vm.Routes.Add(new LlmRouteRow { Purpose = "翻译", Description = "逐批翻译台词", Model = "gemini-4-argon", ThinkingIndex = 2 });
        vm.Routes.Add(new LlmRouteRow { Purpose = "全片分析", Description = "生成剧情概要、角色和术语表", Model = "gemini-4-argon", ThinkingIndex = 2 });
        vm.Routes.Add(new LlmRouteRow { Purpose = "断句", Description = "在候选切点里挑选断句位置", Model = "gemini-3.5-flash-lite", ThinkingIndex = 0 });
        return vm;
    }

    private static long ParseClock(string text)
    {
        var parts = text.Split(':');
        return (long)((int.Parse(parts[0]) * 60 + double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)) * 1000);
    }

    /// <summary>如果本机跑过第 67 话的 v2s transcribe，就用它真实的 vad.json，片轴看起来就是这一集的指纹。</summary>
    private static (TimeRangeMs[] Speech, byte[] Density)? LoadRealVad()
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Video2Subtitle", "projects");
            var dir = Directory.Exists(root)
                ? Directory.EnumerateDirectories(root).FirstOrDefault(d => Path.GetFileName(d).Contains("Re Zero", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(d, "vad.json")))
                : null;
            if (dir is null)
            {
                return null;
            }

            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "vad.json")));
            var density = doc.RootElement.GetProperty("probabilities").GetBytesFromBase64();
            var speech = doc.RootElement.GetProperty("speech").EnumerateArray()
                .Select(s => new TimeRangeMs(s.GetProperty("startMs").GetInt64(), s.GetProperty("endMs").GetInt64()))
                .ToArray();
            return (speech, density);
        }
        catch (Exception ex) when (ex is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// 生成像一集动画的人声分布：对白段落之间穿插停顿，
    /// 开头的 OP、中段一场无对白的打斗、片尾 ED 基本没有人声。
    /// </summary>
    private static List<TimeRangeMs> Speech(long duration)
    {
        var rng = new Random(67);
        var list = new List<TimeRangeMs>();
        (long From, long To)[] quiet = [(88_000, 178_000), (742_000, 790_000), (1_318_000, duration)];
        long t = 4_000;
        while (t < duration)
        {
            var q = quiet.FirstOrDefault(r => t >= r.From && t < r.To);
            if (q != default)
            {
                t = q.To + rng.Next(500, 3_000);
                continue;
            }

            var len = rng.Next(900, 5_500);
            list.Add(new(t, Math.Min(duration, t + len)));
            // 偶尔出现长停顿，制造段落感
            t += len + (rng.NextDouble() < 0.12 ? rng.Next(4_000, 14_000) : rng.Next(200, 1_600));
        }

        return list;
    }
}
