using CommunityToolkit.Mvvm.Input;
using Video2Subtitle.App.Controls;
using Video2Subtitle.Core.Audio;
using Video2Subtitle.Core.Editing;
using Video2Subtitle.Core.Export;
using Video2Subtitle.Core.Models;
using Video2Subtitle.Core.Settings;

namespace Video2Subtitle.App.ViewModels;

/// <summary>
/// 样例数据（V2S_DEMO=sample），用来检查界面效果，不读写任何项目。
/// 台词、时间、译文和术语表取自一集实际处理结果（含模型标出的识别错误），用于界面截图。
/// 设置 V2S_DEMO=empty 可查看空状态。
/// </summary>
internal static class SampleData
{
    private const long Duration = 1_420_062;

    public static ProjectViewModel Project()
    {
        var vm = new ProjectViewModel();
        vm.Recent.Add(new("Re Zero kara Hajimeru Isekai Seikatsu - 66", AppText.Get("ASSExported"), AppText.Get("Yesterday"), ""));
        vm.Recent.Add(new("Re Zero kara Hajimeru Isekai Seikatsu - 65", AppText.Get("InReviewCues"), AppText.Get("Dec"), ""));
        vm.Recent.Add(new("CS336 Lecture 7  Parallelism", AppText.Get("ASSAndSRTExported"), AppText.Get("Nov"), ""));
        if (Environment.GetEnvironmentVariable("V2S_DEMO") == "empty")
        {
            return vm;
        }

        vm.HasProject = true;
        vm.Title = "Re Zero kara Hajimeru Isekai Seikatsu - 67";
        vm.FilePath = @"D:\Videos\Re Zero kara Hajimeru Isekai Seikatsu - 67.mkv";
        vm.DurationText = "23:40";
        vm.VideoText = "1920 × 1080  23.976 fps";
        vm.AudioText = AppText.Get("JapaneseAACStereo");
        vm.StyleIndex = AssStyle.PresetIds.IndexOf("ass-serif");
        var style = AssStyle.Load("ass-serif");
        string fallback = style.FontFallbacks![0];
        vm.StyleFontsText = AppText.Format("SubtitleStyleFonts",
            string.Join(AppText.Get("SubtitleStyleFontSeparator"), fallback, style.JapaneseFonts![0]));
        vm.StyleFontNotesText = AppText.Format("SubtitleStyleFontFallback", style.FontName, fallback);
        vm.DurationMs = Duration;
        vm.Speech = [.. Speech(Duration)];
        vm.Transcribed = [new(0, Duration)];
        // 翻译按 4 段并行推进，每段各自从段首往后显影
        vm.Translated =
        [
            new(0, 262_000),
            new(355_000, 571_000),
            new(710_000, 902_000),
            new(1_065_000, 1_236_000),
        ];

        var rerun = new AsyncRelayCommand(() => Task.CompletedTask, () => false);
        vm.Stages.Add(new() { Index = 1, Stage = StageName.Extract, RerunCommand = rerun, Name = AppText.Get("ExtractAudio"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SampleExtractDuration") });
        vm.Stages.Add(new() { Index = 2, Stage = StageName.Vad, RerunCommand = rerun, Name = AppText.Get("DetectSpeech"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SegmentsSec") });
        vm.Stages.Add(new() { Index = 3, Stage = StageName.Transcribe, RerunCommand = rerun, IsRerunnable = true, Name = AppText.Get("Transcribe"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("ChunksSec") });
        vm.Stages.Add(new() { Index = 4, Stage = StageName.Segment, RerunCommand = rerun, IsRerunnable = true, Name = AppText.Get("Segment"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("Cues") });
        vm.Stages.Add(new() { Index = 5, Stage = StageName.Analyze, RerunCommand = rerun, IsRerunnable = true, Name = AppText.Get("Analyze"), State = StageVisualState.Done, Progress = 1, Detail = AppText.Get("SampleAnalysisCounts") });
        vm.Stages.Add(new() { Index = 6, Stage = StageName.Translate, RerunCommand = rerun, Name = AppText.Get("Translate"), State = StageVisualState.Running, Progress = 0.62, Detail = AppText.Get("Batches") });
        vm.Stages.Add(new() { Index = 7, Stage = StageName.Annotate, RerunCommand = rerun, Name = Video2Subtitle.Core.Workspace.WorkspaceProgress.Name(StageName.Annotate), State = StageVisualState.Skipped, Progress = 0, Detail = AppText.Get("AnnotationStageOff") });
        vm.Stages.Add(new() { Index = 8, Stage = StageName.Export, RerunCommand = rerun, Name = AppText.Get("Export"), State = StageVisualState.Pending, Progress = 0, Detail = "" });

        vm.AudioTracks = [AppText.Get("JapaneseAACStereo")];
        vm.SttModelText = "MAI-Transcribe 2.5";
        vm.LlmModelText = "Gemini 4 Argon";
        vm.AnalyzeModelText = "Gemini 4 Hydrogen";
        vm.ModelsDifferText = AppText.Format("CompletedStageModelDiffers", AppText.Get("Analyze"), "Gemini 4 Argon", "Gemini 4 Hydrogen")
            + Environment.NewLine + AppText.Get("RerunToReplaceCompletedResults");
        vm.IsRunning = true;
        vm.ElapsedText = "2:47";
        vm.CostText = "$0.31";
        return vm;
    }

    public static EditorViewModel Editor()
    {
        var vm = new EditorViewModel { DurationMs = Duration };
        vm.Speech = [.. Speech(vm.DurationMs)];

        vm.Translated = [new(0, vm.DurationMs)];
        // 第 67 话 16:01–17:42 的实际产出：MAI-Transcribe 2.5 识别、自动断句、gemini-4-argon 翻译。
        // Fix 是翻译时模型标出的疑似识别错误（「櫻井」应为「差ぐらい」等），问题提示与真实项目一样由 CueEditing 计算。
        (int Id, long Start, long End, string Ja, string Zh, string? Fix)[] lines =
        [
            (335, 961_809, 963_134, "考えていたんだ。", "我在想", null),
            (336, 966_569, 968_062, "忘れられることと、", "被遗忘", null),
            (337, 969_089, 970_089, "忘れること。", "和遗忘", null),
            (338, 971_389, 973_470, "どちらの方が辛いのだろうね。", "究竟哪一边更痛苦呢", null),
            (339, 974_689, 976_670, "そんなこと俺が知るかよ。", "那种事我哪知道啊", null),
            (340, 977_649, 979_925, "ふざけんな、浸ってんじゃねえ！", "少开玩笑了 别在那自怨自艾！", null),
            (341, 980_009, 981_865, "忘れるのも忘れられるのも、", "不管是遗忘还是被遗忘", null),
            (342, 981_949, 983_625, "どっちもクソくらいだ。", "全都去吃屎吧", "どっちもクソ喰らえだ。"),
            (343, 983_709, 986_398, "辛いことに順番なんかつけようとすんな。", "别试着给痛苦排什么先后顺序", null),
            (344, 987_063, 988_099, "スバル。", "昴", null),
            (345, 988_183, 990_779, "弱気な面してんじゃねえ。", "别摆出一副丧气脸", null),
            (346, 990_863, 992_510, "忘れたのか、ユリウス。", "你忘了吗 尤里乌斯", null),
            (347, 993_023, 995_659, "いや、忘れるな、ユリウス。", "不对 别忘了 尤里乌斯", null),
            (348, 995_743, 998_219, "お前の強さは俺の目が知ってる。", "你的强大 我的双目一清二楚", null),
            (349, 998_303, 999_934, "俺の恥が知ってる。", "我的耻辱也一清二楚", null),
            (350, 1_000_583, 1_002_430, "誰が忘れたとしてもだ。", "就算所有人都把你忘了也一样", null),
            (351, 1_002_943, 1_003_943, "お。", "噢…", null),
            (352, 1_006_743, 1_007_699, "あ？", "啊？", null),
            (353, 1_007_783, 1_009_239, "いや、君は", "没什么 你…", null),
            (354, 1_009_323, 1_011_070, "本当にとんでもない男だ。", "真是个不得了的男人", null),
            (355, 1_012_037, 1_013_950, "それを改めて実感して。", "我又一次深有体会", null),
            (356, 1_015_277, 1_017_438, "そうか、そうだな。", "原来是这样啊", null),
            (357, 1_018_437, 1_020_593, "何もかもに置き去りにされたわけでは", "我并没有被一切", null),
            (358, 1_020_677, 1_022_113, "なかったのだね。", "都抛在脑后啊", null),
            (359, 1_022_197, 1_023_273, "置いてけぼりっていう", "说什么抛在脑后", "置いてけぼりっていうか"),
            (360, 1_023_357, 1_024_953, "が、三馬身櫻井で", "明明是你领先我", "三馬身差ぐらいで"),
            (361, 1_025_037, 1_026_873, "お前の方が前だ。", "大概三个马身才对", null),
            (362, 1_026_957, 1_028_873, "三馬身で足りるだろうか。", "三个马身够吗？", null),
            (363, 1_028_957, 1_030_833, "ぶっ飛ばすぞ、お前！", "我揍飞你哦！", null),
            (364, 1_030_917, 1_032_073, "俺とベア子のペアなら", "现在我和贝蒂搭档", null),
            (365, 1_032_157, 1_034_110, "前と全然違うからな。", "跟以前可完全不一样了", null),
            (366, 1_045_130, 1_046_206, "ラム。", "拉姆", null),
            (367, 1_046_290, 1_048_326, "旅立ちの準備をしていたの。", "我在为她做启程的准备", null),
            (368, 1_048_410, 1_051_102, "着替えさせて、体を拭いてあげて。", "帮她换了衣服 擦了身子", null),
            (369, 1_052_370, 1_054_126, "鼻の下が伸びているわよ。", "人中都伸长了哦", null),
            (370, 1_054_210, 1_055_246, "いやらしい。", "真下流", null),
            (371, 1_055_330, 1_058_174, "コメントしづらいから黙ってたのにそれかよ。", "我怕不好接话才闭嘴的 结果你说这个", null),
            (372, 1_058_970, 1_060_766, "今度は死ぬかもしれないわよ。", "这次可能会死的哦", null),
            (373, 1_061_464, 1_062_782, "どうしてバルスが行くの？", "为什么巴鲁斯要去？", null),
        ];
        var timing = new SegmentationOptions();
        Cue? previous = null;
        foreach (var (id, start, end, ja, zh, fix) in lines)
        {
            var cue = new Cue { Id = id, StartMs = start, EndMs = end, Source = ja, Translation = zh, SourceFix = fix };
            vm.Cues.Add(new CueRowViewModel
            {
                Id = id, Index = id, StartMs = start, EndMs = end, Source = ja, Translation = zh, SourceFix = fix,
                Issue = CueEditing.Issue(CueEditing.Assess(cue, timing, true), previous, timing),
            });
            previous = cue;
        }

        vm.SelectedCue = vm.Cues.First(c => c.Id == 360);
        vm.EditStartText = vm.SelectedCue.StartText;
        vm.EditEndText = vm.SelectedCue.EndText;
        // 全集 494 条，按同样规则有 33 条带问题提示
        vm.CountText = EditorBuffer.CountText(494, 494, false);
        vm.IssueCountText = AppText.Format("Issues", 33);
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
        // 同一集全片分析的实际结果。概要和一条角色备注里各有一处模型笔误，已手动改正，对应「已手动修改」。
        var vm = new BibleViewModel
        {
            Synopsis = "水门都市的战斗结束后，尤里乌斯被“暴食”吞噬了名字而被众人遗忘，城中还有许多因“暴食”与“色欲”受害的人。为寻找拯救大家的方法，“安娜塔西亚”提议前往奥古利亚沙丘的普雷阿得斯监视塔向传说中的贤者夏乌拉求助。旅途中，昴识破现在的“安娜塔西亚”其实是她的狐狸围巾、人工精灵艾奇多娜（襟多娜），因无法回到本体而借用安娜塔西亚的身体，她想找贤者询问归还身体的方法。一行人途经梅札斯边境伯宅邸做准备，昴说服魔兽使梅丽同行以穿越沙丘，并向沉睡的雷姆立下誓言，将她一同带往贤者之塔。另一边，留在城里的加菲尔去探望失忆的生母，情绪激动落泪，并得知她为现在的儿女取名弗雷德与拉菲尔（源自弗雷德莉卡与加菲尔），在心中向母亲道谢后告别。",
            Tone = "奇幻冒险动画风格。对话兼具严肃的使命感、同伴间的互相打气与日常调侃。注意区分角色鲜明的口癖（如关西腔、句尾特色词、大小姐腔等），结尾加菲尔与母亲的戏份情感真挚催泪。",
            AnalyzedText = AppText.Get("GeneratedByGeminiArgonManuallyEdited"),
            IsDirty = true,
        };
        (string, string, string, string)[] characters =
        [
            ("スバル / 夏樹", "昴 / 菜月", "男", "全名菜月昴（原文夏樹为语音识别误写）。自称「俺」，语气直率口语化。称呼碧翠丝为「ベア子」（贝蒂），称人工精灵艾奇多娜为「エリドナ」（襟多娜）。"),
            ("エミリア", "爱蜜莉雅", "女", "自称「私」，性格温柔，说话常常拉长音或带小女孩般的词汇（如「物知りさん」「おねむの時間」）。"),
            ("ラインハルト", "莱茵哈鲁特", "男", "王国骑士。自称「僕」，说话礼貌稳重，尊称菲鲁特为「フェルト様」。"),
            ("ユリウス・ユークリウス", "尤里乌斯·尤克历乌斯", "男", "骑士，被暴食吞噬了名字但保留着自己的记忆。自称「私」，对昴称「スバル」「君」，对安娜塔西亚与梅札斯边境伯使用敬语。"),
            ("アナスタシア", "安娜塔西亚", "女", "自称「うち」，使用关西腔（～や、～やん、～へん），称呼昴为「夏樹くん」（菜月君）。目前意识沉睡，身体由人工精灵艾奇多娜代为操控并模仿其口气。"),
            ("エキドナ / エリドナ", "艾奇多娜 / 襟多娜", "未知", "人工精灵，本体是安娜塔西亚佩戴的狐狸围巾。被昴识破身份后恢复本来语气，自称「僕」，称安娜塔西亚为「アナ」（安娜），被昴称为「エリドナ」（襟多娜）。"),
            ("ベアトリス / ベティ / ベア子", "碧翠丝 / 贝蒂 / 贝蒂", "女", "人工精灵。自称「ベティ」（贝蒂），被昴昵称为「ベア子」（可译为贝蒂或碧翠丝），句尾有口癖「～かしら」「～のよ」。"),
            ("フレデリカ", "弗雷德莉卡", "女", "梅札斯宅邸女仆，加菲尔的姐姐。说话使用优雅敬语（～ですわ），称加菲尔为「ガーフ」，称奥托为「オットー様」。"),
            ("ペトラ", "佩特拉", "女", "梅札斯宅邸女仆。对昴说话较亲近，注意礼仪时会改用敬语。"),
            ("ロズワール / メイザース辺境伯", "罗兹瓦尔 / 梅札斯边境伯", "男", "自称「私」，说话带有独特的抑扬顿挫和拖长音。"),
            ("メイリー", "梅丽", "女", "魔兽使少女。自称「私」，说话带小恶魔般的大小姐腔（～わよ、～かしら），称魔兽为「魔獣ちゃんたち」（魔兽小可爱们）。"),
            ("ラム", "拉姆", "女", "雷姆的姐姐。毒舌冷淡，称呼昴为「バルス」（巴鲁斯）。"),
            ("レム", "雷姆", "女", "原文部分地方误作「霊夢」。被暴食吞噬了名字与记忆，处于沉睡状态。"),
            ("ガーフィール / ガーフ / ゴージャスタイガー", "加菲尔 / 加菲 / 华丽猛虎", "男", "自称「俺」，说话粗犷。在生母一家面前自称「ゴージャスタイガー」（华丽猛虎）。"),
            ("リーシア（ガーフィールの母）", "莉西亚（加菲尔的母亲）", "女", "失去了过去的记忆，现与丈夫葛雷克育有一儿一女。性格温柔坚强，使用敬语，称呼加菲尔为「ゴージャスタイガーさん」（华丽猛虎先生），在幻觉/安慰中称其「ガーフ」。"),
            ("ミミ", "蜜蜜", "女", "兽人少女，与加菲尔同行。自称「ミミ」，说话天真活泼，称加菲尔为「ガーフ」。"),
            ("フレド", "弗雷德", "男", "加菲尔同母异父的弟弟，名字源自弗雷德莉卡。"),
            ("ラフィール", "拉菲尔", "女", "加菲尔同母异父的妹妹，名字源自加菲尔（原文486行误作ラビール）。说话有些傲娇，称加菲尔为「ゴージャスタイガー」。"),
        ];
        foreach (var (s, tg, g, n) in characters)
        {
            vm.Characters.Add(new CharacterRow { Source = s, Target = tg, Gender = g, Notes = n });
        }

        (string, string, string)[] terms =
        [
            ("暴食", "暴食", "魔女教大罪司教之一，能吞噬他人的名字与记忆。"),
            ("色欲", "色欲", "魔女教大罪司教之一，能改变他人的外貌形态。"),
            ("大罪司教", "大罪司教", "魔女教干部。"),
            ("クルシ", "库珥修", "原文为クルシュ的语音识别偏差，被暴食吞噬了记忆的王选候补。"),
            ("フェリス", "菲莉丝", "王国骑士。"),
            ("賢者シャウラ", "贤者夏乌拉", "露格尼卡三英杰之一，隐居在监视塔中的传说贤者。"),
            ("神竜王国ルグニカ", "神龙王国露格尼卡", "故事所在的王国。"),
            ("三英傑", "三英杰", "指剑圣（原文误作賢聖）、神龙与贤者三者。"),
            ("アウグリア砂丘", "奥古利亚沙丘", "位于露格尼卡王国东端的魔兽巢穴。"),
            ("嫉妬の魔女", "嫉妒魔女", "被封印在监视塔附近的魔女。"),
            ("プレアデス監視塔", "普雷阿得斯监视塔", "位于奥古利亚沙丘、用来监视被封印的嫉妒魔女的塔，又称贤者之塔。"),
            ("賢人会", "贤人会", "露格尼卡王国的最高决策机构。"),
            ("プリステラ", "普利斯提拉", "水门都市。"),
            ("プリシラ・バーリエル", "普莉希拉·跋利耶尔", "王选候补之一。"),
            ("人工精霊", "人工精灵", "人造的精灵，如碧翠丝和狐狸围巾艾奇多娜。"),
            ("オド", "欧德", "生命力、灵魂的根源。"),
            ("ゲート", "门", "体内释放魔力的器官。"),
            ("魔女教", "魔女教", "崇拜嫉妒魔女的反派组织。"),
            ("権能", "权能", "大罪司教所使用的特殊能力。"),
            ("ギャレク", "葛雷克", "加菲尔母亲现在的丈夫。"),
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
        vm.Routes.Add(new LlmRouteRow { Purpose = AppText.Get("AnalysisAndNotes"), Description = AppText.Get("GenerateTheSynopsisCharactersAndGlossary"),
            ProviderIndex = SettingsViewModel.ProviderIndexFor(Video2Subtitle.Core.Settings.LlmProvider.OpenAiCompatible),
            Model = "qwen3:14b", EndpointModels = ["qwen3:14b"], ThinkingIndex = 4, InputPrice = "0", OutputPrice = "0" });
        vm.Routes.Add(new LlmRouteRow { Purpose = AppText.Get("Segment"), Description = AppText.Get("ChooseWhereToSplitCues"), Model = "google/gemini-3.5-flash-lite", ThinkingIndex = 0 });
        return vm;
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
