using SoulLink.CoopSeat;
using SoulLink.Plugins.ExecutorMaps;
using System.Text.Json;

if (args.Length != 2) throw new ArgumentException("需要 BGI 目录和数据目录。");
string tests = Directory.CreateTempSubdirectory("executor-check-").FullName;
try
{
    var first = MapLibrary.Import(args[1], args[0], default);
    var second = MapLibrary.Import(args[1], args[0], default);
    if (first.Directory != second.Directory || first.Files.Count != 6) throw new InvalidDataException();
    var index = Path.Combine(first.Directory,"index.json");
    ExecutorFiles.Write(index,JsonSerializer.SerializeToUtf8Bytes(first.Files));
    foreach (var name in MapLibrary.Names)
    {
        var part = Path.Combine(tests, name);
        Directory.CreateDirectory(Path.GetDirectoryName(part)!);
        File.WriteAllBytes(part, [1,2,3]);
    }
    try { MapLibrary.Import(args[1], tests, default); throw new Exception("接受了错误的地图"); }
    catch(JsonException) { }
    MapLibrary.Check(first);
    string routes = ExecutorFiles.Folder(tests, "联机罐子", "路线文件");
    var path = ExecutorFiles.Route(routes,"test.json","{}"u8.ToArray());
    File.WriteAllText(path, "{\"a\":1}");
    ExecutorFiles.Route(routes,"test.json","{}"u8.ToArray());
    if (File.ReadAllText(path) != "{\"a\":1}" ||
        ExecutorFiles.Session("abc","a") == ExecutorFiles.Session("abc","b") ||
        ExecutorFiles.Session("abc","a") == ExecutorFiles.Session("xyz","a")) throw new InvalidDataException();
    try { ExecutorFiles.Route(routes,"../test.json","{}"u8.ToArray()); throw new Exception("相对路径越界"); }
    catch (InvalidDataException) { }
    Console.WriteLine($"OK import, reuse, reject, profile and session isolation, retained edits, path validation. {first.Directory}");
}
finally { Directory.Delete(tests,true); }
