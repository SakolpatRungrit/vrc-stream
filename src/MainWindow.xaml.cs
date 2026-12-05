using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace VRCStream;

public partial class MainWindow : Window
{
    static readonly Brush Red = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
    static readonly Brush HintGray = new SolidColorBrush(Color.FromRgb(0x5E, 0x76, 0x86));
    static readonly Brush Green = new SolidColorBrush(Color.FromRgb(0x3D, 0xD6, 0x8C));
    static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(0xF5, 0xA5, 0x24));
    static readonly Brush Ink = new SolidColorBrush(Color.FromRgb(0x04, 0x13, 0x1A));
    static readonly string[] Modes = { "Fast", "Compatible" };
    const int Port = 8554;

    readonly Settings settings = Settings.Load();
    readonly Streamer streamer = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DoubleAnimation pulse = new(1, 0.25, TimeSpan.FromMilliseconds(700))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
    readonly Brush goBrush;

    string encoder = "", link = "", hint = "", state = "";
    long lastBytes;
    bool polling;

    public MainWindow()
    {
        InitializeComponent();
        goBrush = GoBtn.Background;

        ResCombo.ItemsSource = new[] { "Native", "1440p", "1080p", "720p" };
        FpsCombo.ItemsSource = new[] { 60, 30 };
        RateCombo.ItemsSource = new[] { 6, 8, 12, 16, 20 };
        ResCombo.SelectedItem = settings.Resolution;
        if (ResCombo.SelectedIndex < 0) ResCombo.SelectedItem = "1080p";
        FpsCombo.SelectedItem = settings.Fps;
        if (FpsCombo.SelectedIndex < 0) FpsCombo.SelectedItem = 60;
        RateCombo.SelectedItem = settings.BitrateMbps;
        if (RateCombo.SelectedIndex < 0) RateCombo.SelectedItem = 12;
        AudioSwitch.IsChecked = settings.Audio;
        ModeCombo.ItemsSource = new[] { "Fast  ·  GPU zero-copy", "Compatible  ·  NV12 like OBS" };
        ModeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, settings.Mode));

        streamer.FpsChanged += fps => Dispatcher.InvokeAsync(() => FpsText.Text = fps.ToString("0"));
        streamer.Died += msg => Dispatcher.InvokeAsync(() => OnDied(msg));

        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        RefreshSources();
        try
        {
            streamer.StartServer();
            EncoderChip.Text = "DETECTING GPU…";
            encoder = settings.Encoder != "" ? settings.Encoder : await Task.Run(() => Streamer.DetectEncoder());
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't start.\n\n{ex.Message}\n\nKeep the 'tools' folder next to VRCStream.exe.", "VRC Stream");
            Close();
            return;
        }
        settings.Encoder = encoder;
        EncoderChip.Text = encoder switch
        {
            "h264_nvenc" => "NVIDIA NVENC",
            "h264_amf" => "AMD AMF",
            "h264_qsv" => "INTEL QUICKSYNC",
            _ => "CPU x264",
        };
        await SetupNetwork();
        timer.Tick += async (_, _) => await Poll();
        timer.Start();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        timer.Stop();
        SaveUi();
        streamer.Dispose();
        Task.Run(() => Upnp.Unmap(Port)).Wait(3000);   // close the router port again
    }

    // ---------- actions ----------

    async void Go_Click(object sender, RoutedEventArgs e)
    {
        if (streamer.Live)
        {
            streamer.Stop();
            await Refresh();
            return;
        }
        if (SourceCombo.SelectedItem is not CaptureSource src) { ShowError("Pick something to share first."); return; }

        SaveUi();
        Hint.Foreground = HintGray;
        Hint.Text = hint;
        try { streamer.Start(src, settings, encoder); }
        catch (Exception ex) { ShowError(ex.Message); return; }
        CopyLink();
        await Refresh();
    }

    void OnDied(string msg)
    {
        ShowError($"Stream stopped: {msg}\nDetails: {Streamer.LogPath}");
        _ = Refresh();
    }

    void Copy_Click(object sender, RoutedEventArgs e) => CopyLink();
    void Refresh_Click(object sender, RoutedEventArgs e) => RefreshSources();
    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Title_MouseDown(object sender, MouseButtonEventArgs e) => DragMove();

    // ---------- helpers ----------

    void RefreshSources()
    {
        var list = Sources.List(new WindowInteropHelper(this).Handle);
        SourceCombo.ItemsSource = list;
        SourceCombo.SelectedItem = list.FirstOrDefault(s => s.Key == settings.SourceKey) ?? list.FirstOrDefault();
    }

    void SaveUi()
    {
        if (SourceCombo.SelectedItem is CaptureSource s) settings.SourceKey = s.Key;
        settings.Resolution = ResCombo.SelectedItem as string ?? "1080p";
        settings.Fps = FpsCombo.SelectedItem as int? ?? 60;
        settings.BitrateMbps = RateCombo.SelectedItem as int? ?? 12;
        settings.Audio = AudioSwitch.IsChecked == true;
        settings.Mode = Modes[Math.Max(0, ModeCombo.SelectedIndex)];
        settings.Save();
    }

    async void CopyLink()
    {
        try { Clipboard.SetText(link); } catch { return; }   // clipboard can be locked by another app
        CopyBtn.Content = "Copied ✓";
        await Task.Delay(1500);
        CopyBtn.Content = "Copy";
    }

    /// Public-IP link + automatic router port opening, with a plain-language verdict on whether friends can connect.
    async Task SetupNetwork()
    {
        SetNet("Checking your network…", HintGray);
        string lan = LanIp();
        var publicIp = http.GetStringAsync("https://api.ipify.org");
        string why = "";
        string? routerIp = await Task.Run(() => Upnp.Map(Port, lan, out why));
        string pub;
        try { pub = (await publicIp).Trim(); }
        catch
        {
            SetNet("Can't reach the internet - check your connection, then restart the app.", Red);
            return;
        }

        link = $"rtspt://{pub}:{Port}/{settings.StreamPath}";
        LinkBox.Text = link;
        hint = "Everyone watching needs 'Allow Untrusted URLs' on in VRChat. Paste the link into an AVPro video player. " +
               "Public instances only play it if the world allows your address.";
        Hint.Foreground = HintGray;
        Hint.Text = hint;

        if (!settings.FirewallRuleAdded) { settings.FirewallRuleAdded = AddFirewallRule(); settings.Save(); }

        if (routerIp == null)
            SetNet($"Couldn't open the port automatically ({why}). Or forward TCP {Port} to {lan} in your router settings.", Amber);
        else if (routerIp != pub)
            SetNet($"Your router's internet address ({routerIp}) isn't your public one ({pub}): your ISP uses CGNAT or you have two routers. " +
                   "Friends can't reach you directly - ask your ISP for a public IP.", Red);
        else if (!await CanReach(pub, Port))
            SetNet("Port open, so friends can connect - but your router can't loop back, so your own VRChat may not play this link.", Amber);
        else
            SetNet($"Ready for friends - port {Port} opened on your router automatically.", Green);
    }

    void SetNet(string text, Brush color)
    {
        NetText.Text = text;
        NetDot.Fill = color;
    }

    static async Task<bool> CanReach(string host, int port)
    {
        using var tcp = new TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { await tcp.ConnectAsync(host, port, cts.Token); return true; }
        catch { return false; }
    }

    async Task Refresh()
    {
        state = "";   // force SetState to redraw
        await Poll();
    }

    async Task Poll()
    {
        if (polling) return;
        polling = true;
        bool up = false, ready = false;
        int viewers = 0;
        long bytes = 0;
        try
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:9997/v3/paths/list"));
            up = true;
            foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                if (it.GetProperty("name").GetString() != settings.StreamPath) continue;
                // "ready" on older MediaMTX, "online" on newer
                ready = (it.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True) ||
                        (it.TryGetProperty("online", out var o) && o.ValueKind == JsonValueKind.True);
                if (!ready) continue;
                viewers = it.TryGetProperty("readers", out var rd) && rd.ValueKind == JsonValueKind.Array ? rd.GetArrayLength() : 0;
                bytes = it.TryGetProperty("bytesReceived", out var b) ? b.GetInt64() : 0;
            }
        }
        catch { }
        finally { polling = false; }

        ViewersText.Text = viewers.ToString();
        RateText.Text = ready && lastBytes > 0 ? ((bytes - lastBytes) * 8 / 1e6).ToString("0.0") : "0.0";
        lastBytes = ready ? bytes : 0;
        if (!streamer.Live) FpsText.Text = "0";
        SetState(!up ? "down" : ready ? "live" : streamer.Live ? "connecting" : "ready");
    }

    void SetState(string s)
    {
        if (s == state) return;   // don't restart the pulse every tick
        state = s;
        var (text, color, pulsing) = s switch
        {
            "down" => ("SERVER OFFLINE", Color.FromRgb(0xE5, 0x48, 0x4D), false),
            "ready" => ("READY", Color.FromRgb(0x3D, 0xD6, 0x8C), false),
            "connecting" => ("CONNECTING", Color.FromRgb(0xF5, 0xA5, 0x24), true),
            _ => ("LIVE", Color.FromRgb(0x22, 0xE1, 0xFF), true),
        };
        StatusText.Text = text;
        Dot.Fill = new SolidColorBrush(color);
        Dot.BeginAnimation(OpacityProperty, pulsing ? pulse : null);

        bool active = streamer.Live;
        GoBtn.Content = active ? "END STREAM" : "GO LIVE";
        GoBtn.Background = active ? Red : goBrush;
        GoBtn.Foreground = active ? Brushes.White : Ink;   // dark text keeps contrast on the bright cyan
        GoBtn.IsEnabled = s != "down";
        SettingsPanel.IsEnabled = !active;
    }

    void ShowError(string msg)
    {
        Hint.Foreground = Red;
        Hint.Text = msg;
    }

    static string LanIp()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var ipp = ni.GetIPProperties();
            // the adapter with a real IPv4 gateway is the home network (skips VPNs like Tailscale)
            if (!ipp.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any))) continue;
            var ip = ipp.UnicastAddresses.FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);
            if (ip != null) return ip.Address.ToString();
        }
        return "127.0.0.1";
    }

    static bool AddFirewallRule()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("netsh",
                "advfirewall firewall add rule name=\"VRC Stream\" dir=in action=allow protocol=TCP localport=8554")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            p?.WaitForExit();
            return p?.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }   // user declined the admin prompt
    }
}
