# Uses the real TaskEdit HTTP handler with loopback fixtures and no installed components or firewall changes.
param([string]$Fmp4Capture, [switch]$Fmp4Only)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot '../SoulLink.TaskEdit.csproj'
$temp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$fixture = Join-Path $temp ('SoulLink-WebStream-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture | Out-Null
try {
    dotnet build $project -c Release --artifacts-path "$fixture/build" --nologo
    if ($LASTEXITCODE) { throw 'TaskEdit build failed' }
    $capture = if ($Fmp4Capture) { [IO.Path]::GetFullPath($Fmp4Capture) } else { Join-Path $fixture 'captured.mp4' }
    if ($Fmp4Capture -or $Fmp4Only) {
        ffmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=322x182:rate=30' -t 4 -c:v libx264 `
            -preset veryfast -tune zerolatency -profile:v high -pix_fmt yuv420p `
            -x264-params 'aud=1:repeat-headers=1:keyint=120:min-keyint=120:scenecut=0:bframes=0' `
            -f h264 "$fixture/original.h264"
        if ($LASTEXITCODE) { throw 'Could not produce H.264 fixture' }
        ffmpeg -hide_banner -loglevel error -y -f lavfi -i 'testsrc2=size=318x176:rate=30' -frames:v 1 -c:v libx264 `
            -preset veryfast -tune zerolatency -profile:v high -pix_fmt yuv420p -x264-params 'aud=1:repeat-headers=1:bframes=0' `
            -f h264 "$fixture/changed.h264"
        if ($LASTEXITCODE) { throw 'Could not produce H.264 replacement configuration' }
    }
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net11.0-windows</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable><EnableDefaultCompileItems>false</EnableDefaultCompileItems></PropertyGroup><ItemGroup><Compile Include="Program.cs" /></ItemGroup></Project>' |
        Set-Content -LiteralPath "$fixture/Probe.csproj"
    @'
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;

const string mainCookie = "soullink_sid=fixture-main-session";
const string agentToken = "fixture-agent-secret";
const string account = "Fixture Account";
const string route = "/api/web-stream/Fixture%20Account/";
string? capturePath = args.Length > 1 ? args[1] : null;
byte[][] fmp4Frames = capturePath == null ? [] : ReadAnnexBFrames(args[2]);
byte[]? changedFrame = capturePath == null ? null : ReadAnnexBFrames(args[3]).Single();
const int expectedSession = 42, expectedPid = 28071;
var annexB = new byte[] { 0, 0, 0, 1, 0x65, 0x11, 0x22 };
var framed = new byte[] { 0, 0, 0, 7 }.Concat(annexB).ToArray();
var upstreamDisconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
var sendLaterFrames = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
int agentPort = 0, resolverCalls = 0, agentCalls = 0, inputCalls = 0, idrCalls = 0;
int reportedPid = expectedPid, reportedSession = expectedSession, activeSession = expectedSession, reportedProtocol = 2;
bool remoteControl = true;
int fmp4Mode = 0, fmp4Subscriptions = 0, fmp4Disconnects = 0;
var firstFmp4Fragment = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
string reportedAccount = account;
using var lifetime = new CancellationTokenSource();
using var front = new HttpListener();
using var main = new HttpListener();
using var agent = new HttpListener();
int frontPort = BindPorts(front, agent, main);
agentPort = frontPort + 1;
int mainPort = frontPort + 2;

var serviceAssembly = Assembly.LoadFrom(args[0]);
const BindingFlags members = BindingFlags.Instance | BindingFlags.NonPublic;
var configType = serviceAssembly.GetType("SoulLink.TaskEdit.ServiceConfig", throwOnError: true)!;
var config = Activator.CreateInstance(configType)!;
configType.GetProperty("WebPort", members)!.SetValue(config, frontPort);
configType.GetProperty("InternalPort", members)!.SetValue(config, mainPort);
configType.GetProperty("WebAuthToken", members)!.SetValue(config, "fixture-main-session");
var authType = serviceAssembly.GetType("SoulLink.TaskEdit.AuthGate", throwOnError: true)!;
var auth = authType.GetConstructors(members).Single().Invoke(new object?[] { "fixture-password", "fixture-main-session", null, false });
var hostType = serviceAssembly.GetType("SoulLink.TaskEdit.TaskEditServer", throwOnError: true)!;
var host = hostType.GetConstructors(members).Single().Invoke(new object?[] { config, auth, false, false });
var handle = hostType.GetMethod("HandleAsync", members)!;
_ = PumpAsync(front, ctx => (Task)handle.Invoke(host, new object[] { ctx, lifetime.Token })!);
_ = PumpAsync(main, async ctx =>
{
    if (ctx.Request.Url?.AbsolutePath != "/api/web-stream-source")
    {
        ctx.Response.StatusCode = 404;
        ctx.Response.Close();
        return;
    }
    Interlocked.Increment(ref resolverCalls);
    Check(ctx.Request.RawUrl?.StartsWith("/api/web-stream-source?account=") == true, "Unexpected resolver path");
    Check((ctx.Request.Headers["Cookie"] ?? "") == mainCookie, "Desktop did not use its internal web cookie");
    string? requestedAccount = ctx.Request.QueryString["account"];
    if (requestedAccount != account)
    {
        ctx.Response.StatusCode = requestedAccount == "disabled" ? 403 : 404;
        ctx.Response.Close();
        return;
    }
    await JsonAsync(ctx, new { id = account, port = agentPort, token = agentToken, session = activeSession, pid = expectedPid });
});
_ = PumpAsync(agent, async ctx =>
{
    Interlocked.Increment(ref agentCalls);
    Check(ctx.Request.Headers["X-SoulLink-Token"] == agentToken, "Agent received caller-supplied credentials");
    Check(ctx.Request.Headers["Cookie"] == null && ctx.Request.QueryString["token"] == null, "Caller auth leaked to Agent");
    switch (ctx.Request.Url!.AbsolutePath)
    {
        case "/api/info":
            await JsonAsync(ctx, new { ok = true, account = reportedAccount, session = reportedSession, port = agentPort,
                pid = reportedPid, streamVersion = reportedProtocol, remoteControlEnabled = remoteControl, captureWidth = 1280,
                token = agentToken });
            break;
        case "/api/idr":
            Check(!ctx.Request.HasEntityBody, "Caller IDR body reached the Agent");
            Interlocked.Increment(ref idrCalls);
            await JsonAsync(ctx, new { ok = true });
            break;
        case "/api/input":
            using (var reader = new StreamReader(ctx.Request.InputStream))
                Check(await reader.ReadToEndAsync() == "{\"action\":\"keyup\",\"key\":\"A\"}", "Input body changed");
            Interlocked.Increment(ref inputCalls);
            await JsonAsync(ctx, new { ok = true });
            break;
        case "/stream":
            ctx.Response.ContentType = "video/h264";
            if (fmp4Mode != 0)
            {
                int mode = fmp4Mode;
                Check(ctx.Request.QueryString["v"] == "2", "fMP4 did not request Agent v2 framing");
                Interlocked.Increment(ref fmp4Subscriptions);
                ctx.Response.SendChunked = true;
                try
                {
                    if (mode == 4) await ctx.Response.OutputStream.WriteAsync(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
                    else if (mode == 5) await WriteFramedAsync(ctx.Response.OutputStream, fmp4Frames[1]);
                    else
                    {
                        for (int i = 0; i < fmp4Frames.Length; i++)
                        {
                            await WriteFramedAsync(ctx.Response.OutputStream, fmp4Frames[i]);
                            if (mode == 1 && i == 11) await firstFmp4Fragment.Task.WaitAsync(lifetime.Token);
                            if (mode == 2 && i == 17) await WriteFramedAsync(ctx.Response.OutputStream, changedFrame!);
                            // Include a short four-frame burst in the cadence replay.
                            if (mode != 1 || i is < 30 or > 32) await Task.Delay(i == 33 ? 130 : 33, lifetime.Token);
                        }
                        if (mode is 2 or 3)
                        {
                            while (!lifetime.IsCancellationRequested)
                            {
                                await WriteFramedAsync(ctx.Response.OutputStream, fmp4Frames[0]);
                                await Task.Delay(33, lifetime.Token);
                            }
                        }
                    }
                    ctx.Response.Close();
                }
                catch (Exception ex) when (ex is IOException or HttpListenerException)
                {
                    Interlocked.Increment(ref fmp4Disconnects);
                    ctx.Response.Abort();
                }
                break;
            }
            if (ctx.Request.QueryString["v"] == null)
            {
                ctx.Response.ContentLength64 = annexB.Length;
                await ctx.Response.OutputStream.WriteAsync(annexB);
                ctx.Response.Close();
                break;
            }
            Check(ctx.Request.QueryString["v"] == "2", "Relay chose the wrong stream protocol");
            ctx.Response.SendChunked = true;
            try
            {
                await ctx.Response.OutputStream.WriteAsync(framed.AsMemory(0, 2));
                await ctx.Response.OutputStream.WriteAsync(framed.AsMemory(2));
                await sendLaterFrames.Task.WaitAsync(lifetime.Token);
                while (!lifetime.IsCancellationRequested)
                {
                    await ctx.Response.OutputStream.WriteAsync(framed, lifetime.Token);
                    await Task.Delay(50, lifetime.Token);
                }
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException)
            {
                upstreamDisconnected.TrySetResult();
            }
            finally { ctx.Response.Abort(); }
            break;
        default: throw new InvalidOperationException("Unexpected Agent path");
    }
});

using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false, MaxResponseDrainSize = 0 })
{
    BaseAddress = new Uri($"http://127.0.0.1:{frontPort}/"), Timeout = TimeSpan.FromSeconds(4)
};
try
{
    await StatusAsync(401, HttpMethod.Get, route + "info?token=fixture-main-session", cookie: false);
    await StatusAsync(403, HttpMethod.Get, route + "info", header: false);
    await StatusAsync(400, HttpMethod.Get, route + "info", session: null);
    await StatusAsync(405, HttpMethod.Get, route + "idr");
    await StatusAsync(404, HttpMethod.Get, "/api/web-stream-source");
    await StatusAsync(400, HttpMethod.Get, route + "stream?v=3");
    await StatusAsync(415, HttpMethod.Post, route + "input", content: new StringContent("{}"));
    await StatusAsync(413, HttpMethod.Post, route + "input",
        content: new StringContent(new string('x', 16 * 1024 + 1), Encoding.UTF8, "application/json"));
    Check(agentCalls == 0, "Invalid or unauthenticated request reached the Agent");
    await StatusAsync(404, HttpMethod.Get, "/api/web-stream/unknown/info");
    await StatusAsync(403, HttpMethod.Get, "/api/web-stream/disabled/info");
    activeSession = 0;
    await StatusAsync(503, HttpMethod.Get, route + "info");
    activeSession = expectedSession + 1;
    await StatusAsync(409, HttpMethod.Get, route + "stream?v=2");
    await StatusAsync(409, HttpMethod.Post, route + "idr");
    Check(agentCalls == 0, "Proxy reached the Agent without the requested active session");
    activeSession = expectedSession;
    reportedAccount = "Other";
    await StatusAsync(503, HttpMethod.Get, route + "stream?v=2");
    reportedAccount = account;
    reportedSession = expectedSession + 1;
    await StatusAsync(503, HttpMethod.Post, route + "idr");
    reportedSession = expectedSession;
    reportedPid = expectedPid + 1;
    await StatusAsync(503, HttpMethod.Post, route + "idr");
    reportedPid = expectedPid;
    remoteControl = false;
    await StatusAsync(403, HttpMethod.Post, route + "idr");
    Check(idrCalls == 0, "Proxy sent control to a mismatched or disabled Agent");
    remoteControl = true;
    using (var request = Request(HttpMethod.Get, route + "info"))
    using (var response = await http.SendAsync(request))
    using (var info = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync()))
    {
        var body = info.RootElement;
        Check(response.IsSuccessStatusCode && body.GetProperty("account").GetString() == account &&
            body.GetProperty("session").GetInt32() == expectedSession && body.GetProperty("streamVersion").GetInt32() == 2 &&
            body.GetProperty("remoteControlEnabled").GetBoolean() && body.GetProperty("captureWidth").GetInt32() == 1280 &&
            !body.TryGetProperty("token", out _), "Unexpected or sensitive relay metadata");
    }
    await StatusAsync(200, HttpMethod.Post, route + "idr", content: new StringContent("discard this"));
    await StatusAsync(200, HttpMethod.Post, route + "input",
        content: new StringContent("{\"action\":\"keyup\",\"key\":\"A\"}", Encoding.UTF8, "application/json"));
    Check(inputCalls == 1 && idrCalls == 1, "Commands were not forwarded once");
    reportedProtocol = 1;
    await StatusAsync(409, HttpMethod.Get, route + "stream?v=2");
    using (var legacyRequest = Request(HttpMethod.Get, route + "stream"))
    using (var legacy = await http.SendAsync(legacyRequest))
        Check(legacy.IsSuccessStatusCode && (await legacy.Content.ReadAsByteArrayAsync()).SequenceEqual(annexB),
            "Legacy Annex-B bytes changed");
    reportedProtocol = 2;
    using (var streamRequest = Request(HttpMethod.Get, route + "stream?v=2&token=outsider"))
    using (var streaming = await http.SendAsync(streamRequest, HttpCompletionOption.ResponseHeadersRead))
    {
        Check(streaming.IsSuccessStatusCode && streaming.Content.Headers.ContentType?.MediaType == "video/h264" &&
            streaming.Headers.TransferEncodingChunked == true && streaming.Headers.GetValues("X-Accel-Buffering").Single() == "no",
            "Invalid streaming response headers");
        var bytes = new byte[framed.Length];
        using var firstFrameDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await (await streaming.Content.ReadAsStreamAsync()).ReadExactlyAsync(bytes, firstFrameDeadline.Token);
        Check(bytes.SequenceEqual(framed) && !sendLaterFrames.Task.IsCompleted,
            "Framed bytes changed or were held until the Agent closed");
    }
    sendLaterFrames.TrySetResult();
    await upstreamDisconnected.Task.WaitAsync(TimeSpan.FromSeconds(4));
    Console.WriteLine("PASS session and header checks, Agent binding, commands, and both stream protocols");
    Console.WriteLine("PASS byte-identical frame before upstream completion, then upstream release after downstream disconnect");

    await TestRetiredHlsAsync();
    if (capturePath != null) await TestFmp4Async(capturePath);
}
finally { await lifetime.CancelAsync(); }

