using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace Video2Subtitle.Core.Export;

internal sealed class InstalledFontCatalog(IEnumerable<string>? names, IEnumerable<string>? variableNames = null)
{
    private readonly FrozenSet<string>? installed = names?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private readonly FrozenSet<string>? variable = variableNames?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly object gate = new();
    private static InstalledFontCatalog? cached;
    private static long expiresAt;

    internal bool IsInstalled(string name) => installed?.Contains(name) == true;
    internal bool HasVariableFace(string name) => variable?.Contains(name) == true;
    internal bool IsVariable(string name) => HasVariableFace(name) && !IsInstalled(name);

    internal static InstalledFontCatalog SystemFonts()
    {
        lock (gate)
        {
            if (cached != null && Environment.TickCount64 < expiresAt) return cached;
            cached = OperatingSystem.IsWindows() ? DirectWriteFonts.ReadCatalog(AssStyle.PresetFontNames) : new(null);
            expiresAt = Environment.TickCount64 + 30_000;
            return cached;
        }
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
