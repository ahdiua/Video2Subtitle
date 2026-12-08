using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;

namespace Video2Subtitle.Core.Players;

// 原生事件中的指针只在下一次 wait_event 前有效，跨出这一层的值全部已复制。
internal enum MpvEventId { None, Shutdown, Log, EndFile = 7, FileLoaded = 8, PlaybackRestart = 21, Property = 22, QueueOverflow = 24 }
internal enum MpvFormat { String = 1, Flag = 3, Double = 5 }
internal readonly record struct MpvEvent(MpvEventId Id, string? Name = null, double Value = 0, string? Text = null);

internal interface IMpvClient : IDisposable
{
    void Option(string name, string value);
    void Initialize();
    void Observe(string name, MpvFormat format, ulong id);
    void Command(params string[] args);
    void Set(string name, string value);
    string Get(string name);
    MpvEvent Wait(double seconds);
    void Wakeup();
}

internal sealed class MpvNativeApi : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint VersionFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint CreateFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int InitFn(nint ctx);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ReleaseFn(nint ptr);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint ErrorFn(int error);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int WriteFn(nint ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int GetFn(nint ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format, out nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int CommandFn(nint ctx, [In] nint[] args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int ObserveFn(nint ctx, ulong id,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, MpvFormat format);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int LogFn(nint ctx, [MarshalAs(UnmanagedType.LPUTF8Str)] string level);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint WaitFn(nint ctx, double seconds);

    private static readonly MpvApiCache<MpvNativeApi> Cache = new(path => new(path));
    private readonly nint library;
    internal Version Version { get; }
    internal readonly CreateFn Create;
    internal readonly WriteFn Option, Set;
    internal readonly InitFn Initialize;
    internal readonly GetFn Get;
    internal readonly CommandFn Command;
    internal readonly ObserveFn Observe;
    internal readonly LogFn Log;
    internal readonly WaitFn Wait;
    internal readonly ErrorFn ErrorString;
    internal readonly ReleaseFn Destroy, Free, Wakeup;

    // libmpv 的 Win32 渲染模块会在主进程注册窗口类且不注销，卸载后重载会导致窗口初始化失败；
    // 用于播放的 DLL 句柄在进程内按路径常驻复用，直到进程退出由系统回收。
    internal static MpvNativeApi Acquire(string path) => Cache.Acquire(path);
    internal static bool TryGetCached(string path, [NotNullWhen(true)] out MpvNativeApi? api) => Cache.TryGet(path, out api);

    internal MpvNativeApi(string path)
    {
        library = NativeLibrary.Load(path, typeof(MpvNativeApi).Assembly,
            DllImportSearchPath.UseDllDirectoryForDependencies | DllImportSearchPath.SafeDirectories);
        try
        {
            Version = LibMpv.CheckVersion(Bind<VersionFn>("client_api_version")());
            Create = Bind<CreateFn>("create");
            Option = Bind<WriteFn>("set_option_string");
            Set = Bind<WriteFn>("set_property_string");
            Initialize = Bind<InitFn>("initialize");
            Get = Bind<GetFn>("get_property");
            Command = Bind<CommandFn>("command");
            Observe = Bind<ObserveFn>("observe_property");
            Log = Bind<LogFn>("request_log_messages");
            Wait = Bind<WaitFn>("wait_event");
            Wakeup = Bind<ReleaseFn>("wakeup");
            ErrorString = Bind<ErrorFn>("error_string");
            Destroy = Bind<ReleaseFn>("terminate_destroy");
            Free = Bind<ReleaseFn>("free");
        }
        catch { Dispose(); throw; }
    }

    private T Bind<T>(string name) where T : Delegate =>
        Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, "mpv_" + name));
    public void Dispose() => NativeLibrary.Free(library);
}

internal sealed class MpvApiCache<T>(Func<string, T> load) where T : class
{
    private readonly object sync = new();
    private readonly Dictionary<string, T> loaded = new(StringComparer.OrdinalIgnoreCase);