async Task TestRetiredHlsAsync()
{
    const string retired = "/api/web-hls/Fixture%20Account/";
    const string viewer = "00000000000000000000000000000001/";
    int previousAgentCalls = agentCalls, previousResolverCalls = resolverCalls;
    foreach (var (method, path) in new[]
    {
        (HttpMethod.Post, retired + "watch"), (HttpMethod.Post, retired + viewer + "close"),
        (HttpMethod.Post, retired + "input"), (HttpMethod.Get, retired + "index.m3u8"),
        (HttpMethod.Get, retired + viewer + "index.m3u8"), (HttpMethod.Get, retired + viewer + "segment-example.ts"),
        (HttpMethod.Get, "/assets/hls.min.js"), (HttpMethod.Get, "/assets/hls-license.txt")
    })
    {
        using var request = Request(method, path);
        request.Headers.Add("X-SoulLink-Web-Viewer", "1");
        request.Headers.Add("X-SoulLink-Web-Input", "1");
        using var response = await http.SendAsync(request);
        Check(response.StatusCode == HttpStatusCode.NotFound, $"Retired {method} {path} did not return 404");
    }
    Check(agentCalls == previousAgentCalls && resolverCalls == previousResolverCalls,
        "A retired HLS route contacted the Agent or resolved a video source");
    Check(!serviceAssembly.GetManifestResourceNames().Any(name => name.StartsWith("WebHls.", StringComparison.Ordinal)),
        "TaskEdit still embeds a retired HLS asset");
    Console.WriteLine("PASS retired HLS routes and assets return 404 without resolving a source or contacting the Agent");
}

