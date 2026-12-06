using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services;

internal static partial class RemoteLink
{
    internal const int ComputerAliasMaxLength = 80;
    internal enum ComputerAliasStatus { Pending, Syncing, Synced, Retry, Unsupported }
    private sealed record DeviceNameBinding(string Token, string? Name);
    private sealed record DeviceNameReply(bool Ok);
    internal static event Action? ComputerAliasChanged;

    internal static (string Alias, string Name, ComputerAliasStatus Status) ComputerAliasSettings
    {
        get
        {
            lock (Sync)
            {
                EnsureLoaded();
                string name = EffectiveComputerName(_profile);
                var status = _activeAccount is not { NameBinding: { } binding } account ? ComputerAliasStatus.Pending
                    : account.NameSync != null ? ComputerAliasStatus.Syncing
                    : binding.Name == name ? ComputerAliasStatus.Synced
                    : account.NameStatus;
                return (_profile.ComputerAlias ?? "", name, status);
            }
        }
    }

    internal static void SaveComputerAlias(string value)
    {
        string alias = NormalizeComputerAlias(value) ?? throw new ArgumentException("电脑别名最多 80 个字符，且不能包含控制字符。");
        lock (Sync)
        {
            EnsureLoaded();
            if (alias != (_profile.ComputerAlias ?? "")) Commit(_profile with { ComputerAlias = alias });
            if (_activeAccount is { } account) QueueComputerNameSyncLocked(account);
        }
    }

    private static string? NormalizeComputerAlias(string? value)
    {
        string alias = value?.Trim() ?? "";
        return alias.Length <= ComputerAliasMaxLength && !alias.Any(char.IsControl) ? alias : null;
    }

    private static string EffectiveComputerName(Profile profile) => string.IsNullOrEmpty(profile.ComputerAlias)
        ? Environment.MachineName : profile.ComputerAlias;

    private static void RecordDeviceNameBinding(ActiveAccount account, DeviceNameBinding? binding)
    {
        lock (Sync)
        {
            if (_activeAccount != account) return;
            account.NameBinding = binding;
            account.NameStatus = ComputerAliasStatus.Pending;
            QueueComputerNameSyncLocked(account);
        }
        ComputerAliasChanged?.Invoke();
    }

    private static void QueueComputerNameSyncLocked(ActiveAccount account)
    {
        if (account.NameSync != null || account.NameBinding is not { } binding ||
            binding.Name == EffectiveComputerName(_profile)) return;
        account.NameSync = Task.Run(() => SyncComputerNameAsync(account));
    }

    private static async Task SyncComputerNameAsync(ActiveAccount account)
    {
        string id = BoundDeviceId(account);
        // Publish one name at a time and read the latest saved alias after each response.
        while (true)
        {
            DeviceNameBinding binding;
            string name;
            lock (Sync)
            {
                name = EffectiveComputerName(_profile);
                if (_activeAccount != account || account.NameBinding is not { } active || active.Name == name)
                {
                    account.NameSync = null;
                    break;
                }
                binding = active;
            }

            var result = await PublishComputerNameAsync(account.Endpoint, id, binding.Token, name, account.Lifetime.Token)
                .ConfigureAwait(false);
            lock (Sync)
            {
                if (_activeAccount == account && ReferenceEquals(account.NameBinding, binding))
                {
                    if (result == ComputerAliasStatus.Synced) account.NameBinding = binding with { Name = name };
                    // A timed-out request may have changed the server name before the response was lost.
                    else if (result == ComputerAliasStatus.Retry) account.NameBinding = binding with { Name = null };
                    account.NameStatus = result;
                    account.NextNameRetry = Environment.TickCount64 + 60_000;
                    if (name == EffectiveComputerName(_profile))
                    {
                        account.NameSync = null;
                        break;
                    }
                }
            }
        }
        ComputerAliasChanged?.Invoke();
    }

    private static async Task<ComputerAliasStatus> PublishComputerNameAsync(Uri endpoint, string id,
        string deviceToken, string name, CancellationToken ct)
    {
        using var request = CreateCloudRequest(endpoint, $"tunnel/{id}/name", HttpMethod.Post, deviceToken);
        request.Content = JsonContent.Create(new { name }, options: Json);
        try
        {
            using var response = await Client.SendAsync(request, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                return ComputerAliasStatus.Unsupported;
            if (response.IsSuccessStatusCode && await response.Content.ReadFromJsonAsync<DeviceNameReply>(Json, ct)
                    .ConfigureAwait(false) is { Ok: true })
                return ComputerAliasStatus.Synced;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException) { }
        return ComputerAliasStatus.Retry;
    }
}
