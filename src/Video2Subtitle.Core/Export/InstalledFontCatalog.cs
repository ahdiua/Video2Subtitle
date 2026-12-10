using System.Collections.Frozen;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace Video2Subtitle.Core.Export;

internal sealed class InstalledFontCatalog(IEnumerable<string>? names, IEnumerable<string>? variableNames = null)
{
    private readonly FrozenSet<string>? installed = names?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private readonly FrozenSet<string>? variable = variableNames?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly object gate = new();
    private static InstalledFontCatalog? cached;
    private static long expiresAt;

    // 是否真的查到了本机字体；查不到（没有 DirectWrite 或 fontconfig）时一律按“未安装”处理，但不该据此提示用户。
    internal bool Known => installed != null;
    internal bool IsInstalled(string name) => installed?.Contains(name) == true;
    internal bool HasVariableFace(string name) => variable?.Contains(name) == true;
    internal bool IsVariable(string name) => HasVariableFace(name) && !IsInstalled(name);

    internal static InstalledFontCatalog SystemFonts()
    {
        lock (gate)
        {
            if (cached != null && Environment.TickCount64 < expiresAt) return cached;
            cached = OperatingSystem.IsWindows()
                ? DirectWriteFonts.ReadCatalog(AssStyle.PresetFontNames)
                : FontConfigFonts.ReadCatalog(AssStyle.PresetFontNames);
            expiresAt = Environment.TickCount64 + 30_000;
            return cached;
        }
    }
}

// Linux（以及装了 fontconfig 的 macOS）：libass 在 Linux 上经 fontconfig 找字体，名称口径同为家族名、全名和 PostScript 名。
internal static class FontConfigFonts
{
    // 每个字形先逐行列出名称（N），再以一行 F 结束：variable、namedinstance 两个标记和字体文件。
    internal const string Format =
        "%{[]family{N\t%{family}\n}}%{[]fullname{N\t%{fullname}\n}}%{[]postscriptname{N\t%{postscriptname}\n}}" +
        "F\t%{variable}\t%{namedinstance}\t%{file}\n";

    internal static InstalledFontCatalog ReadCatalog(IReadOnlySet<string> namesToCheck) =>
        Run() is { } output ? Parse(output, namesToCheck) : new(null);

    internal static InstalledFontCatalog Parse(string output, IReadOnlySet<string> namesToCheck)
    {
        var faces = new List<(List<string> Names, string File)>();
        var variableFiles = new HashSet<string>(StringComparer.Ordinal);
        var names = new List<string>();
        foreach (string line in output.Split('\n'))
        {
            if (line.StartsWith("N\t", StringComparison.Ordinal))
            {
                if (namesToCheck.Contains(line[2..])) names.Add(line[2..]);
            }
            else if (line.StartsWith("F\t", StringComparison.Ordinal))
            {
                string[] fields = line.Split('\t', 4);
                string file = fields.Length > 3 ? fields[3] : "";
                // 可变字体文件除了整体（variable）和各命名实例（namedinstance），还会列出一个两项都为 False 的默认实例，
                // 所以按文件整体判定，与 Windows 上按 fvar 表判定一致。
                if (fields.Length > 2 && (fields[1] == "True" || fields[2] == "True")) variableFiles.Add(file);
                faces.Add((names, file));
                names = [];
            }
        }
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var variable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (faceNames, file) in faces)
            (variableFiles.Contains(file) ? variable : installed).UnionWith(faceNames);
        return new(installed, variable);
    }

    // 没有 fc-list、执行失败或超时都返回 null，表示查不到。
    private static string? Run()
    {
        using var process = new Process();
        process.StartInfo = new("fc-list")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        process.StartInfo.ArgumentList.Add("--format");
        process.StartInfo.ArgumentList.Add(Format);
        process.ErrorDataReceived += static (_, _) => { };
        try
        {
            process.Start();
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEndAsync();
            if (output.Wait(TimeSpan.FromSeconds(10)) && process.WaitForExit(TimeSpan.FromSeconds(2)))
                return process.ExitCode == 0 ? output.Result : null;
            process.Kill(entireProcessTree: true);
            return null;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or AggregateException) { return null; }
    }
}

internal static unsafe partial class DirectWriteFonts
{
    private static readonly Guid factoryId = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");
    private const uint FvarTag = 0x72617666; // DWRITE_MAKE_OPENTYPE_TAG('f', 'v', 'a', 'r')

    private enum FontNameId { Win32Family = 11, FullName = 16, PostScript = 17 }

