using System;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace SoulLink.Services;

// The native activation result alone cannot distinguish an interrupted
// handshake from a rejected password. Only inspect the local account, never
// test its credentials. Any failed lookup leaves the retry disabled.
internal static class LocalLoginRetry
{
    internal static bool Allowed(SoulLinkNativeTarget target)
    {
        if (!target.LocalDelivery || RdpSessionOperation.ResolveOwner(target.Profile) is not { } owner ||
            RdpSessionOperation.ResolveOwner(target.Login) != owner) return false;
        string name = target.Profile.Trim().Split('\\')[^1].Split('@')[0];
        if (name.Length == 0) return false;
        nint buffer = 0;
        try
        {
            if (NetUserGetInfo(0, name, 4, out buffer) != 0 || buffer == 0) return false;
            var info = Marshal.PtrToStructure<UserInfo4>(buffer);
            return info.Sid != 0 && new SecurityIdentifier(info.Sid).Value == owner &&
                AccountReady(info.Flags, info.BadPasswordCount, info.PasswordExpired, info.AccountExpires,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }
        finally { if (buffer != 0) NetApiBufferFree(buffer); }
    }

    internal static bool AccountReady(uint flags, uint badPasswords, uint passwordExpired, uint expires, long now)
    {
        const uint disabled = 0x0002, locked = 0x0010, expiredPassword = 0x800000;
        return (flags & (disabled | locked | expiredPassword)) == 0 && badPasswords == 0 && passwordExpired == 0 &&
            (expires == uint.MaxValue || expires > now);
    }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint NetUserGetInfo(nint server, string user, uint level, out nint buffer);
    [DllImport("Netapi32.dll", ExactSpelling = true)]
    private static extern uint NetApiBufferFree(nint buffer);

    [StructLayout(LayoutKind.Sequential)]
    private struct UserInfo4
    {
        public nint Name, UnusedPassword;
        public uint PasswordAge, Privilege;
        public nint Home, Comment;
        public uint Flags;
        public nint Script;
        public uint AuthFlags;
        public nint FullName, UserComment, Parameters, Workstations;
        public uint LastLogon, LastLogoff, AccountExpires, MaxStorage, UnitsPerWeek;
        public nint LogonHours;
        public uint BadPasswordCount, Logons;
        public nint LogonServer;
        public uint CountryCode, CodePage;
        public nint Sid;
        public uint PrimaryGroup;
        public nint Profile, HomeDrive;
        public uint PasswordExpired;
    }
}