async Task TestFmp4Async(string capture)
{
    string path = route + "fmp4";
    await StatusAsync(401, HttpMethod.Get, path, cookie: false);
    await StatusAsync(403, HttpMethod.Get, path, header: false);
    await StatusAsync(409, HttpMethod.Get, path, session: expectedSession + 1);
    reportedProtocol = 1;
    await StatusAsync(409, HttpMethod.Get, path);
    reportedProtocol = 2;
    Check(fmp4Subscriptions == 0, "Rejected requests opened an Agent subscription");
    int initialIdrCalls = idrCalls;
    fmp4Mode = 1;
    var startup = Stopwatch.StartNew();
    using (var request = Request(HttpMethod.Get, path))
    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
    {
        response.EnsureSuccessStatusCode();
        string codec = response.Headers.GetValues("X-SoulLink-Codec").Single();
        Check(codec.StartsWith("avc1.64") && codec.Length == 11 && response.Content.Headers.ContentType?.MediaType == "video/mp4" &&
            response.Headers.TransferEncodingChunked == true && response.Headers.GetValues("X-Accel-Buffering").Single() == "no",
            "Invalid fMP4 response headers");
        using var source = await response.Content.ReadAsStreamAsync();
        using var file = File.Create(capture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await CopyBoxAsync(source, file, "ftyp", deadline.Token);
        await CopyBoxAsync(source, file, "moov", deadline.Token);
        await CopyBoxAsync(source, file, "moof", deadline.Token);
        await CopyBoxAsync(source, file, "mdat", deadline.Token);
        long firstFragmentMs = startup.ElapsedMilliseconds;
        Check(firstFmp4Fragment.TrySetResult(), "First MP4 fragment was not observed while the Agent stream was open");
        await source.CopyToAsync(file, deadline.Token);
        File.WriteAllText(capture + ".json", JsonSerializer.Serialize(new { codec, firstFragmentMs, frameCount = fmp4Frames.Length }));
        Console.WriteLine($"PASS fMP4 codec {codec}; first media fragment after {firstFragmentMs} ms while Agent stays open");
    }
    Check(idrCalls > initialIdrCalls, "fMP4 did not request a random-access point during a long GOP");
    fmp4Mode = 2;
    using (var request = Request(HttpMethod.Get, path))
    using (var response = await http.SendAsync(request))
    {
        response.EnsureSuccessStatusCode();
        byte[] content = await response.Content.ReadAsByteArrayAsync();
        Check(CountFragmentSamples(content) == 18, "Resolution change did not close before relaying the new configuration");
    }
    await WaitUntilAsync(() => fmp4Disconnects == 1, TimeSpan.FromSeconds(4));
    fmp4Mode = 3;
    using (var request = Request(HttpMethod.Get, path))
    using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
    {
        response.EnsureSuccessStatusCode();
        using var source = await response.Content.ReadAsStreamAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        foreach (string box in new[] { "ftyp", "moov", "moof", "mdat" })
            await CopyBoxAsync(source, Stream.Null, box, deadline.Token);
    }
    await WaitUntilAsync(() => fmp4Disconnects == 2, TimeSpan.FromSeconds(4));
    fmp4Mode = 4;
    await StatusAsync(503, HttpMethod.Get, path);
    fmp4Mode = 5;
    await StatusAsync(503, HttpMethod.Get, path);
    fmp4Mode = 0;
    Console.WriteLine("PASS fMP4 auth, legacy rejection, periodic IDR, configuration change, invalid startup, and disconnect cleanup");
}

static byte[][] ReadAnnexBFrames(string path)
{
    var content = File.ReadAllBytes(path);
    var positions = new List<int>();
    for (int i = 0; i < content.Length - 3; i++)
    {
        if (content[i] != 0 || content[i + 1] != 0 || content[i + 2] != 1 || (content[i + 3] & 31) != 9) continue;
        positions.Add(i > 0 && content[i - 1] == 0 ? i - 1 : i);
        i += 3;
    }
    Check(positions.Count > 0 && positions[0] == 0, "FFmpeg fixture did not start with an access unit delimiter");
    positions.Add(content.Length);
    return positions.Take(positions.Count - 1).Select((offset, index) => content[offset..positions[index + 1]]).ToArray();
}

static async Task WriteFramedAsync(Stream output, byte[] frame)
{
    byte[] prefix = new byte[4];
    BinaryPrimitives.WriteInt32BigEndian(prefix, frame.Length);
    await output.WriteAsync(prefix.AsMemory(..2));
    await output.WriteAsync(prefix.AsMemory(2));
    await output.WriteAsync(frame);
}

static async Task CopyBoxAsync(Stream source, Stream destination, string expected, CancellationToken ct)
{
    byte[] header = new byte[8];
    await source.ReadExactlyAsync(header, ct);
    int length = BinaryPrimitives.ReadInt32BigEndian(header);
    Check(length >= 8 && length <= 9 * 1024 * 1024 && Encoding.ASCII.GetString(header, 4, 4) == expected,
        $"Expected fMP4 box {expected}");
    byte[] body = new byte[length - header.Length];
    await source.ReadExactlyAsync(body, ct);
    await destination.WriteAsync(header, ct);
    await destination.WriteAsync(body, ct);
}

static int CountFragmentSamples(byte[] content)
{
    int CountBoxes(int begin, int end)
    {
        int count = 0;
        for (int offset = begin; offset < end;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(content.AsSpan(offset));
            Check(length >= 8 && length <= end - offset, "Invalid fMP4 box boundaries");
            string kind = Encoding.ASCII.GetString(content, offset + 4, 4);
            if (kind is "moof" or "traf") count += CountBoxes(offset + 8, offset + length);
            if (kind == "trun") count += BinaryPrimitives.ReadInt32BigEndian(content.AsSpan(offset + 12));
            offset += length;
        }
        return count;
    }
    return CountBoxes(0, content.Length);
}

static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
{
    using var deadline = new CancellationTokenSource(timeout);
    while (!condition()) await Task.Delay(50, deadline.Token);
}

HttpRequestMessage Request(HttpMethod method, string path, bool cookie = true, bool header = true, HttpContent? content = null,
    int? session = expectedSession)
{
    var request = new HttpRequestMessage(method, path) { Content = content };
    if (cookie) request.Headers.Add("Cookie", mainCookie);
    if (header) request.Headers.Add("X-SoulLink-Web-Stream", "1");
    if (session.HasValue) request.Headers.Add("X-SoulLink-Web-Session", session.Value.ToString(System.Globalization.CultureInfo.InvariantCulture));
    request.Headers.Add("X-SoulLink-Token", "caller-token-must-be-ignored");
    return request;
}

async Task StatusAsync(int status, HttpMethod method, string path, bool cookie = true, bool header = true, HttpContent? content = null,
    int? session = expectedSession)
{
    using var request = Request(method, path, cookie, header, content, session);
    using var response = await http.SendAsync(request);
    Check((int)response.StatusCode == status, $"{method} {path} returned {response.StatusCode}. Expected {status}.");
}

async Task PumpAsync(HttpListener listener, Func<HttpListenerContext, Task> handler)
{
    try
    {
        while (!lifetime.IsCancellationRequested)
        {
            var ctx = await listener.GetContextAsync().WaitAsync(lifetime.Token);
            _ = Task.Run(async () =>
            {
                try { await handler(ctx); }
                catch (Exception ex) { Console.Error.WriteLine(ex); ctx.Response.Abort(); }
            }, lifetime.Token);
        }
    }
    catch (OperationCanceledException) { }
}

static int BindPorts(params HttpListener[] listeners)
{
    for (int attempt = 0; attempt < 10; attempt++)
    {
        int port = Random.Shared.Next(52000, 65000);
        try
        {
            for (int i = 0; i < listeners.Length; i++)
            {
                listeners[i].Prefixes.Add($"http://127.0.0.1:{port + i}/");
                listeners[i].Start();
            }
            return port;
        }
        catch (HttpListenerException ex) when (ex.ErrorCode is 32 or 183 or 10048)
        {
            foreach (var listener in listeners)
            {
                if (listener.IsListening) listener.Stop();
                listener.Prefixes.Clear();
            }
        }
    }
    throw new InvalidOperationException("Could not bind test listeners");
}

static async Task JsonAsync(HttpListenerContext ctx, object value)
{
    var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
    ctx.Response.ContentType = "application/json";
    ctx.Response.ContentLength64 = bytes.Length;
    await ctx.Response.OutputStream.WriteAsync(bytes);
    ctx.Response.Close();
}

static void Check(bool result, string message)
{
    if (!result) throw new InvalidOperationException(message);
}
'@ | Set-Content -LiteralPath "$fixture/Program.cs"
    $probeArgs = @("$fixture/build/bin/SoulLink.TaskEdit/release/SoulLink.TaskEdit.dll")
    if ($Fmp4Capture -or $Fmp4Only) { $probeArgs += @($capture, "$fixture/original.h264", "$fixture/changed.h264") }
    dotnet run --project "$fixture/Probe.csproj" -- @probeArgs
    if ($LASTEXITCODE) { throw 'Web stream fixture failed' }
    if ($Fmp4Capture -or $Fmp4Only) {
        $probe = ffprobe -v error -show_entries 'stream=codec_name,width,height,has_b_frames,time_base:packet=pts,dts,duration,flags' -of json $capture |
            Out-String | ConvertFrom-Json
        if ($LASTEXITCODE) { throw 'ffprobe failed' }
        $stream = $probe.streams[0]
        $meta = Get-Content -LiteralPath "$capture.json" -Raw | ConvertFrom-Json
        if ($stream.codec_name -ne 'h264' -or $stream.width -ne 322 -or $stream.height -ne 182 -or
            $stream.has_b_frames -ne 0 -or $stream.time_base -ne '1/90000' -or
            $probe.packets.Count -ne $meta.frameCount -or $probe.packets[0].flags -notlike 'K*') {
            throw 'ffprobe rejected fMP4 stream geometry, clock, keyframe, or frame count'
        }
        $previousDts = -1
        foreach ($packet in $probe.packets) {
            if ([long]$packet.dts -le $previousDts -or $packet.pts -ne $packet.dts -or [long]$packet.duration -le 0) {
                throw 'ffprobe found invalid or unordered fMP4 sample timestamps'
            }
            $previousDts = [long]$packet.dts
        }
        ffmpeg -v error -xerror -i $capture -fps_mode passthrough -enc_time_base 1:90000 -f null NUL
        if ($LASTEXITCODE) { throw 'Could not decode every relay video frame' }
        Write-Output "PASS ffprobe decoded geometry $($stream.width)x$($stream.height), $($probe.packets.Count) ordered frames, 90 kHz clock"
        if ($Fmp4Capture) { Write-Output "CAPTURE=$capture" }
    }
} finally {
    $resolved = (Resolve-Path -LiteralPath $fixture).Path
    if ([IO.Path]::GetDirectoryName($resolved) -eq $temp.TrimEnd([IO.Path]::DirectorySeparatorChar) -and $resolved -eq $fixture) {
        Remove-Item -LiteralPath $resolved -Recurse -Force
    }
}
