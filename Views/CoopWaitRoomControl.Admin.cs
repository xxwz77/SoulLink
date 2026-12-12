using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SoulLink.CoopDogfood.Native;
using SoulLink.Services;
using OnlineTarget = SoulLink.Plugins.CoopDogfood.CoopRoomSettingsApi.OnlineTarget;

namespace SoulLink.Views;

internal sealed partial class CoopWaitRoomControl
{
    private enum MemberAdminAction { Offline, Freeze, Unfreeze }
    private Task _adminMenuWork = Task.CompletedTask;
    private static readonly Func<CoopPresenceAccess, CoopSelection, string?>? ReadHostModerationReason =
        typeof(CoopPresenceAccess).GetMethod("ReadModerationReason", BindingFlags.Instance | BindingFlags.NonPublic,
            null, [typeof(CoopSelection)], null) is { ReturnType: var returnType } method && returnType == typeof(string)
            ? method.CreateDelegate<Func<CoopPresenceAccess, CoopSelection, string?>>() : null;

    private void UpdateMemberMenu(ListBoxItem row, CoopOnlineMember member)
    {
        bool admin = _roomSettings.AdminSession != null;
        if (!member.IsMine && !admin)
        {
            if (row.ContextMenu is { } old) old.IsOpen = false;
            row.ContextMenu = null;
            AutomationProperties.SetHelpText(row, "");
            return;
        }
        bool mine = member.IsMine;
        if (row.ContextMenu?.Tag is ValueTuple<bool, bool> current && current == (mine, admin)) return;
        if (row.ContextMenu is { } previous) previous.IsOpen = false;

        var menu = new ContextMenu { Tag = (mine, admin) };
        var ownedOffline = new MenuItem { Header = "下线" };
        ownedOffline.Click += (_, _) =>
        {
            if (row.Tag is CoopOnlineMember { IsMine: true } target) RunOwnedOffline(target);
        };
        if (mine) menu.Items.Add(ownedOffline);
        row.ContextMenu = menu;
        int revision = 0;
        menu.Closed += (_, _) => revision++;
        menu.Opened += (_, _) =>
        {
            int opened = ++revision;
            while (menu.Items.Count > (mine ? 1 : 0)) menu.Items.RemoveAt(menu.Items.Count - 1);
            ownedOffline.IsEnabled = !IsBusy && _rosterKnown && row.Tag is CoopOnlineMember { IsMine: true };
            if (!admin) return;
            if (_roomSettings.AdminSession is not { } session || _activity is not { } activity ||
                row.Tag is not CoopOnlineMember selected || !_rosterKnown || _loadedOrigin != CoopPresenceAccess.Origin)
            {
                menu.Items.Add(new MenuItem { Header = "管理权限或在线状态已变化", IsEnabled = false });
                return;
            }
            if (mine) menu.Items.Add(new Separator());
            var status = new MenuItem { Header = "正在核对管理权限…", IsEnabled = false };
            menu.Items.Add(status);
            var read = LoadMenuAsync(session, selected, status, menu, activity.Token,
                () => opened == revision && row.ContextMenu == menu && Equals(row.Tag, selected));
            _adminMenuWork = _adminMenuWork.IsCompleted ? read : Task.WhenAll(_adminMenuWork, read);
        };
        AutomationProperties.SetHelpText(row, admin ? "按 Shift+F10 打开管理员操作菜单。"
            : "按 Shift+F10 打开菜单，可下线该角色。");
    }

