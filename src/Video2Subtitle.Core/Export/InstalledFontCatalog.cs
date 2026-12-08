using System.Collections.Frozen;
using System.Runtime.InteropServices;

namespace Video2Subtitle.Core.Export;

internal sealed class InstalledFontCatalog(IEnumerable<string>? names)
{
    private readonly FrozenSet<string>? installed = names?.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    private static readonly object gate = new();
    private static InstalledFontCatalog? cached;
    private static long expiresAt;

    internal bool IsInstalled(string name) => installed?.Contains(name) == true;

    internal static InstalledFontCatalog SystemFonts()
    {
        lock (gate)
        {
            if (cached != null && Environment.TickCount64 < expiresAt) return cached;
            cached = new(OperatingSystem.IsWindows() ? DirectWriteFonts.ReadNames() : null);
            expiresAt = Environment.TickCount64 + 30_000;
            return cached;
        }
    }
}

internal static unsafe partial class DirectWriteFonts
{
    private static readonly Guid factoryId = new("b859ee5a-d838-4b5b-a2e8-1adc7d93db48");

    private enum FontNameId { Win32Family = 11, FullName = 16, PostScript = 17 }

    internal static HashSet<string>? ReadNames()
    {
        nint factory = 0, collection = 0;
        try
        {
            var iid = factoryId;
            Check(DWriteCreateFactory(0, &iid, &factory));
            // IDWriteFactory::GetSystemFontCollection，立即检查新安装的字体。
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int, int>)Slot(factory, 3))(factory, &collection, 1));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(collection, 3))(collection);
            var getFamily = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(collection, 4);
            for (uint index = 0; index < count; index++)
            {
                nint family = 0;
                try
                {
                    Check(getFamily(collection, index, &family));
                    ReadFamily(family, names);
                }
                finally { Release(family); }
            }
            return names;
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return null;
        }
        finally
        {
            Release(collection);
            Release(factory);
        }
    }

    private static void ReadFamily(nint family, HashSet<string> names)
    {
        // IDWriteFontFamily 继承 IDWriteFontList，其 GetFontCount、GetFont 位于槽 4、5。
        uint count = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(family, 4))(family);
        var getFont = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Slot(family, 5);
        bool needFamilyNames = false;
        for (uint index = 0; index < count; index++)
        {
            nint font = 0;
            try
            {
                Check(getFont(family, index, &font));
                needFamilyNames |= !AddInformationalNames(font, FontNameId.Win32Family, names);
                AddInformationalNames(font, FontNameId.FullName, names);
                AddInformationalNames(font, FontNameId.PostScript, names);
            }
            finally { Release(font); }
        }
        if (!needFamilyNames) return;

        nint strings = 0;
        try
        {
            // IDWriteFontFamily::GetFamilyNames
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)Slot(family, 6))(family, &strings));
            AddNames(strings, names);
        }
        finally { Release(strings); }
    }

    private static bool AddInformationalNames(nint font, FontNameId id, HashSet<string> names)
    {
        nint strings = 0;
        int exists = 0;
        try
        {
            // IDWriteFont::GetInformationalStrings
            Check(((delegate* unmanaged[Stdcall]<nint, FontNameId, nint*, int*, int>)Slot(font, 9))(font, id, &strings, &exists));
            return exists != 0 && AddNames(strings, names);
        }
        finally { Release(strings); }
    }

    private static bool AddNames(nint strings, HashSet<string> names)
    {
        // IDWriteLocalizedStrings::GetCount、GetStringLength、GetString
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