    internal static InstalledFontCatalog ReadCatalog(IReadOnlySet<string> namesToCheck)
    {
        nint factory = 0, collection = 0;
        try
        {
            var iid = factoryId;
            Check(DWriteCreateFactory(0, &iid, &factory));
            // dwrite.h 中以下槽位从 0 起算，IUnknown 占 0–2。GetSystemFontCollection 在槽 3。
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Slot(factory, 3))(factory, &collection, 1));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var variableNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // IDWriteFontCollection::GetFontFamilyCount、GetFontFamily 位于槽 3、4。
            uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(collection, 3))(collection);
            var getFamily = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4);
            for (uint index = 0; index < count; index++)
            {
                nint family = 0;
                try
                {
                    Check(getFamily(collection, index, &family));
                    ReadFamily(family, namesToCheck, names, variableNames);
                }
                finally { Release(family); }
            }
            return new(names, variableNames);
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return new(null);
        }
        finally
        {
            Release(collection);
            Release(factory);
        }
    }

    private static void ReadFamily(nint family, IReadOnlySet<string> namesToCheck, HashSet<string> names, HashSet<string> variableNames)
    {
        // IDWriteFontFamily 继承 IDWriteFontList，其 GetFontCount、GetFont 位于槽 4、5。
        uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(family, 4))(family);
        var getFont = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(family, 5);
        var fontNames = new List<string>();
        List<string>? familyNames = null;
        for (uint index = 0; index < count; index++)
        {
            nint font = 0;
            try
            {
                Check(getFont(family, index, &font));
                fontNames.Clear();
                if (!AddInformationalNames(font, FontNameId.Win32Family, fontNames))
                    fontNames.AddRange(familyNames ??= ReadFamilyNames(family));
                AddInformationalNames(font, FontNameId.FullName, fontNames);
                AddInformationalNames(font, FontNameId.PostScript, fontNames);
                var destination = namesToCheck.Overlaps(fontNames) && HasVariationTable(font) ? variableNames : names;
                destination.UnionWith(fontNames);
            }
            finally { Release(font); }
        }
    }

    private static bool HasVariationTable(nint font)
    {
        nint face = 0;
        try
        {
            // IDWriteFont::CreateFontFace 在槽 13，紧随槽 12 的 HasCharacter。
            var createFontFace = (delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(font, 13);
            if (createFontFace(font, &face) < 0 || face == 0) return false;

            // IDWriteFontFace::TryGetFontTable 和 ReleaseFontTable 在槽 12、13，紧随槽 11 的 GetGlyphIndices。
            var tryGetFontTable = (delegate* unmanaged[Stdcall]<nint, uint, nint*, uint*, nint*, int*, int>)Slot(face, 12);
            nint data = 0, context = 0;
            uint size = 0;
            int exists = 0;
            if (tryGetFontTable(face, FvarTag, &data, &size, &context, &exists) < 0 || exists == 0) return false;
            // 表存在时，即使 DirectWrite 返回空上下文也须归还。
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)Slot(face, 13))(face, context);
            return true;
        }
        finally { Release(face); }
    }

    private static List<string> ReadFamilyNames(nint family)
    {
        var names = new List<string>();
        nint strings = 0;
        try
        {
            // IDWriteFontFamily::GetFamilyNames 在槽 6。
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(family, 6))(family, &strings));
            AddNames(strings, names);
            return names;
        }
        finally { Release(strings); }
    }

    private static bool AddInformationalNames(nint font, FontNameId id, List<string> names)
    {
        nint strings = 0;
        int exists = 0;
        try
        {
            // IDWriteFont::GetInformationalStrings 在槽 9。
            Check(((delegate* unmanaged[Stdcall]<nint, FontNameId, nint*, int*, int>)Slot(font, 9))(font, id, &strings, &exists));
            return exists != 0 && AddNames(strings, names);
        }
        finally { Release(strings); }
    }

    private static bool AddNames(nint strings, List<string> names)
    {
        // IDWriteLocalizedStrings::GetCount、GetStringLength、GetString 位于槽 3、7、8。
        uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(strings, 3))(strings);
        var getLength = (delegate* unmanaged[Stdcall]<nint, uint, uint*, int>)Slot(strings, 7);
        var getString = (delegate* unmanaged[Stdcall]<nint, uint, char*, uint, int>)Slot(strings, 8);
        bool found = false;
        for (uint index = 0; index < count; index++)
        {
            uint length;
            Check(getLength(strings, index, &length));
            if (length == 0) continue;
            var buffer = new char[length + 1];
            fixed (char* chars = buffer)
                Check(getString(strings, index, chars, length + 1));
            names.Add(new string(buffer, 0, (int)length));
            found = true;
        }
        return found;
    }

    private static nint Slot(nint instance, int index) => (*(nint**)instance)[index];

    private static void Release(nint instance)
    {
        // IUnknown::Release 在槽 2。
        if (instance != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(instance, 2))(instance);
    }

    private static void Check(int result)
    {
        if (result < 0) throw new COMException(null, result);
    }

    [LibraryImport("dwrite.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int DWriteCreateFactory(uint factoryType, Guid* iid, nint* factory);
}
