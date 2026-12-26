using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;

namespace SoulLink.Views;

internal sealed partial class CoopPresenceAccess
{
    private sealed class RoleKeyUnavailableException : CryptographicException { }
    private sealed record KeyReceipt(bool Ok, Guid Seat, Guid CommandId);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _keyGates = new();
    private readonly ConcurrentDictionary<Guid, (object Session, DateTimeOffset Until, string Message)> _keyProblems = new();

    internal string? RoleKeyProblem(CoopSelection selection) =>
        _keyProblems.TryGetValue(selection.Seat, out var entry) && ReferenceEquals(entry.Session, RemoteLink.CoopOwnerSession)
            ? entry.Message : null;

    private static bool TryImportRoleKey(ECDsa key, byte[]? encrypted)
    {
        if (encrypted is not { Length: > 0 }) return false;
        try
        {
            var plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            try { key.ImportPkcs8PrivateKey(plain, out int consumed); return consumed == plain.Length; }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch (CryptographicException) { return false; }
    }

    private async Task<ECDsa> OpenRoleKeyAsync(Profile p, object session, CancellationToken ct)
    {
        var key = ECDsa.Create();
        try
        {
            if (TryImportRoleKey(key, p.Secret)) return key;
            var gate = _keyGates.GetOrAdd(p.Seat, _ => new(1, 1));
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool Current() => ReferenceEquals(session, RemoteLink.CoopOwnerSession) && !ct.IsCancellationRequested &&
                    ReferenceEquals(Find(Seat(p).Selection), p) && ClientAccessAllowed;
                if (!Current()) throw new OperationCanceledException(ct);
                if (TryImportRoleKey(key, p.Secret)) return key;
                if (_keyProblems.TryGetValue(p.Seat, out var prior) && ReferenceEquals(session, prior.Session)
                    && prior.Until > _clock.GetUtcNow()) throw new RoleKeyUnavailableException();

                void Fail(string reason, string message)
                {
                    _keyProblems[p.Seat] = (session, reason == "owner" ? DateTimeOffset.MaxValue :
                        _clock.GetUtcNow().AddMinutes(1), message);
                    ApplicationLog.Write("app", $"feature=coop_presence phase=key_recovery seat={p.Seat:N} result={reason}");
                    if (prior.Message != message)
                        CoopModuleActivity.Write(p.LocalAccountId, p.Seat, "角色凭据恢复", "暂未恢复", message);
                    throw new RoleKeyUnavailableException();
                }
                try
                {
                    // Persist the candidate before sending. Retry a lost acknowledgement with the exact same key.
                    if (!TryImportRoleKey(key, p.PendingSecret))
                    {
                        key.GenerateKey(ECCurve.NamedCurves.nistP256);
                        var plain = key.ExportPkcs8PrivateKey();
                        try
                        {
                            var candidate = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
                            lock (_gate)
                            {
                                if (!Current()) throw new OperationCanceledException(ct);
                                var old = p.PendingSecret;
                                p.PendingSecret = candidate;
                                try { SaveProfiles(_profiles); }
                                catch { p.PendingSecret = old; throw; }
                            }
                        }
                        finally { CryptographicOperations.ZeroMemory(plain); }
                    }
                    var command = new Guid(SHA256.HashData(key.ExportSubjectPublicKeyInfo()).AsSpan(0,16));
                    var ticket = await RemoteLink.RequestCoopTicketAsync("recover-key", p.Seat, command, null, null, session, _http, ct).ConfigureAwait(false);
                    if (!Current()) throw new OperationCanceledException(ct);
                    using var response = await SendSignedAsync(p.Origin, p.Seat, p.Main ? "main" : "alternate",
                        p.Name + " · " + p.Uid, key, "recover-key", command, null, ct, ownerTicket: ticket,
                        accountSession: session, gainCurrent: Current).ConfigureAwait(false);
                    if (response.StatusCode == HttpStatusCode.Conflict)
                    {
                        if ((await response.Content.ReadFromJsonAsync<PresenceError>(ct).ConfigureAwait(false))?.Error ==
                            "recovery_key_retired")
                        {
                            lock (_gate)
                            {
                                if (!Current()) throw new OperationCanceledException(ct);
                                p.PendingSecret = null;
                                SaveProfiles(_profiles);
                            }
                            Fail("retired", "备份中的联机凭据已作废，下次恢复将生成新凭据。");
                        }
                        Fail("busy", "旧凭据已失效，原席位尚未释放。请核对原设备，稍后重试。");
                    }
                    if (response.StatusCode == HttpStatusCode.Forbidden)
                        Fail("owner", "旧凭据已失效，无法核实原角色归属。请使用原 SoulLink 账号登录并核对 UID。");
                    response.EnsureSuccessStatusCode();
                    var ack = await response.Content.ReadFromJsonAsync<KeyReceipt>(ct).ConfigureAwait(false);
                    if (ack is not { Ok: true } || ack.Seat != p.Seat || ack.CommandId != command)
                        Fail("invalid_receipt", "角色凭据恢复回执无效，未切换本地凭据。");
                    lock (_gate)
                    {
                        if (!Current()) throw new OperationCanceledException(ct);
                        var old = p.Secret;
                        p.Secret = p.PendingSecret!;
                        p.PendingSecret = null;
                        try { SaveProfiles(_profiles); }
                        catch { p.PendingSecret = p.Secret; p.Secret = old; throw; }
                    }
                    _keyProblems.TryRemove(p.Seat, out _);
                    CoopModuleActivity.Write(p.LocalAccountId, p.Seat, "角色凭据恢复", "已验证原账号，已恢复联机凭据", "");
                    return key;
                }
                catch (RoleKeyUnavailableException) { throw; }
                catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or JsonException or
                    UnauthorizedAccessException or InvalidOperationException or CryptographicException or HttpRequestException or OperationCanceledException)
                {
                    Fail(e.GetType().Name, "无法读取原 Windows 用户的角色凭据，自动恢复未完成。请核对 SoulLink 登录、网络及数据目录写入权限。");
                    throw;
                }
            }
            finally { gate.Release(); }
        }
        catch { key.Dispose(); throw; }
    }
}
