using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using SoulLink.Core;

namespace SoulLink.Services
{
    internal static class RouteUploadCredential
    {
        private static string CredentialPath(Uri endpoint)
        {
            string address = endpoint.GetComponents(UriComponents.HttpRequestUrl, UriFormat.UriEscaped);
            string id = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(address)));
            return Path.Combine(AppIdentity.DataDir, "route-upload-credentials", id + ".key");
        }

        internal static bool Exists(Uri endpoint) => File.Exists(CredentialPath(endpoint));

        internal static string Read(Uri endpoint)
        {
            string cipher;
            try
            {
                cipher = File.ReadAllText(CredentialPath(endpoint));
            }
            catch (FileNotFoundException) { return ""; }
            catch (DirectoryNotFoundException) { return ""; }

            return cipher.StartsWith("dpapi:", StringComparison.Ordinal) ? SecretBox.Unprotect(cipher) : "";
        }

        internal static void Save(Uri endpoint, string token)
        {
            string cipher = SecretBox.Protect(token);
            string path = CredentialPath(endpoint);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(pending, cipher);
                File.Move(pending, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(pending)) File.Delete(pending);
            }
        }

        internal static void Forget(Uri endpoint)
        {
            string path = CredentialPath(endpoint);
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
