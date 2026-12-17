using System.Text.Json;

namespace SoulLink.CoopSeat;

internal sealed class GuestScriptVerification(GuestScriptAssets assets, int actual, bool wrongHost = false, int admitAfter = 1)
{
    private readonly HashSet<string> _checkedImages = new(StringComparer.Ordinal);
    private readonly Dictionary<int, View> _frames = [];
    private View _view = View.Solo;
    private int _nextFrame;
    private int _routes;
    private int _statues;
    private int _searches;
    internal int Attempts { get; private set; }
    internal int ElapsedMs { get; private set; }
    private bool _hostConfirmed;
    private bool _verifiedRoute;
    private bool _holding;
    private int _checks;
    private bool _left;
    private bool _foundHostByUid;

    private enum View { Solo, Search, Guest, Coop }

    internal bool HasRunRoute => _routes > 0;
    internal bool HasReadHostCard => _foundHostByUid;
    internal bool HasSeenHostSign { get; private set; }

    internal string Sync(string command, string json)
    {
        using var document = JsonDocument.Parse(json);
        var args = document.RootElement;
        switch (command)
        {
            case "image":
                var path = GuestScriptAssets.Normalize(args[0].GetString()!);
                if (_checkedImages.Add(path)) _ = assets.ReadImage(path);
                return Encode(path);
            case "path": return Encode(assets.List(args[0].GetString()!));
            case "folder": return Encode(assets.IsDirectory(args[0].GetString()!));
            case "press":
                if (args[0].GetString() == "F2")
                    _view = _view switch { View.Solo => View.Search, View.Guest => View.Coop, _ => throw Unhandled(command) };
                break;
            case "capture":
                int id = ++_nextFrame;
                _frames.Add(id, _view);
                return Encode(id);
            case "dispose": _frames.Remove(args[0].GetInt32()); break;
            case "find":
                var scene = _frames[args[0].GetInt32()];
                string name = Path.GetFileNameWithoutExtension(args[1].GetString()!);
                bool found = name switch
                {
                    "MainUI" => scene is View.Solo or View.Guest,
                    "0P" => scene == View.Solo,
                    "1P" or "2P" or "3P" or "4P" => scene == View.Guest && name == $"{actual}P",
                    "leaveTeam" => scene == View.Coop,
                    "enterUID" => scene == View.Search && Attempts != 1,
                    "search" => scene == View.Search,
                    "requestEnter" => scene == View.Search && args[2].ValueKind == JsonValueKind.Null,
                    _ => false
                };
                HasSeenHostSign |= found && name == "1P";
                return found ? Encode(new[] { 100, 200, 20, 20, name == "requestEnter" ? 1 : 0 }) : "null";
            case "ocr":
                if (_frames[args[0].GetInt32()] != View.Coop || args[1][1].GetInt32() != 146)
                    throw Unhandled(command);
                _foundHostByUid = true;
                return Encode(wrongHost ? new[] { "TestHost", "UID:100000009" } : new[] { "UID:100000001" });
            case "hit":
                if (args[1].GetInt32() == 1)
                {
                    if (_view != View.Search || _searches != Attempts + 1) throw Unhandled(command);
                    if (++Attempts == admitAfter) _view = View.Guest;
                }
                break;
            case "hasQuery":
                if (_view != View.Search || Attempts != 1 || args[0].GetString() != "100000001") throw Unhandled(command);
                _searches++;
                return "true";
            case "text":
                if (_view != View.Search || args[0].GetString() != "100000001") throw Unhandled(command);
                _searches++;
                break;
            case "move": break;
            default: throw Unhandled(command);
        }
        return "null";
    }

    internal async Task<string> Async(string command, string json)
    {
        await Task.Yield();
        using var document = JsonDocument.Parse(json);
        var args = document.RootElement;
        switch (command)
        {
            case "wait":
                ElapsedMs += args[0].GetInt32();
                if (_holding && args[0].GetInt32() == 15_000) throw Unhandled(command);
                break;
            case "main":
                _view = _view switch { View.Search => View.Solo, View.Coop => View.Guest, _ => _view };
                break;
            case "statue": _statues++; break;
            case "guest":
                if (_view != View.Guest || args[0].GetInt32() != actual) throw Unhandled(command);
                break;
            case "host":
                if (!_foundHostByUid || wrongHost) throw Unhandled(command);
                _hostConfirmed = true;
                break;
            case "position": return Encode(new { x = 1, y = 1 });
            case "route":
                if (!_hostConfirmed || _view != View.Guest) throw Unhandled(command);
                using (assets.OpenRoute(args[0].GetString()!, actual, _routes, out _, out _)) _routes++;
                break;
            case "verifyRoute":
                if (_routes != assets.RouteCount(actual)) throw Unhandled(command);
                _verifiedRoute = true;
                break;
            case "holding":
                if (!_verifiedRoute || _view != View.Coop) throw Unhandled(command);
                _holding = true;
                break;
            case "minute":
                if (!_holding || _frames.Count != 0) throw Unhandled(command);
                if (++_checks == 1) return "false";
                _view = View.Solo;
                return "true";
            case "left":
                if (!_holding || _view != View.Solo) throw Unhandled(command);
                _left = true;
                break;
            default: throw Unhandled(command);
        }
        return "null";
    }

    internal void Verify()
    {
        if (Attempts != admitAfter || !_left || _checks != 2 || _statues != 2 || _frames.Count != 0)
            throw new InvalidOperationException("团购脚本离线验证未完成入队、占位、离队及回归神像。");
    }

    private static string Encode<T>(T value) => JsonSerializer.Serialize(value);
    private static InvalidOperationException Unhandled(string command) =>
        new($"团购脚本离线验证遇到意外操作（{command}）。");
}
