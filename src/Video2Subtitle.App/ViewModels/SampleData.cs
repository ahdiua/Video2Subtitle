using Video2Subtitle.App.Controls;
using Video2Subtitle.Core.Audio;

namespace Video2Subtitle.App.ViewModels;

/// <summary>
/// 样例数据（V2S_DEMO=sample），用来检查界面效果，不读写任何项目。
/// 片名、台词和角色都是自编的。设置 V2S_DEMO=empty 可查看空状态。
/// </summary>
internal static class SampleData
{
    public static ProjectViewModel Project()
    {
        var vm = new ProjectViewModel();
        vm.Recent.Add(new("星屑郵便局 第 3 話", AppText.Get("ASSExported"), AppText.Get("Yesterday"), ""));
        vm.Recent.Add(new("星屑郵便局 第 2 話", AppText.Get("InReviewCues"), AppText.Get("Dec"), ""));
        vm.Recent.Add(new("机器学习系统 第 7 讲 并行训练", AppText.Get("ASSAndSRTExported"), AppText.Get("Nov"), ""));
        if (Environment.GetEnvironmentVariable("V2S_DEMO") == "empty")
        {
            return vm;
        }

        const long duration = 1_420_063;
        vm.HasProject = true;
        vm.Title = "星屑郵便局 第 4 話";
        vm.FilePath = @"D:\Videos\星屑郵便局 第 4 話.mkv";
        vm.DurationText = "23:40";
        vm.VideoText = "1920 × 1080  23.976 fps";
        vm.AudioText = AppText.Get("JapaneseAACStereo");
        vm.DurationMs = duration;
        vm.Speech = [.. Speech(duration)];
        vm.Transcribed = [new(0, duration)];
        // 翻译按 4 段并行推进，每段各自从段首往后显影
        vm.Translated =
        [
            new(0, 262_000),
            new(355_000, 571_000),
            new(710_000, 902_000),
            new(1_065_000, 1_236_000),
        ];

        vm.Stages.Add(new() { Index = 1, Name = AppText.Get("ExtractAudio"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SampleExtractDuration") });
        vm.Stages.Add(new() { Index = 2, Name = AppText.Get("DetectSpeech"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SegmentsSec") });
        vm.Stages.Add(new() { Index = 3, Name = AppText.Get("Transcribe"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("ChunksSec") });
        vm.Stages.Add(new() { Index = 4, Name = AppText.Get("Segment"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("Cues") });
        vm.Stages.Add(new() { Index = 5, Name = AppText.Get("Analyze"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SampleAnalysisCounts") });
        vm.Stages.Add(new() { Index = 6, Name = AppText.Get("Translate"), State = StageVisualState.Running, Progress = 0.62, Detail = AppText.Get("Batches") });
        vm.Stages.Add(new() { Index = 7, Name = AppText.Get("Export"), State = StageVisualState.Pending, Progress = 0, Detail = "" });

        vm.AudioTracks = [AppText.Get("JapaneseAACStereo")];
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
        vm.Speech = [.. Speech(vm.DurationMs)];

        vm.Translated = [new(0, vm.DurationMs)];
        // 自编台词，模拟识别结果：第 6、20 条各有一处同音误识别，译文按正确原文翻译
        (string Start, string End, string Ja, string Zh)[] lines =
        [
            ("16:01.97", "16:03.40", "アカリ まだ残ってたのか", "灯里 你还没走啊"),
            ("16:03.70", "16:07.80", "この手紙 宛先が書いてないんです", "这封信没写收件人"),
            ("16:08.30", "16:13.27", "消印は三年前 ずっと棚の奥にあったみたいで", "邮戳是三年前的 好像一直塞在架子最里面"),
            ("16:14.85", "16:16.40", "なら差出人に戻すだけだ", "那就退回给寄件人"),
            ("16:16.60", "16:18.90", "差出人も書いてないんですよ！", "寄件人也没写啊！"),
            ("16:19.20", "16:22.60", "じゃあ 明けて確かめるしかないな", "那只能拆开看看了"),
            ("16:22.90", "16:26.16", "だめです 人の手紙ですよ", "不行 那是别人的信"),
            ("16:27.22", "16:28.20", "ミナトさん", "湊前辈"),
            ("16:28.34", "16:30.50", "冗談だよ そんな顔するな", "开玩笑的 别那副表情"),
            ("16:30.80", "16:32.40", "でも 匂いがするんです", "可是 信上有股味道"),
            ("16:32.70", "16:34.60", "潮の匂い 港町の", "海潮的味道 港口小镇的"),
            ("16:35.00", "16:38.10", "この辺で港があるのは 北の灯台町だけだ", "这一带有港口的 只有北边的灯塔镇"),
            ("16:38.30", "16:40.00", "夜行便なら 朝には着きます", "坐夜班邮车 早上就到"),
            ("16:40.20", "16:42.24", "まさか 自分で届ける気か", "你该不会想亲自去送吧"),
            ("16:47.94", "16:51.20", "届かない手紙なんて 一通でも少ない方がいいです", "送不到的信 能少一封是一封"),
            ("16:51.40", "16:53.60", "局長に何て言うつもりだ", "你打算怎么跟局长交代"),
            ("16:54.00", "16:56.20", "もう聞いてるよ", "我已经听到了"),
            ("16:56.50", "17:01.68", "局長！ いつからそこにいたんですか", "局长！ 您什么时候来的"),
            ("17:02.36", "17:04.20", "最初からだ 夜食を取りに来ただけだがね", "一开始就在 我只是来拿夜宵"),
            ("17:04.30", "17:06.48", "三年分の送れは 一晩じゃ取り戻せんぞ", "迟了三年 可不是一晚上能补回来的"),
            ("17:07.12", "17:08.78", "今夜出せば 三年と一日です", "今晚寄出 也就三年零一天"),
            ("17:09.12", "17:11.20", "明日まで待てば 三年と二日です", "等到明天 就是三年零两天了"),
            ("17:11.40", "17:13.81", "屁理屈だけは一人前だな まったく誰に似たんだか", "歪理倒是一套一套的 真不知道跟谁学的"),
            ("17:25.29", "17:26.30", "ポポ", "波波"),
            ("17:26.45", "17:29.20", "灯台町までの地図 出してくれる？", "能把去灯塔镇的地图拿出来吗？"),
            ("17:29.40", "17:31.60", "夜行便は二十三時発だホー", "夜班邮车二十三点发车 呼"),
            ("17:32.00", "17:34.85", "遅れたら置いていくホー", "迟到了可不等你 呼"),
            ("17:35.49", "17:37.87", "ミナトさんも 一緒に来てくれるんですか", "湊前辈 也跟我一起去吗"),
            ("17:39.13", "17:40.90", "新人一人に 夜の峠は越えさせられないだろ", "总不能让新人一个人夜里翻山吧"),
            ("17:41.00", "17:42.64", "素直じゃないなあ", "真不坦率啊"),
        ];
        var index = 211;
        foreach (var (start, end, ja, zh) in lines)
        {
            vm.Cues.Add(new CueRowViewModel { Id = index, Index = index++, StartMs = ParseClock(start), EndMs = ParseClock(end), Source = ja, Translation = zh });
        }

        vm.Cues[19].Issue = AppText.Get("PossibleTranscriptionError");
        vm.Cues[19].SourceFix = "三年分の遅れは 一晩じゃ取り戻せんぞ";
        vm.Cues[22].Issue = AppText.Get("ReadingSpeedCharsSecTranslationLengthCharsLimit");
        vm.Cues[5].Issue = AppText.Get("PossibleTranscriptionError");
        vm.Cues[5].SourceFix = "じゃあ 開けて確かめるしかないな";
        vm.SelectedCue = vm.Cues[19];
        vm.EditStartText = vm.SelectedCue.StartText;
        vm.EditEndText = vm.SelectedCue.EndText;
        vm.CountText = AppText.Get("Cues");
        vm.IssueCountText = AppText.Get("IssueCount");
        vm.SavedText = AppText.Get("Autosaved");
        vm.InitializeDemoTimeline(WaveformData.FromCells(DemoCells(vm), new() { DurationMs = vm.DurationMs }));
        return vm;
    }

    private static IEnumerable<WaveformColumn> DemoCells(EditorViewModel vm)
    {
        int i = 0;
        var noise = new Random(4);
        for (long t = 0; t < vm.DurationMs; t += WaveformData.CellMs)
        {
            while (i < vm.Cues.Count && t >= vm.Cues[i].EndMs) i++;
            if (i == vm.Cues.Count || t < vm.Cues[i].StartMs) { yield return default; continue; }
            double syllable = Math.Abs(Math.Sin((t - vm.Cues[i].StartMs) / 94d));
            float peak = (float)((0.35 + i % 4 * .15) * syllable * (.55 + .45 * noise.NextDouble()));
            yield return new(peak, peak * .58f);
        }
    }

    public static BibleViewModel Bible()
    {
        var vm = new BibleViewModel
        {
            Synopsis = "星屑邮局的新人邮差灯里在架子深处发现一封三年前的信，既没写收件人也没写寄件人。她凭信上的海潮味断定它来自北边的灯塔镇，决定搭夜班邮车亲自送去。前辈湊嘴上反对，最后还是陪她出发，桐生局长也默许了。",
            Tone = "温和的日常奇幻。灯里认真固执，说话礼貌；湊嘴硬心软，语气随便；桐生局长慢条斯理；猫头鹰波波句尾带「ホー」。",
            AnalyzedText = AppText.Get("GeneratedByGeminiArgonManuallyEdited"),
            IsDirty = true,
        };
        (string, string, string, string)[] characters =
        [
            ("アカリ", "灯里", "女", "新人邮差，对湊用敬语，称他「ミナトさん」，译作「湊前辈」"),
            ("ミナト", "湊", "男", "前辈邮差，嘴硬，直呼灯里的名字"),
            ("キリュウ", "桐生", "男", "邮局局长，大家都叫他「局長」"),
            ("ポポ", "波波", "", "邮局的猫头鹰，句尾的「ホー」译作「呼」"),
            ("シオリ", "诗织", "女", "邮局窗口的职员"),
        ];
        foreach (var (s, tg, g, n) in characters)
        {
            vm.Characters.Add(new CharacterRow { Source = s, Target = tg, Gender = g, Notes = n });
        }

        (string, string, string)[] terms =
        [
            ("星屑郵便局", "星屑邮局", "故事的舞台"),
            ("夜行便", "夜班邮车", "夜里发车的邮政列车"),
            ("灯台町", "灯塔镇", "北边的港口小镇"),
            ("消印", "邮戳", ""),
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
            OpenRouterKeyStatus = AppText.Get("ReadFromTheORAPIEnvironmentVariable"),
            OpenAiBaseUrl = "http://localhost:11434/v1", OpenAiKeyRef = "", OpenAiKeyStatus = AppText.Get("AccessWithoutAnAPIKey"),
            OpenAiConnectionStatus = AppText.Get("ConnectedOneModelAvailable"),
            AiStudioKeyStatus = AppText.Get("ReadFromTheGEMINIAPIKEYEnvironmentVariable"),
            FfprobeStatus = AppText.Get("FoundFfprobeOnPATH"),
            ProjectsRootStatus = AppText.Get("TheProjectRootFolderIsWritable"),
            VertexCredentialsPath = @"D:\Keys\vertex-service-account.json",
            VertexCredentialsStatus = AppText.Get("ValidServiceAccount"),
            FfmpegStatus = AppText.Get("FoundFfmpegOnPATH"),
            MpvPath = Path.Combine(local, "Programs", "mpv", "mpv.exe"),
            MpvStatus = "mpv v0.42.0-dev",
            ProjectsRoot = Path.Combine(local, "Video2Subtitle", "projects"),
        };
        vm.Routes.Add(new LlmRouteRow { Purpose = AppText.Get("Translate"), Description = AppText.Get("TranslateDialogueInBatches"), Model = "google/gemini-4-argon", ThinkingIndex = 2 });
        vm.Routes.Add(new LlmRouteRow { Purpose = AppText.Get("Analyze"), Description = AppText.Get("GenerateTheSynopsisCharactersAndGlossary"),
            ProviderIndex = SettingsViewModel.ProviderIndexFor(Video2Subtitle.Core.Settings.LlmProvider.OpenAiCompatible),
            Model = "qwen3:14b", EndpointModels = ["qwen3:14b"], ThinkingIndex = 4, InputPrice = "0", OutputPrice = "0" });
        vm.Routes.Add(new LlmRouteRow { Purpose = AppText.Get("Segment"), Description = AppText.Get("ChooseWhereToSplitCues"), Model = "google/gemini-3.5-flash-lite", ThinkingIndex = 0 });
        return vm;
    }

    private static long ParseClock(string text)
    {
        var parts = text.Split(':');
        return (long)((int.Parse(parts[0]) * 60 + double.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture)) * 1000);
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
