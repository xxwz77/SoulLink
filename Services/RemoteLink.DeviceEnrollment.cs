using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    private const string DeviceCertificatePrefix = "SoulLink Registration ";
    private sealed record DeviceAttestation(byte[] EndorsementCertificate, JsonElement Attestation,
        JsonElement RegistrationKey, byte[] State);
    private sealed record DeviceActivation(bool Ok, string? Challenge, JsonElement Proof, string? Error);
    private sealed record DeviceProof(byte[] Proof);
    private sealed record DeviceCertificate(bool Ok, string? Certificate, string? Error);

    private static string DeviceCertificateLabel(Uri endpoint) => DeviceCertificatePrefix +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint.AbsoluteUri)))[..16];

    private static Task<X509Certificate2> EnrollDeviceAsync(Uri endpoint, string label) => Task.Run(async () =>
    {
        string registrationName = "SoulLink.Registration." + Guid.NewGuid().ToString("N");
        string attestationName = "SoulLink.Registration." + Guid.NewGuid().ToString("N");
        var parameters = new CngKeyCreationParameters
        {
            Provider = CngProvider.MicrosoftPlatformCryptoProvider,
            KeyUsage = CngKeyUsages.Signing,
            ExportPolicy = CngExportPolicies.None
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
        bool persisted = false;
        try
        {
            using var key = CngKey.Create(CngAlgorithm.Rsa, registrationName, parameters);
            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ct = cancellation.Token;
            var prepared = await RunEnrollmentHelperAsync<DeviceAttestation>("prepare",
                new { key = registrationName, ak = attestationName }, ct).ConfigureAwait(false);
            var start = await RequestAsync<DeviceActivation>(endpoint, "register/device/start", HttpMethod.Post, null,
                new { prepared.EndorsementCertificate, prepared.Attestation, prepared.RegistrationKey,
                    endorsementIntermediates = ReadEndorsementIntermediates() }, ct).ConfigureAwait(false);
            if (!start.Ok || string.IsNullOrWhiteSpace(start.Challenge) || start.Proof.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException(start.Error ?? "服务器未能验证设备。");
            var proof = await RunEnrollmentHelperAsync<DeviceProof>("activate",
                new { prepared.State, start.Proof }, ct).ConfigureAwait(false);
            var finish = await RequestAsync<DeviceCertificate>(endpoint, "register/device/finish", HttpMethod.Post, null,
                new { start.Challenge, proof.Proof }, ct).ConfigureAwait(false);
            if (!finish.Ok || string.IsNullOrWhiteSpace(finish.Certificate))
                throw new InvalidOperationException(finish.Error ?? "服务器未能签发设备证书。");
            using var publicCertificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(finish.Certificate));
            using var privateKey = new RSACng(key);
            var certificate = publicCertificate.CopyWithPrivateKey(privateKey);
            try
            {
                certificate.FriendlyName = label;
                using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
                store.Open(OpenFlags.ReadWrite);
                store.Add(certificate);
                persisted = true;
                return certificate;
            }
            catch
            {
                certificate.Dispose();
                throw;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException("无法使用此设备的 TPM 注册。请确认 TPM 2.0 已启用，并更新到最新版。", ex);
        }
        finally
        {
            DeleteEnrollmentKey(attestationName);
            if (!persisted) DeleteEnrollmentKey(registrationName);
        }
    });

    private static byte[][] ReadEndorsementIntermediates()
    {
        // Windows caches the public intermediate certificates embedded in the TPM.
        const string storeName = @"SYSTEM\CurrentControlSet\Services\TPM\WMI\Endorsement\IntermediateCACertStore\Certificates";
        var intermediates = new System.Collections.Generic.List<byte[]>();
        try
        {
            using var store = Registry.LocalMachine.OpenSubKey(storeName);
            foreach (string name in store?.GetSubKeyNames() ?? [])
            {
                if (intermediates.Count == 6) break;
                using var entry = store!.OpenSubKey(name);
                if (entry?.GetValue("Blob") is not byte[] blob) continue;
                // Serialized CryptoAPI certificate properties use a 12-byte header. ID 32 is the DER certificate.
                for (int offset = 0; offset <= blob.Length - 12;)
                {
                    int length = BitConverter.ToInt32(blob, offset + 8);
                    if (length <= 0 || length > blob.Length - offset - 12) break;
                    if (BitConverter.ToInt32(blob, offset) == 32 && length <= 4096)
                    {
                        intermediates.Add(blob.AsSpan(offset + 12, length).ToArray());
                        break;
                    }
                    offset += 12 + length;
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
        return intermediates.ToArray();
    }

    private static async Task<T> RunEnrollmentHelperAsync<T>(string operation, object input, CancellationToken ct)
        where T : class
    {
        using var helper = new Process
        {
            StartInfo = new(Path.Combine(AppContext.BaseDirectory, "tools", "SoulLink.TpmEnrollment.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                StandardOutputEncoding = Encoding.UTF8
            }
        };
        helper.StartInfo.ArgumentList.Add(operation);
        helper.Start();
        try
        {
            var output = helper.StandardOutput.ReadToEndAsync(ct);
            var errors = helper.StandardError.ReadToEndAsync(ct);
            await helper.StandardInput.WriteAsync(JsonSerializer.Serialize(input, Json).AsMemory(), ct).ConfigureAwait(false);
            helper.StandardInput.Close();
            await helper.WaitForExitAsync(ct).ConfigureAwait(false);
            await errors.ConfigureAwait(false);
            string payload = await output.ConfigureAwait(false);
            if (helper.ExitCode == 0 && payload.Length <= 48 * 1024 && JsonSerializer.Deserialize<T>(payload, Json) is { } result)
                return result;
            throw new InvalidOperationException(operation == "prepare" ? "无法读取此设备的 TPM 厂商证明。" : "TPM 未能完成设备验证。");
        }
        finally
        {
            if (!helper.HasExited)
            {
                try { helper.Kill(); }
                catch (InvalidOperationException) { }
            }
        }
    }

    private static void DeleteEnrollmentKey(string name)
    {
        try
        {
            if (!CngKey.Exists(name, CngProvider.MicrosoftPlatformCryptoProvider)) return;
            using var key = CngKey.Open(name, CngProvider.MicrosoftPlatformCryptoProvider);
            key.Delete();
        }
        catch (CryptographicException) { }
    }
}
