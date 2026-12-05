using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SoulLink.Plugins.FreeRdp;

internal static class LocalRdpCertificate
{
    internal static string ReadSha256()
    {
        var thumbprint = ReadListenerThumbprint();
        if (thumbprint is not { Length: 40 } || !thumbprint.All(Uri.IsHexDigit))
            throw new InvalidOperationException("无法核对本机 Windows RDP 的证书绑定。");

        foreach (var storeName in new[] { "Remote Desktop", "My" })
        {
            using var store = new X509Store(storeName, StoreLocation.LocalMachine);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (CryptographicException) { continue; }

            var now = DateTime.UtcNow;
            var certificates = store.Certificates.Find(X509FindType.FindByThumbprint, thumbprint, validOnly: false);
            try
            {
                foreach (var certificate in certificates)
                {
                    if (certificate.NotBefore.ToUniversalTime() <= now && now <= certificate.NotAfter.ToUniversalTime())
                        return certificate.GetCertHashString(HashAlgorithmName.SHA256);
                }
            }
            finally
            {
                foreach (var certificate in certificates) certificate.Dispose();
            }
        }

        throw new InvalidOperationException("找不到本机 Windows RDP 当前绑定的有效证书。");
    }

    private static string? ReadListenerThumbprint()
    {
        object? locator = null;
        object? services = null;
        object? listener = null;
        object? properties = null;
        object? property = null;
        try
        {
            var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType == null || (locator = Activator.CreateInstance(locatorType)) == null) return null;
            services = ((dynamic)locator).ConnectServer(".", @"root\cimv2\TerminalServices");
            listener = ((dynamic)services!).Get("Win32_TSGeneralSetting.TerminalName=\"RDP-Tcp\"");
            properties = ((dynamic)listener!).Properties_;
            property = ((dynamic)properties!).Item("SSLCertificateSHA1Hash");
            return ((dynamic)property!).Value as string;
        }
        catch (COMException) { return null; }
        finally
        {
            Release(property);
            Release(properties);
            Release(listener);
            Release(services);
            Release(locator);
        }

        static void Release(object? item)
        {
            if (item != null && Marshal.IsComObject(item)) Marshal.ReleaseComObject(item);
        }
    }
}
