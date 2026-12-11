using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class OrdinaryDesktopToken
{
    private const int TokenGroups = 2, TokenPrivileges = 3, TokenSessionId = 12, TokenElevation = 20, TokenIntegrityLevel = 25;
    private const uint QueryProcess = 0x1000, DuplicateAndQueryToken = 0x0002 | 0x0008;
    private static readonly string[] AdminGroups =
    {
        "S-1-5-32-544", "S-1-5-32-547", "S-1-5-32-548", "S-1-5-32-549", "S-1-5-32-550", "S-1-5-32-551", "S-1-5-114"
    };

    internal static SafeAccessTokenHandle OpenCurrentRestrictedToken(SecurityIdentifier expectedUser, int sessionId)
    {
        const string unavailable = "无法取得当前会话账号的普通权限令牌。";
        const uint launchAccess = 0x008B; // TOKEN_ADJUST_DEFAULT | TOKEN_ASSIGN_PRIMARY | TOKEN_DUPLICATE | TOKEN_QUERY
        using var current = OpenProcess(QueryProcess, false, (uint)Environment.ProcessId);
        if (current.IsInvalid || !OpenProcessToken(current, launchAccess, out var caller))
            throw new UnauthorizedAccessException(unavailable);
        using (caller)
        {
            if (!MatchesToken(caller, expectedUser, sessionId))
                throw new UnauthorizedAccessException(unavailable);
            // Restricting the caller's own token permits direct CreateProcessAsUser without SeAssignPrimaryTokenPrivilege.
            var restricted = CreateOrdinaryToken(caller, restrictCallerDirectly: true);
            if (IsOrdinaryToken(restricted) && HasOnlyTraversePrivilege(restricted)) return restricted;
            restricted.Dispose();
            throw new UnauthorizedAccessException(unavailable);
        }
    }

    internal static bool MatchesToken(SafeAccessTokenHandle token, SecurityIdentifier user, int sessionId)
    {
        if (!GetTokenInformation(token, TokenSessionId, out int actual, sizeof(int), out _) || actual != sessionId)
            return false;
        using var identity = new WindowsIdentity(token.DangerousGetHandle());
        return identity.User == user && !identity.IsSystem;
    }

    internal static bool IsOrdinaryToken(SafeAccessTokenHandle token)
    {
        if (!GetTokenInformation(token, TokenElevation, out int elevated, sizeof(int), out _) || elevated != 0)
            return false;
        return WithTokenBuffer(token, TokenIntegrityLevel, (buffer, length) =>
        {
            string label = new SecurityIdentifier(Marshal.ReadIntPtr(buffer)).Value;
            return uint.TryParse(label.AsSpan(label.LastIndexOf('-') + 1), out uint integrity) && integrity <= 0x2000;
        }) && WithTokenBuffer(token, TokenGroups, (buffer, length) =>
        {
            const uint denyOnly = 0x10;
            int count = Marshal.ReadInt32(buffer), size = Marshal.SizeOf<SidAndAttributes>(), offset = IntPtr.Size;
            if (count < 0 || count > (length - offset) / size) return false;
            for (int i = 0; i < count; i++, offset += size)
            {
                var group = Marshal.PtrToStructure<SidAndAttributes>(IntPtr.Add(buffer, offset));
                if (IsAdministrativeGroup(new SecurityIdentifier(group.Sid)) && (group.Attributes & denyOnly) == 0)
                    return false;
            }
            return true;
        });
    }

    private static bool IsAdministrativeGroup(SecurityIdentifier group)
    {
        string sid = group.Value;
        if (Array.IndexOf(AdminGroups, sid) >= 0) return true;
        return group.IsAccountSid() && sid[(sid.LastIndexOf('-') + 1)..] is "512" or "518" or "519" or "520" or "526" or "527";
    }

    internal static bool HasOnlyTraversePrivilege(SafeAccessTokenHandle token)
    {
        if (!LookupPrivilegeValueW(null, "SeChangeNotifyPrivilege", out long traverse)) return false;
        return WithTokenBuffer(token, TokenPrivileges, (buffer, length) =>
        {
            int count = Marshal.ReadInt32(buffer);
            if (count < 0 || count > (length - sizeof(int)) / 12) return false;
            for (int i = 0; i < count; i++)
                if (Marshal.ReadInt64(buffer, sizeof(int) + i * 12) != traverse) return false;
            return true;
        });
    }

    internal static SafeAccessTokenHandle CreateOrdinaryToken(SafeAccessTokenHandle original,
        bool restrictCallerDirectly = false)
    {
        const string unavailable = "无法限制当前桌面账号的管理员权限，已取消文件拖放。";
        const int securityImpersonation = 2, tokenPrimary = 1;
        const uint adjustDefault = 0x80, mandatoryIntegrity = 0x20, luaTokenWithoutPrivileges = 0x4 | 0x1;
        SafeAccessTokenHandle? duplicate = null;
        if (!restrictCallerDirectly && !DuplicateTokenEx(original, DuplicateAndQueryToken | adjustDefault, IntPtr.Zero,
            securityImpersonation, tokenPrimary, out duplicate))
            throw new UnauthorizedAccessException(unavailable);
        using (duplicate)
        {
            var adjustable = duplicate ?? original;
            var toDisable = new List<SecurityIdentifier>();
            if (!WithTokenBuffer(adjustable, TokenGroups, (buffer, length) =>
            {
                int count = Marshal.ReadInt32(buffer), size = Marshal.SizeOf<SidAndAttributes>(), offset = IntPtr.Size;
                if (count < 0 || count > (length - offset) / size) return false;
                for (int i = 0; i < count; i++, offset += size)
                {
                    var group = new SecurityIdentifier(Marshal.ReadIntPtr(buffer, offset));
                    if (IsAdministrativeGroup(group)) toDisable.Add(group);
                }
                return true;
            }))
                throw new UnauthorizedAccessException(unavailable);

            int entrySize = Marshal.SizeOf<SidAndAttributes>();
            int sidBytes = toDisable.Count * entrySize;
            foreach (var sid in toDisable) sidBytes += sid.BinaryLength;
            IntPtr sids = Marshal.AllocHGlobal(sidBytes);
            try
            {
                int sidOffset = toDisable.Count * entrySize;
                for (int i = 0; i < toDisable.Count; i++)
                {
                    IntPtr pointer = IntPtr.Add(sids, sidOffset);
                    CopySid(toDisable[i], pointer);
                    Marshal.StructureToPtr(new SidAndAttributes { Sid = pointer }, IntPtr.Add(sids, i * entrySize), false);
                    sidOffset += toDisable[i].BinaryLength;
                }
                if (!CreateRestrictedToken(adjustable, luaTokenWithoutPrivileges, toDisable.Count, sids,
                    0, IntPtr.Zero, 0, IntPtr.Zero, out var restricted))
                    throw new UnauthorizedAccessException(unavailable);
                try
                {
                    var medium = new SecurityIdentifier("S-1-16-8192");
                    int labelBytes = entrySize + medium.BinaryLength;
                    IntPtr label = Marshal.AllocHGlobal(labelBytes);
                    try
                    {
                        IntPtr sid = IntPtr.Add(label, entrySize);
                        CopySid(medium, sid);
                        Marshal.StructureToPtr(new SidAndAttributes { Sid = sid, Attributes = mandatoryIntegrity }, label, false);
                        if (!SetTokenInformation(restricted, TokenIntegrityLevel, label, labelBytes))
                            throw new UnauthorizedAccessException(unavailable);
                    }
                    finally { Marshal.FreeHGlobal(label); }
                    return restricted;
                }
                catch
                {
                    restricted.Dispose();
                    throw;
                }
            }
            finally { Marshal.FreeHGlobal(sids); }
        }
    }

    internal static bool WithTokenBuffer(SafeAccessTokenHandle token, int informationClass, Func<IntPtr, int, bool> verify)
    {
        GetTokenInformationBuffer(token, informationClass, IntPtr.Zero, 0, out int required);
        if (required < sizeof(int) || required > 1024 * 1024) return false;
        IntPtr buffer = Marshal.AllocHGlobal(required);
        try
        {
            return GetTokenInformationBuffer(token, informationClass, buffer, required, out int written) &&
                written >= sizeof(int) && written <= required && verify(buffer, written);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void CopySid(SecurityIdentifier sid, IntPtr destination)
    {
        byte[] bytes = new byte[sid.BinaryLength];
        sid.GetBinaryForm(bytes, 0);
        Marshal.Copy(bytes, 0, destination, bytes.Length);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SidAndAttributes
    {
        public IntPtr Sid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint desiredAccess, bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int kind, out int value, int length,
        out int returned);

    [DllImport("advapi32.dll", SetLastError = true, EntryPoint = "GetTokenInformation")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformationBuffer(SafeAccessTokenHandle token, int kind, IntPtr buffer, int length,
        out int returned);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetTokenInformation(SafeAccessTokenHandle token, int kind, IntPtr buffer, int length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateRestrictedToken(SafeAccessTokenHandle existing, uint flags, int disableSidCount,
        IntPtr disabledSids, int deletePrivilegeCount, IntPtr deletePrivileges, int restrictedSidCount,
        IntPtr restrictedSids, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateTokenEx(SafeAccessTokenHandle existing, uint desiredAccess, IntPtr attributes,
        int impersonationLevel, int tokenType, out SafeAccessTokenHandle token);
}