    private async Task LoadMenuAsync(object session, CoopOnlineMember selected, MenuItem status, ContextMenu menu,
        CancellationToken ct, Func<bool> stillOpen)
    {
        bool Current() => !ct.IsCancellationRequested && ReferenceEquals(_roomSettings.AdminSession, session) &&
            _rosterKnown && _loadedOrigin == CoopPresenceAccess.Origin && stillOpen();
        try
        {
            var online = _roomSettingsApi.ReadOnlineTargetsAsync(session, ct);
            var frozen = _roomSettingsApi.ReadFrozenAsync(session, ct);
            await Task.WhenAll(online, frozen);
            if (!Current()) return;
            var target = (await online).FirstOrDefault(item => item.Seat == selected.Seat &&
                (selected.LeaseId == null || item.LeaseId == selected.LeaseId));
            if (target == null)
            {
                status.Header = "该角色的在线席位已变化，请刷新";
                return;
            }
            bool isFrozen = (await frozen).Any(item => item is { Reason: "manual", Uid: null } &&
                StringComparer.OrdinalIgnoreCase.Equals(item.OwnerId, target.OwnerId));
            menu.Items.Remove(status);
            if (!selected.IsMine) AddAction(MemberAdminAction.Offline, "管理员下线");
            AddAction(isFrozen ? MemberAdminAction.Unfreeze : MemberAdminAction.Freeze,
                isFrozen ? "解除账号手动冻结" : "手动冻结整个账号");

            void AddAction(MemberAdminAction action, string name)
            {
                var item = new MenuItem { Header = name, IsEnabled = !IsBusy };
                item.Click += (_, _) => RunMemberAdmin(session, selected, target, action);
                menu.Items.Add(item);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (Current()) status.Header = e is HttpRequestException { StatusCode: HttpStatusCode.NotFound }
                ? "联机后台尚未提供上线管理" : "暂时无法核对在线管理状态";
        }
    }

    private void RunMemberAdmin(object session, CoopOnlineMember member, OnlineTarget target, MemberAdminAction action)
    {
        if (_activity is not { } activity || !Current()) return;
        string name = action switch
        {
            MemberAdminAction.Freeze => "手动冻结整个账号",
            MemberAdminAction.Unfreeze => "解除账号手动冻结",
            _ => "管理员下线"
        };
        string label = action == MemberAdminAction.Offline || string.IsNullOrWhiteSpace(member.AccountName)
            ? member.Label : member.AccountName;
        string details = action switch
        {
            MemberAdminAction.Freeze => $"冻结「{label}」的联机资格？该账号的在线角色会下线，由管理员解冻后才能重新上线。",
            MemberAdminAction.Unfreeze => $"解除「{label}」的账号手动冻结？各角色的炸车冻结不变。",
            _ => $"让「{label}」的当前在线席位下线？"
        };
        if (!ThemedMessage.Confirm(Window.GetWindow(this), name, details, danger: action != MemberAdminAction.Unfreeze) ||
            activity.IsCancellationRequested || !Current()) return;
        _pending = WriteMemberAdminAsync(session, member, target, action, name, activity.Token);

        bool Current() => !IsBusy && _rosterKnown && _loadedOrigin == CoopPresenceAccess.Origin &&
            ReferenceEquals(_roomSettings.AdminSession, session) && _latest.Contains(member);
    }

    private async Task WriteMemberAdminAsync(object session, CoopOnlineMember member, OnlineTarget target,
        MemberAdminAction action, string name, CancellationToken ct)
    {
        _status.Text = $"正在执行{name}…";
        string origin = _loadedOrigin;
        string result;
        try
        {
            if (action == MemberAdminAction.Offline)
                await _roomSettingsApi.OfflineAsync(session, target, ct);
            else
                await _roomSettingsApi.SetFrozenAsync(session, target.OwnerId, action == MemberAdminAction.Freeze, target, ct);
            result = "确认成功";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception e) when (e is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            result = e switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Conflict } => "上线席位或账号状态已变化，请刷新后再试",
                HttpRequestException { StatusCode: HttpStatusCode.NotFound } => "该功能尚未启用，或角色已下线",
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized } => "当前账号没有管理权限",
                _ => "结果待核对，请刷新后再试"
            };
        }
        if (ct.IsCancellationRequested || !ReferenceEquals(_roomSettings.AdminSession, session) ||
            origin != _loadedOrigin || origin != CoopPresenceAccess.Origin) return;
        _status.Text = $"{name} · {result}。";
        CoopModuleActivity.Write(SelectedAccountId, member.Seat, name, result);
        if (_getAccess() is CoopPresenceAccess access) await RunAsync(access, ct, null, false);
    }
}
