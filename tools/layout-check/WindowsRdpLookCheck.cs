using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SoulLink.Services;

// Exercise a built desktop assembly without connecting to a real session or moving the cursor.
// Pass --baseline when running the same inputs against the 7.24.0 release.
internal static class WindowsRdpLookCheck
{
    private const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;
    private static readonly Type Mouse = typeof(RawMouseInput);
    private static readonly MethodInfo Dispatch = Mouse.GetMethod("DispatchMouse", BindingFlags.NonPublic | BindingFlags.Static)!;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int metric);

    private static void Check(bool ok, string name)
    {
        if (!ok) throw new InvalidOperationException(name);
        Console.WriteLine("PASS " + name);
    }

    private static void Packet(int device, ushort flags, int x, int y, uint buttons = 0)
        => Dispatch.Invoke(null, [(IntPtr)device, flags, buttons, x, y]);

    [STAThread]
    public static void Main(string[] args)
    {
        bool baseline = args.SequenceEqual(["--baseline"]);
        var raw = (RawMouseInput)Activator.CreateInstance(Mouse, nonPublic: true)!;
        using var registration = raw;
        var deltas = new List<(int, int)>();
        raw.Moved = (x,y) => deltas.Add((x,y));
        var optIn = Mouse.GetProperty("WindowsRdpMotion", Internal);
        Check(raw.Start(), "isolated raw input receiver");
        Packet(1, 1, 1200, 3500);
        Packet(1, 1, 1850, 4400);
        Check(deltas.Count == 0, "other backends ignore absolute motion");
        Packet(1, 0, 5, -7);
        Check(deltas.SequenceEqual([(5,-7)]), "native relative motion unchanged");
        deltas.Clear();
        raw.Stop();
        if (!baseline) optIn!.SetValue(raw,true);
        Check(raw.Start(), "new capture");
        Packet(0, 1, 30000, 20000);
        Check(deltas.Count == 0, "first absolute position only seeds origin");
        Packet(0, 1, 32000, 18000);
        if (baseline)
        {
            Check(deltas.Count == 0, "reproduced 7.24.0 loss of absolute movement");
            return;
        }
        static int Pixels(int n, int metric) => (int)Math.Round(n * (GetSystemMetrics(metric)-1) / 65535.0);
        var expected = (Pixels(32000,0)-Pixels(30000,0),Pixels(18000,1)-Pixels(20000,1));
        Check(deltas.SequenceEqual([expected]) && expected.Item1 > 0 && expected.Item2 < 0, "absolute becomes signed relative pixels");
        Packet(0, 1, 32000, 18000);
        Packet(2, 1, 50000, 40000);
        Packet(2, 3, 10000, 20000);
        Check(deltas.Count == 1, "still, device change and monitor change cannot jump");
        Packet(2, 3, 12000, 19000);
        Check(deltas.Last() == (Pixels(12000,78)-Pixels(10000,78), Pixels(19000,79)-Pixels(20000,79)),
            "virtual desktop coordinates");
        Packet(2, 0, -4, 8);
        Packet(2, 1, 45000, 30000);
        Check(deltas.Count == 3 && deltas.Last() == (-4,8), "switch back to relative without double movement");
        Packet(2, 1, -1, 100);
        Packet(2, 1, 60000, 25000);
        Check(deltas.Count == 3, "bad sample breaks continuity");
        raw.Stop();
        Packet(2, 1, 50000, 22000);
        Check(raw.Start(), "capture can resume");
        Packet(2, 1, 2500, 2100);
        Check(deltas.Count == 3, "no delta across release and re-entry");
        var refresh = Mouse.GetMethod("RefreshMotionReceiver", Internal)!;
        Check((bool)refresh.Invoke(raw,null)!, "live capture can refresh receiver");
        SoftwareMovementCheck();
        CursorPolicy(typeof(RawMouseInput).Assembly);
        if (args is ["--agent", var agentPath])
            CursorPolicy(Assembly.LoadFrom(Path.GetFullPath(agentPath)));
        RelayCheck(raw);
        raw.Stop();
        Check(!(bool)refresh.Invoke(raw,null)!, "retired capture cannot reclaim receiver");
    }

    private static void SoftwareMovementCheck()
    {
        var type = Mouse.Assembly.GetType("SoulLink.Services.WindowsRdpLookMotion",true)!;
        var motion = Activator.CreateInstance(type, nonPublic:true)!;
        bool Move(int x,int y,long time) => (bool)type.GetMethod("Move",Internal)!.Invoke(motion,[x,y,time])!;
        void Raw(long time) => type.GetMethod("Raw",Internal)!.Invoke(motion,[time]);
        (int,int) Take(long time) => ((int,int))type.GetMethod("Take",Internal)!.Invoke(motion,[time])!;
        Check(!Move(1900,100,100) && Move(1910,110,101) && !Move(1940,130,103) &&
            !Move(2000,140,104) && Take(109)==(100,40), "one software batch includes crossing and beyond the right edge");
        Check(Move(1925,110,120) && !Move(1830,70,124) && Take(130)==(-170,-70),
            "continuous return without recentering");
        Check(!Move(1830,70,134), "stationary software coordinates do not turn");
        Check(Move(1831,74,140),"simulated then raw");
        Raw(142);
        Check(Take(149)==(0,0) && !Move(1832,77,151), "raw replaces matching simulated input in either order");
        Check(!Move(-270,80,230) && Move(-275,88,231) && Take(240)==(-5,8), "new virtual origin after physical input");
        Check(Move(-220,98,250) && Take(601)==(0,0) && !Move(-500,220,602), "stalled UI drops stale batch and resets origin");
    }

    private static void CursorPolicy(Assembly image)
    {
        var method=image.GetType("SoulLink.Relay.RelayAgent",true)!
            .GetMethod("NeedsSoftwareLook",BindingFlags.Static|BindingFlags.NonPublic)!;
        bool Allow(bool valid,int flags)=>(bool)method.Invoke(null,[valid,flags])!;
        Check(Allow(true,0) && !Allow(true,1) && !Allow(true,2) && !Allow(false,0),
            image.GetName().Name + " leaves visible, suppressed and unknown cursors untouched");
    }

    private static void RelayCheck(RawMouseInput raw)
    {
        // Use the real client serializer and sender with a memory-backed stream instead of a live pipe.
        var client = new RelayClient("look-check",-1);
        using var cts = new CancellationTokenSource();
        using var stream = new MemoryStream();
        using var writer = new StreamWriter(stream,new UTF8Encoding(false),leaveOpen:true){ AutoFlush=true };
        using var reader = new StreamReader(Stream.Null);
        var t = typeof(RelayClient);
        void Set(string field, object value) => t.GetField(field,Internal)!.SetValue(client,value);
        Set("_cts",cts); Set("_writer",writer); Set("_reader",reader);
        var connected = t.GetProperty(nameof(RelayClient.IsConnected))!;
        connected.SetValue(client,true);
        var sender=(Task)t.GetMethod("ProcessRequestsAsync",Internal)!.Invoke(client,null)!;
        var input = new SessionInput(client,ownsRelay:false);
        using var queue=new LookInputQueue(()=>input,()=>1);
        raw.Moved=queue.EnqueueMove;
        Packet(3, 1, 28000, 29000);
        Packet(3, 1, 30000, 27000);
        Check(SpinWait.SpinUntil(()=>queue.Statistics.moves == 1,3000), "actual relay accepted movement");
        using var message=JsonDocument.Parse(stream.ToArray());
        var cmd=message.RootElement;
        Check(cmd.GetProperty("Cmd").GetString()=="moverel" && cmd.GetProperty("NoReply").GetBoolean() &&
            cmd.GetProperty("Dx").GetInt32()>0 && cmd.GetProperty("Dy").GetInt32()<0, "one-way moverel payload");
        var failed=typeof(LookInputQueue).GetProperty("ConsecutiveMoveFailures",Internal)!;
        int Failures() => (int)failed.GetValue(queue)!;
        connected.SetValue(client,false);
        for(int i=1;i<=3;i++)
        {
            Packet(3,0,1,1);
            Check(SpinWait.SpinUntil(()=>Failures()==i,2000), "write failure observed " + i);
        }
        connected.SetValue(client,true);
        Packet(3,0,1,1);
        Check(SpinWait.SpinUntil(()=>queue.Statistics.moves==2 && Failures()==0,2000), "successful movement clears transient failures");
        queue.Dispose();
        Check(queue.Completion.Wait(2000),"queue stopped");
        client.Dispose();
        Check(sender.Wait(2000),"sender stopped");
    }
}
