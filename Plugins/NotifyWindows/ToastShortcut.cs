using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SoulLink.Plugins.Notifications;

internal static class ToastShortcut
{
    private static readonly Guid ShellLinkId = new("00021401-0000-0000-C000-000000000046");
    private static readonly Guid AppUserModelFormatId = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    // A stub CLSID keeps notifications in Action Center without registering a COM server.
    private static readonly Guid ToastActivatorId = new("82643724-457F-4B7E-9668-2B3780F697AC");
    private static readonly PropertyKey AppIdProperty = new(AppUserModelFormatId, 5);
    private static readonly PropertyKey ActivatorProperty = new(AppUserModelFormatId, 26);
    private const ushort VtLpwstr = 31;
    private const ushort VtClsid = 72;
    private const uint SlgpRawPath = 4;
    private const int StgmReadWrite = 2;
    private const int ShcneCreate = 0x2;
    private const int ShcneUpdateItem = 0x2000;
    private const uint ShcnfPathWithFlush = 0x1005;

    public static string Ensure(string executable)
    {
        var name = Path.GetFileNameWithoutExtension(executable);
        var appId = $"SoulLink.{name}.Notifications";
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.Create);
        if (programs.Length == 0)
            throw new InvalidOperationException("找不到当前用户的 Windows 开始菜单。");

        var shortcut = Path.Combine(programs, $"{name} 通知.lnk");
        if (SaveShortcut(shortcut, executable, appId) is int change)
            SHChangeNotify(change, ShcnfPathWithFlush, shortcut, IntPtr.Zero);
        return appId;
    }

    private static int? SaveShortcut(string shortcut, string executable, string appId)
    {
        var instance = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkId, throwOnError: true)!)!;
        try
        {
            var link = (IShellLink)instance;
            var persist = (IPersistFile)instance;
            var properties = (IPropertyStore)instance;
            var exists = File.Exists(shortcut);
            if (exists)
            {
                persist.Load(shortcut, StgmReadWrite);
                var target = new StringBuilder(32768);
                link.GetPath(target, target.Capacity, IntPtr.Zero, SlgpRawPath);
                if (string.Equals(target.ToString(), executable, StringComparison.OrdinalIgnoreCase) &&
                    HasToastProperties(properties, appId))
                    return null;
            }

            link.SetPath(executable);
            link.SetArguments("");
            SetProperty(properties, AppIdProperty, VtLpwstr, Marshal.StringToCoTaskMemUni(appId));
            var activator = Marshal.AllocCoTaskMem(Marshal.SizeOf<Guid>());
            Marshal.StructureToPtr(ToastActivatorId, activator, false);
            SetProperty(properties, ActivatorProperty, VtClsid, activator);
            properties.Commit();
            persist.Save(shortcut, true);
            return exists ? ShcneUpdateItem : ShcneCreate;
        }
        finally
        {
            Marshal.FinalReleaseComObject(instance);
        }
    }

    private static bool HasToastProperties(IPropertyStore properties, string appId)
    {
        properties.GetValue(in AppIdProperty, out var id);
        try
        {
            if (id.Type != VtLpwstr || Marshal.PtrToStringUni(id.Value) != appId)
                return false;
        }
        finally
        {
            PropVariantClear(ref id);
        }

        properties.GetValue(in ActivatorProperty, out var activator);
        try
        {
            return activator.Type == VtClsid && activator.Value != IntPtr.Zero &&
                Marshal.PtrToStructure<Guid>(activator.Value) == ToastActivatorId;
        }
        finally
        {
            PropVariantClear(ref activator);
        }
    }

    private static void SetProperty(IPropertyStore properties, PropertyKey key, ushort type, IntPtr value)
    {
        try
        {
            var variant = new PropertyValue { Type = type, Value = value };
            properties.SetValue(in key, in variant);
        }
        finally
        {
            Marshal.FreeCoTaskMem(value);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private readonly struct PropertyKey(Guid format, uint id)
    {
        public readonly Guid Format = format;
        public readonly uint Id = id;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropertyValue
    {
        [FieldOffset(0)] public ushort Type;
        [FieldOffset(8)] public IntPtr Value;
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(in PropertyKey key, out PropertyValue value);
        void SetValue(in PropertyKey key, in PropertyValue value);
        void Commit();
    }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLink
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, IntPtr data, uint flags);
        // Only the methods used here are called. The other entries preserve the IShellLinkW vtable order.
        void GetIDList();
        void SetIDList();
        void GetDescription();
        void SetDescription();
        void GetWorkingDirectory();
        void SetWorkingDirectory();
        void GetArguments();
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey();
        void SetHotkey();
        void GetShowCmd();
        void SetShowCmd();
        void GetIconLocation();
        void SetIconLocation();
        void SetRelativePath();
        void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropertyValue value);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern void SHChangeNotify(int change, uint flags, string path, IntPtr item2);
}
