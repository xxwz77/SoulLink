using System;
using System.IO;

namespace SoulLink.Agent
{
    // ★ t7a 无 UI 注入代理入口：复刻主程序 App.xaml.cs:69-166 的 --agent / --relay 分流。
    //   · 无参数且文件名为 SoulLink.Agent.exe → 手动代理（双击即用）
    //   · --agent → 手动代理
    //   · --relay <pipe> → 注入代理（Broker / 计划任务投送，参数契约含 --require-elevated / --deploy-nonce）
    public static class Program
    {
        public static int Main(string[] args)
        {
            try
            {
                if ((args == null || args.Length == 0)
                    && string.Equals(Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? ""),
                        "SoulLink.Agent", StringComparison.OrdinalIgnoreCase))
                {
                    return LanAgent.RunIfConfigured() ?? Services.ManualAgent.Run(Array.Empty<string>());
                }

                if (args != null && args.Length >= 1 && args[0].Equals("--agent", StringComparison.OrdinalIgnoreCase))
                {
                    return (args.Length == 1 ? LanAgent.RunIfConfigured() : null) ?? Services.ManualAgent.Run(args);
                }

                if (args != null && args.Length >= 1 && args[0].Equals("--lan-check", StringComparison.OrdinalIgnoreCase))
                {
                    if (args.Length == 1) return LanAgent.Check(quiet: false);
                    if (args.Length == 2 && args[1].Equals("--quiet", StringComparison.OrdinalIgnoreCase))
                        return LanAgent.Check(quiet: true);
                    return 2;
                }

                if (args != null && args.Length >= 1 && args[0].Equals("--relay", StringComparison.OrdinalIgnoreCase))
                {
                    return Relay.RelayAgent.Run(args);
                }

                if (args != null && args.Length >= 1 && args[0] == Relay.SessionExplorer.MenuInvokeArgument)
                    return Relay.SessionExplorerMenu.RunInvocation(args);

                if (args != null && args.Length >= 1 && args[0] == Relay.SessionProgramLaunch.BatChildArgument)
                    return Relay.SessionProgramLaunch.RunBatChild(args);

                if (args != null && args.Length >= 1 && args[0] == Relay.BgiSessionLaunch.ScheduledBootstrapArgument)
                    return Relay.BgiSessionLaunch.RunScheduledBootstrap(args);

                if (args != null && args.Length >= 1 && args[0] is Relay.BgiSessionLaunch.HelperArgument
                        or Relay.BgiSessionLaunch.RunAsHelperArgument or Relay.SessionProgramLaunch.HelperArgument)
                {
                    int result = 5;
                    var thread = new System.Threading.Thread(() =>
                    {
                        try { result = args[0] == Relay.SessionProgramLaunch.HelperArgument
                            ? Relay.SessionProgramLaunch.RunHelper(args) : Relay.BgiSessionLaunch.RunHelper(args); }
                        catch { result = 5; }
                    });
                    thread.SetApartmentState(System.Threading.ApartmentState.STA);
                    thread.Start();
                    thread.Join();
                    return result;
                }

                if (args != null && args.Length >= 1 && args[0] is Relay.SessionExplorer.HelperArgument
                        or Relay.SessionExplorer.MenuLeaseArgument)
                {
                    int result = 5;
                    var thread = new System.Threading.Thread(() =>
                    {
                        try { result = Relay.SessionExplorer.RunHelper(args); }
                        catch { result = 5; }
                    });
                    thread.SetApartmentState(System.Threading.ApartmentState.STA);
                    thread.Start();
                    thread.Join();
                    return result;
                }

                return 2;
            }
            catch (Exception ex)
            {
                try
                {
                    File.WriteAllText(
                        Path.Combine(Path.GetTempPath(), "soullink-agent-crash.log"),
                        ex.ToString());
                }
                catch { }
                return 1;
            }
        }
    }
}
