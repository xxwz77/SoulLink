using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace AntdRdpDemo;

public sealed class MainForm : AntdUI.Window
{
    private const string ClsidV9 = "{54D38BF7-B1EF-4479-9674-1BD6EA465258}";
    private const string ClsidV10 = "{A3BC03A0-041D-42E3-AD22-882B7865C9C5}";

    private readonly AntdUI.PageHeader _header;
    private readonly AntdUI.Input _txtHost;
    private readonly AntdUI.Input _txtUser;
    private readonly AntdUI.Input _txtPass;
    private readonly AntdUI.Button _btnConnect;
    private readonly AntdUI.Button _btnTheme;
    private readonly Panel _rdpContainer;
    private RdpAxHost? _ax;

    public MainForm()
    {
        Text = "SoulLink · AntdUI + mstscax 验证";
        Size = new Size(1280, 820);
        MinimumSize = new Size(960, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(8, 10, 16);

        _header = new AntdUI.PageHeader
        {
            Dock = DockStyle.Top,
            Height = 46,
            Text = "SoulLink · AntdUI 原生宿主验证",
            ShowButton = true,
            UseTitleFont = true
        };

        var toolbar = new AntdUI.Panel
        {
            Dock = DockStyle.Top,
            Height = 52,
            Padding = new Padding(12, 8, 12, 8),
            Radius = 8
        };

        _txtHost = new AntdUI.Input
        {
            Text = "127.0.0.2",
            PlaceholderText = "RDP 地址",
            Size = new Size(150, 34),
            Location = new Point(12, 9)
        };
        _txtUser = new AntdUI.Input
        {
            Text = "bgi",
            PlaceholderText = "用户名",
            Size = new Size(120, 34),
            Location = new Point(170, 9)
        };
        _txtPass = new AntdUI.Input
        {
            PlaceholderText = "密码（已登录可留空）",
            UseSystemPasswordChar = true,
            Size = new Size(160, 34),
            Location = new Point(298, 9)
        };
        _btnConnect = new AntdUI.Button
        {
            Text = "连接画面",
            Type = AntdUI.TTypeMini.Primary,
            Size = new Size(100, 34),
            Location = new Point(468, 9)
        };
        _btnTheme = new AntdUI.Button
        {
            Text = "切换深浅主题",
            Size = new Size(116, 34),
            Location = new Point(576, 9)
        };

        _btnConnect.Click += (_, _) => ConnectRdp();
        _btnTheme.Click += (_, _) =>
        {
            AntdUI.Config.IsDark = !AntdUI.Config.IsDark;
            BackColor = AntdUI.Config.IsDark ? Color.FromArgb(8, 10, 16) : Color.FromArgb(236, 239, 246);
            Refresh();
        };

        toolbar.Controls.AddRange(new Control[] { _txtHost, _txtUser, _txtPass, _btnConnect, _btnTheme });

        _rdpContainer = new Panel
        {
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(9, 11, 17),
            Padding = new Padding(1)
        };

        Controls.Add(_rdpContainer);
        Controls.Add(toolbar);
        Controls.Add(_header);
    }

    private void ConnectRdp()
    {
        try
        {
            if (_ax != null)
            {
                try
                {
                    dynamic? old = _ax.Ocx;
                    if (old != null && (int)old.Connected == 1) old.Disconnect();
                }
                catch { }
                _rdpContainer.Controls.Remove(_ax);
                _ax.Dispose();
                _ax = null;
            }

            RdpAxHost? created = null;
            foreach (var clsid in new[] { ClsidV9, ClsidV10 })
            {
                var cand = new RdpAxHost(clsid)
                {
                    Dock = DockStyle.Fill,
                    BackColor = Color.FromArgb(9, 11, 17)
                };
                _rdpContainer.Controls.Add(cand);
                cand.CreateControl();
                if (cand.Ocx != null)
                {
                    created = cand;
                    break;
                }
                _rdpContainer.Controls.Remove(cand);
                cand.Dispose();
            }

            if (created?.Ocx == null)
            {
                AntdUI.Message.error(this, "无法创建 mstscax ActiveX 控件");
                return;
            }

            _ax = created;
            dynamic ocx = _ax.Ocx;
            ocx.Server = _txtHost.Text.Trim();
            ocx.UserName = _txtUser.Text.Trim();
            ocx.ColorDepth = 32;
            ocx.DesktopWidth = Math.Max(800, _rdpContainer.ClientSize.Width);
            ocx.DesktopHeight = Math.Max(600, _rdpContainer.ClientSize.Height);
            try { ocx.AdvancedSettings2.SmartSizing = true; } catch { }
            try { ocx.AdvancedSettings9.AuthenticationLevel = 0; } catch { }
            if (!string.IsNullOrEmpty(_txtPass.Text))
            {
                try { ((IMsTscNonScriptable)ocx).ClearTextPassword = _txtPass.Text; } catch { }
            }
            ocx.Connect();
            AntdUI.Message.info(this, "正在连接 " + _txtHost.Text.Trim());
        }
        catch (Exception ex)
        {
            AntdUI.Message.error(this, ex.Message);
        }
    }

    private sealed class RdpAxHost : AxHost
    {
        public object? Ocx { get; private set; }
        public RdpAxHost(string clsid) : base(clsid) { }
        protected override void AttachInterfaces()
        {
            try { Ocx = GetOcx(); } catch { Ocx = null; }
        }
    }

    [ComImport, Guid("C1E6743A-41C1-4A74-832A-0DD06C1C7A0E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMsTscNonScriptable
    {
        string ClearTextPassword { set; }
    }
}