    internal T Acquire(string path)
    {
        string key = Path.GetFullPath(path);
        lock (sync)
        {
            if (loaded.TryGetValue(key, out var existing)) return existing;
            var created = load(key);
            loaded[key] = created;
            return created;
        }
    }

    internal bool TryGet(string path, [NotNullWhen(true)] out T? api)
    {
        string key = Path.GetFullPath(path);
        lock (sync) return loaded.TryGetValue(key, out api);
    }
}

internal sealed class MpvNativeClient : IMpvClient
{
    [StructLayout(LayoutKind.Sequential)] private struct Event { internal MpvEventId Id; internal int Error; internal ulong IdTag; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Property { internal nint Name; internal MpvFormat Format; internal nint Data; }
    [StructLayout(LayoutKind.Sequential)] private struct Log { internal nint Prefix, Level, Text; }
    private readonly MpvNativeApi api;
    private nint handle;

    internal MpvNativeClient(string path)
    {
        api = MpvNativeApi.Acquire(path);
        handle = api.Create();
        if (handle != 0) return;
        throw new IOException(Messages.CouldnTCreateTheLibmpvPlayer);
    }

    private static string Text(nint ptr) => Marshal.PtrToStringUTF8(ptr) ?? "";
    private void Check(int code, string action)
    {
        if (code < 0) throw new IOException(UiCulture.Format(Messages.LibmpvOperationFailed, action, Text(api.ErrorString(code)), code));
    }

    public void Option(string name, string value) => Check(api.Option(handle, name, value), UiCulture.Format(Messages.SetOption, name));
    public void Initialize()
    {
        Check(api.Log(handle, "warn"), Messages.SubscribeToLogs);
        Check(api.Initialize(handle), Messages.Initialize);
    }
    public void Observe(string name, MpvFormat format, ulong id) => Check(api.Observe(handle, id, name, format), UiCulture.Format(Messages.Observe, name));
    public void Set(string name, string value) => Check(api.Set(handle, name, value), UiCulture.Format(Messages.Set, name));
    public string Get(string name)
    {
        Check(api.Get(handle, name, MpvFormat.String, out var ptr), UiCulture.Format(Messages.Read, name));
        try { return Text(ptr); }
        finally { api.Free(ptr); }
    }
    public void Command(params string[] args)
    {
        var pointers = new nint[args.Length + 1];
        try
        {
            for (int i = 0; i < args.Length; ++i) pointers[i] = Marshal.StringToCoTaskMemUTF8(args[i]);
            Check(api.Command(handle, pointers), UiCulture.Format(Messages.Run, args[0]));
        }
        finally { foreach (var ptr in pointers) Marshal.FreeCoTaskMem(ptr); }
    }

    public void Wakeup() => api.Wakeup(handle);

    public MpvEvent Wait(double seconds)
    {
        var e = Marshal.PtrToStructure<Event>(api.Wait(handle, seconds));
        switch (e.Id)
        {
            case MpvEventId.Property:
                var prop = Marshal.PtrToStructure<Property>(e.Data);
                if (prop.Data == 0) return default;
                double value = prop.Format switch
                {
                    MpvFormat.Double => Marshal.PtrToStructure<double>(prop.Data),
                    MpvFormat.Flag => Marshal.ReadInt32(prop.Data),
                    _ => 0
                };
                return new(e.Id, Text(prop.Name), value);
            case MpvEventId.Log:
                var log = Marshal.PtrToStructure<Log>(e.Data);
                return new(e.Id, Text: $"[{Text(log.Prefix)}] {Text(log.Text).TrimEnd()}");
            case MpvEventId.EndFile:
                // mpv_event_end_file 的前两项为 reason 和 error。
                int error = Marshal.ReadInt32(e.Data, sizeof(int));
                return new(e.Id, Text: error < 0 ? Text(api.ErrorString(error)) : null);
            default:
                return new(e.Id);
        }
    }

    public void Dispose()
    {
        var current = Interlocked.Exchange(ref handle, 0);
        if (current != 0) api.Destroy(current);
    }
}
