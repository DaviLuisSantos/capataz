using System.Diagnostics;
using System.Runtime.InteropServices;
using Capataz.Client.I18n;

namespace Capataz.Desktop;

/// <summary>
/// The tasks of the taskbar jump list (ICustomDestinationList). Each one starts the exe again with a flag.
/// Call from the UI (STA) thread.
/// </summary>
internal static class JumpList
{
    private static (string Title, string Argument)[] Tasks =>
    [
        (Texts.T("desktop.jumplist.newTask"), "--new-task"),
        (Texts.T("desktop.jumplist.focusNeeds"), "--focus-needs"),
        (Texts.T("desktop.jumplist.quit"), "--quit"),
    ];

    /// <summary>PKEY_Title: the text the jump list shows for a link.</summary>
    private static readonly PropertyKey TitleKey = new() { FormatId = new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), PropertyId = 2 };

    public static void Install(string exePath)
    {
        try
        {
            var list = Create<ICustomDestinationList>("77f10cf0-3db5-4966-b520-b7c54fd35ed6");
            var objectArray = new Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9");
            list.BeginList(out _, ref objectArray, out _);

            var tasks = Create<IObjectCollection>("2d3468c1-36a7-43b6-ac24-d3f02fd9607a");
            foreach (var (title, argument) in Tasks)
                tasks.AddObject(CreateLink(exePath, argument, title));

            list.AddUserTasks((IObjectArray)tasks);
            list.CommitList();
        }
        catch (Exception ex)
        {
            // The jump list is a shortcut only (it can be disabled by policy): the app goes on without it.
            Debug.WriteLine($"Jump list unavailable: {ex.Message}");
        }
    }

    private static IShellLinkW CreateLink(string exePath, string argument, string title)
    {
        var link = Create<IShellLinkW>("00021401-0000-0000-C000-000000000046");
        link.SetPath(exePath);
        link.SetArguments(argument);
        link.SetDescription(title);
        link.SetIconLocation(exePath, 0);

        var store = (IPropertyStore)link;
        var key = TitleKey;
        var value = new PropVariant { Type = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(title) };
        try
        {
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally
        {
            Marshal.FreeCoTaskMem(value.Pointer);
        }
        return link;
    }

    private static T Create<T>(string clsid) =>
        (T)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(clsid), throwOnError: true)!)!;

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Pointer;
        public IntPtr Unused;
    }

    // COM interfaces: methods must stay in vtable order, including the ones not called.

    [ComImport, Guid("6332debf-87b5-4670-90c0-5e57b408a49e"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string appId);
        void BeginList(out uint minSlots, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object removed);
        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);
        void AppendKnownCategory(int category);
        void AddUserTasks(IObjectArray tasks);
        void CommitList();
    }

    [ComImport, Guid("92CA9DCD-5622-4bba-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
    }

    [ComImport, Guid("5632b1a4-e38a-400a-928a-d4cd63230295"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectCollection
    {
        // IObjectArray
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object item);
        // IObjectCollection
        void AddObject([MarshalAs(UnmanagedType.IUnknown)] object item);
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath(IntPtr file, int length, IntPtr findData, uint flags);
        void GetIDList(out IntPtr idList);
        void SetIDList(IntPtr idList);
        void GetDescription(IntPtr name, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory(IntPtr directory, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments(IntPtr arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int showCommand);
        void SetShowCmd(int showCommand);
        void GetIconLocation(IntPtr iconPath, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr hwnd, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }
}
