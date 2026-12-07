namespace Video2Subtitle.Core.Projects;

public sealed class ProjectPaths(string directory)
{
    public const string ProjectFile = "project.json", AudioFile = "audio.flac", VadFile = "vad.json",
        SttFolder = "stt", TokensFile = "tokens.json", BibleFile = "bible.json",
        CuesFile = "cues.json", LlmFile = "llm.jsonl", LastOpenedFile = "last-opened";

    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public string Manifest => Path.Combine(DirectoryPath, ProjectFile);
    public string Audio => Path.Combine(DirectoryPath, AudioFile);
    public string Waveform => Path.Combine(DirectoryPath, "waveform.bin");
    public string Vad => Path.Combine(DirectoryPath, VadFile);
    public string Stt => Path.Combine(DirectoryPath, SttFolder);
    public string SttLog => Path.Combine(DirectoryPath, "stt.jsonl");
    public string Tokens => Path.Combine(DirectoryPath, TokensFile);
    public string Bible => Path.Combine(DirectoryPath, BibleFile);
    public string Cues => Path.Combine(DirectoryPath, CuesFile);
    public string Llm => Path.Combine(DirectoryPath, LlmFile);
    // 只用修改时间记录界面最后一次打开项目，不写清单，不影响锁和指纹
    public string LastOpened => Path.Combine(DirectoryPath, LastOpenedFile);
    public ProjectPaths Evaluation => new(Path.Combine(DirectoryPath, "evaluation"));
}
