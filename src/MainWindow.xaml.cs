using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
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
    static readonly string[] Modes = { "Fast", "Compatible", "CPU" };
    const int Port = 8554;   // MediaMTX on this PC
    int mappedPort;           // router port we opened via UPnP
    int netRun;               // newest SetupNetwork call; older ones bail out
    int ExtPort => settings.PublicPort is > 0 and < 65536 ? settings.PublicPort : Port;

    readonly Settings settings = Settings.Load();
    readonly Streamer streamer = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DoubleAnimation pulse = new(1, 0.25, TimeSpan.FromMilliseconds(700))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };
    readonly Brush goBrush;

    string encoder = "", link = "", hint = "", state = "", encoderNote = "";
    long lastBytes;
    bool polling;

    public MainWindow()
    {
        InitializeComponent();
        goBrush = GoBtn.Background;
        var v = typeof(App).Assembly.GetName().Version!;
        TitleText.Text = $"VRC Stream  v{v.Major}.{v.Minor}.{v.Build}";

        ResCombo.ItemsSource = new[] { "Native", "1440p", "1080p", "720p" };
        FpsCombo.ItemsSource = new[] { 60, 30 };
        RateCombo.ItemsSource = new[] { 6, 8, 12, 16, 20 };
        ResCombo.SelectedItem = settings.Resolution;
        if (ResCombo.SelectedIndex < 0) ResCombo.SelectedItem = "1080p";
        FpsCombo.SelectedItem = settings.Fps;
        if (FpsCombo.SelectedIndex < 0) FpsCombo.SelectedItem = 60;
        RateCombo.SelectedItem = settings.BitrateMbps;
        if (RateCombo.SelectedIndex < 0) RateCombo.SelectedItem = 8;
        RefreshAudio();
        ModeCombo.ItemsSource = new[] { "Fast  ·  GPU zero-copy", "Compatible  ·  NV12 like OBS", "CPU  ·  x264, leaves the GPU to VR" };
        ModeCombo.SelectedIndex = Math.Max(0, Array.IndexOf(Modes, settings.Mode));
        HostBox.Text = settings.PublicHost;
        PortBox.Text = settings.PublicPort.ToString();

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
            string nvencError = "";
            encoder = await Task.Run(() => Streamer.DetectEncoder(out nvencError));
            if (nvencError != "") encoderNote = $"\nNVIDIA encoder unavailable: {nvencError}";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't start.\n\n{ex.Message}\n\nKeep the 'tools' folder next to VRCStream.exe.", "VRC Stream");
            Close();
            return;
        }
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
        if (mappedPort != 0) Task.Run(() => Upnp.Unmap(mappedPort)).Wait(3000);   // close the router port again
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
        int audioPid = settings.AudioApp switch { "" => -1, "*" => 0, var app => AppAudioCapture.FindPid(app) };
        if (audioPid == 0 && settings.AudioApp != "*") { ShowError($"{AudioCombo.SelectedItem} isn't running - start it, or pick other audio."); return; }
        Hint.Foreground = HintGray;
        Hint.Text = hint;
        try { streamer.Start(src, settings, encoder, audioPid); }
        catch (Exception ex)
        {
            var errorLog = Path.Combine(Settings.Dir, "error.log");
            File.WriteAllText(errorLog, ex.ToString());   // full stack trace for bug reports
            ShowError($"{ex.Message}\nDetails: {errorLog}");
            return;
        }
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

    void RefreshAudio()
    {
        string keep = (AudioCombo.SelectedItem as AudioApp)?.Name ?? settings.AudioApp;
        var list = new List<AudioApp> { new("", "Off"), new("*", "All PC audio") };
        try { list.AddRange(AppAudioCapture.Playing()); } catch { }   // no output device
        if (list.All(a => a.Name != keep)) list.Add(new(keep, keep));   // remembered app that is quiet right now
        AudioCombo.ItemsSource = list;
        AudioCombo.SelectedItem = list.First(a => a.Name == keep);
    }

    // Re-list apps each time the menu is opened by mouse, so newly playing apps show up.
    void Audio_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!AudioCombo.IsDropDownOpen) RefreshAudio();
    }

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
        settings.BitrateMbps = RateCombo.SelectedItem as int? ?? 8;
        settings.AudioApp = (AudioCombo.SelectedItem as AudioApp)?.Name ?? "*";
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
        int run = ++netRun;
        SetNet("Checking your network…", HintGray);
        string lan = LanIp();
        int ext = ExtPort;
        bool custom = settings.PublicHost != "";

        if (mappedPort != 0 && mappedPort != ext) { int old = mappedPort; await Task.Run(() => Upnp.Unmap(old)); }
        string why = "";
        string? routerIp = await Task.Run(() => Upnp.Map(ext, Port, lan, out why));
        if (run != netRun)   // settings changed while we waited: undo our mapping unless the newer run uses the same port
        {
            if (routerIp != null && ext != ExtPort) await Task.Run(() => Upnp.Unmap(ext));
            return;
        }
        if (routerIp != null) mappedPort = ext;

        string host = settings.PublicHost;
        if (!custom)
        {
            try { host = (await http.GetStringAsync("https://api.ipify.org")).Trim(); }
            catch { if (run == netRun) SetNet("Can't reach the internet - check your connection, then restart the app.", Red); return; }
            if (run != netRun) return;
        }

        link = $"rtspt://{host}:{ext}/{settings.StreamPath}";
        LinkBox.Text = link;
        hint = "Everyone watching needs 'Allow Untrusted URLs' on in VRChat. Paste the link into an AVPro video player. " +
               "Public instances only play it if the world allows your address." + encoderNote;
        Hint.Foreground = HintGray;
        Hint.Text = hint;

        if (!settings.FirewallRuleAdded) { settings.FirewallRuleAdded = AddFirewallRule(); settings.Save(); }

        if (routerIp == null)
            SetNet($"Couldn't open the port automatically ({why}). In your router, forward TCP {ext} to {lan} port {Port}.", Amber);
        else if (!custom && routerIp != host)
            SetNet($"Your ISP uses CGNAT (router {routerIp}, internet sees {host}), so this address can't be reached from outside. " +
                   "Use your ISP's DDNS port service (e.g. 3BB DDNS) and enter its address and port below.", Red);
        else if (await CanReach(host, ext))
        {
            if (run == netRun) SetNet($"Ready for friends - port {ext} forwards to this PC.", Green);
        }
        else if (run != netRun) return;
        else if (custom)
            SetNet($"Router forwards {ext} to this PC. Make sure port {ext} is switched on in your DDNS service, then have a friend test the link " +
                   "(your own PC often can't test it from inside).", Amber);
        else
            SetNet("Port open, so friends can connect - but your router can't loop back, so your own VRChat may not play this link.", Amber);
    }

    async void Net_LostFocus(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim().Split("://")[^1].Trim('/');   // tolerate a pasted URL
        if (!int.TryParse(PortBox.Text.Trim(), out int port) || port is < 1 or > 65535) port = Port;
        HostBox.Text = host;
        PortBox.Text = port.ToString();
        if (host == settings.PublicHost && port == settings.PublicPort) return;
        settings.PublicHost = host;
        settings.PublicPort = port;
        settings.Save();
        await SetupNetwork();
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
                bytes = it.TryGetProperty("bytesSent", out var b) ? b.GetInt64() : 0;   // upload to all viewers
            }
        }
        catch { }
        finally { polling = false; }

        ViewersText.Text = viewers.ToString();
        RateText.Text = ready && lastBytes > 0 ? ((bytes - lastBytes) * 8 / 1e6).ToString("0.0") : "0.0";
        lastBytes = ready ? bytes : 0;
        if (!streamer.Live) FpsText.Text = "0";
        if (!up && streamer.ServerDied)
            ShowError($"The stream server stopped. Port {Port} is probably used by another program (an old VRC Stream or MediaMTX?) - close it and restart this app.");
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
        // The address Windows routes internet traffic from = the adapter behind your router.
        // Skips Radmin (26.x), Hamachi, Tailscale and other VPN adapters that also have gateways.
        try
        {
            using var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.Connect("8.8.8.8", 53);   // UDP connect only picks a route; nothing is sent
            return ((IPEndPoint)sock.LocalEndPoint!).Address.ToString();
        }
        catch { return "127.0.0.1"; }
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
