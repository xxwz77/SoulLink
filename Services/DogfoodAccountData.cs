using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SoulLink.Services;

/// <summary>Assigns BetterGI script records to account snapshots before overview and automation consume them.</summary>
internal sealed class DogfoodAccountData
{
    private readonly Dictionary<string, (string Stamp, bool Valid)> _candidateValidity = new(StringComparer.OrdinalIgnoreCase);

    internal bool Refresh(IReadOnlyList<AccountState> accounts, Func<string, string> getRole, DateTime now)
    {
        var probed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool HasRecord(string path)
        {
            probed.Add(path);
            var source = new FileInfo(path);
            // Unselected candidates have no watcher. Include creation time for equal-length atomic replacements.
            string stamp = source.Exists ? Stamp(source) : "";
            if (_candidateValidity.TryGetValue(path, out var candidate) && candidate.Stamp == stamp)
                return candidate.Valid;
            bool valid = stamp.Length > 0 && DogfoodRecordReader.Parse(path).Any(row => row.BusinessDay != DateTime.MinValue);
            _candidateValidity[path] = (stamp, valid);
            return valid;
        }

        var groups = accounts.GroupBy(account => account.LanLogSource ? "" : DogfoodRecordReader.InstallDirectory(account.BgiPath),
            StringComparer.OrdinalIgnoreCase);
        DateTime day = DogfoodRecordReader.CurrentBusinessDay(now);
        bool changed = false;
        foreach (var group in groups)
        {
            var bindings = group.Select(account => (Account: account, Role: getRole(account.UserName))).ToArray();
            foreach (var binding in bindings)
            {
                var state = binding.Account;
                bool duplicateRole = DogfoodRecordReader.IsUid(binding.Role)
                    && bindings.Count(item => string.Equals(item.Role, binding.Role, StringComparison.Ordinal)) > 1;
                var source = state.LanLogSource
                    ? new DogfoodRecordReader.Source(Reason: "局域网代理同步 BGI 日志")
                    : DogfoodRecordReader.ResolveSource(group.Key, bindings.Length > 1, binding.Role, duplicateRole, HasRecord);
                changed |= RefreshAccount(state, source, day, now);
            }
        }
        foreach (string path in _candidateValidity.Keys.Where(path => !probed.Contains(path)).ToArray())
            _candidateValidity.Remove(path);
        return changed;
    }

    private static bool RefreshAccount(AccountState state, DogfoodRecordReader.Source source, DateTime day, DateTime now)
    {
        DogfoodWatcher.Ensure(state.AccountId, source.Path);
        bool dirty = DogfoodWatcher.ConsumeDirty(state.AccountId);
        var file = source.Path.Length > 0 ? new FileInfo(source.Path) : null;
        string stamp = file?.Exists == true ? Stamp(file) : "";
        bool pathChanged = !string.Equals(state.DogfoodRecordPath, source.Path, StringComparison.OrdinalIgnoreCase);
        if (pathChanged || stamp != state.DogfoodRecordStamp || dirty || stamp.Length == 0 && state.DogfoodRecords.Count > 0)
            state.DogfoodRecords = stamp.Length > 0 ? DogfoodRecordReader.Parse(source.Path) : new();
        var current = state.DogfoodRecords.FirstOrDefault(record => record.BusinessDay == day)
            ?? state.DogfoodRecords.FirstOrDefault() ?? new DogfoodRecord();
        var record = DogfoodRecordReader.ForDay(current, now, DogfoodRecordReader.DayBoundaryHour);
        string reason = source.Reason.Length == 0 ? record.Reason : source.Reason;
        bool changed = pathChanged || state.DogfoodRoute != record.Route || state.DogfoodValid != record.IsValid
            || state.DogfoodDate != record.Date || state.DogfoodExp != record.Exp || state.DogfoodMora != record.Mora
            || state.DogfoodReason != reason;

        state.DogfoodRecordPath = source.Path;
        state.DogfoodRecordStamp = stamp;
        state.DogfoodFileWriteAt = file?.Exists == true ? file.LastWriteTime : DateTime.MinValue;
        state.DogfoodReadAt = now;
        state.DogfoodRoute = record.Route;
        state.DogfoodDate = record.Date;
        state.DogfoodValid = record.IsValid;
        state.DogfoodExp = record.Exp;
        state.DogfoodMora = record.Mora;
        state.DogfoodReason = reason;
        state.DogfoodExpReachedLimit = record.ExpReachedLimit;
        return changed;
    }

    private static string Stamp(FileInfo file)
        => $"{file.Length}:{file.CreationTimeUtc.Ticks}:{file.LastWriteTimeUtc.Ticks}";
}
