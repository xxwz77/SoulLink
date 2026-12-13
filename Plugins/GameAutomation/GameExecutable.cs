using System;
using System.IO;

namespace SoulLink.CoopSeat;

internal static class GameExecutable
{
    internal static string Validate(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !char.IsAsciiLetter(path[0]) || path[1] != ':')
            throw new InvalidDataException("请选择本地原神游戏程序。");
        var full = Path.GetFullPath(path);
        var exe = Path.GetFileName(full);
        if (!exe.Equals("YuanShen.exe", StringComparison.OrdinalIgnoreCase) &&
            !exe.Equals("GenshinImpact.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 YuanShen.exe 或 GenshinImpact.exe，不要选择启动器。");
        if (!File.Exists(full) || !Directory.Exists(Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + "_Data")))
            throw new InvalidDataException("找不到游戏程序或同目录的游戏数据，请重新绑定。");
        return full;
    }
}
