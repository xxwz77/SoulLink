using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CommunityRuntime;

[SupportedOSPlatform("windows")]
internal static class AppContainerToken
{
    private const uint TokenQuery = 0x0008;
    private const int TokenIntegrityLevel = 25;
    private const int TokenIsAppContainer = 29;
    private const int TokenCapabilities = 30;
    private const int TokenAppContainerSid = 31;

    internal static void VerifyCurrent()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取社区模块运行器令牌。");

        using (token)
            VerifyRestrictions(token);
    }

    internal static void Verify(SafeFileHandle process, IntPtr expectedSid)
    {
        if (!OpenProcessToken(process, TokenQuery, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取社区模块进程令牌。");

        using (token)
        {
            VerifyRestrictions(token);
            var packageSid = new SecurityIdentifier(expectedSid);
            bool hasExpectedSid = ReadToken(token, TokenAppContainerSid, value =>
            {
                IntPtr sid = Marshal.ReadIntPtr(value);
                return sid != IntPtr.Zero && packageSid.Equals(new SecurityIdentifier(sid));
            });
            if (!hasExpectedSid)
                throw new InvalidOperationException("社区模块 AppContainer 标识校验失败。");
        }
    }

    private static void VerifyRestrictions(SafeAccessTokenHandle token)
    {
        bool isContainer = ReadToken(token, TokenIsAppContainer, value => Marshal.ReadInt32(value) != 0);
        bool hasNoCapabilities = ReadToken(token, TokenCapabilities, value => Marshal.ReadInt32(value) == 0);
        bool hasLowIntegrity = ReadToken(token, TokenIntegrityLevel, value =>
        {
            var sid = new SecurityIdentifier(Marshal.ReadIntPtr(value));
            return sid.Value is "S-1-16-4096" or "S-1-16-0";
        });
        if (!isContainer || !hasNoCapabilities || !hasLowIntegrity)
            throw new InvalidOperationException("社区模块进程未获得预期的低完整性 AppContainer 令牌。");
    }

    private static T ReadToken<T>(SafeAccessTokenHandle token, int informationClass, Func<IntPtr, T> read)
    {
        GetTokenInformation(token, informationClass, IntPtr.Zero, 0, out int bytes);
        if (bytes <= 0)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法获取社区模块进程令牌信息。");

        IntPtr buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (!GetTokenInformation(token, informationClass, buffer, bytes, out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取社区模块进程令牌信息。");
            return read(buffer);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(SafeAccessTokenHandle token, int informationClass, IntPtr information,
        int informationLength, out int returnLength);
}
