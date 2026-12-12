using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x93, 0xAC, 0xBA));
    const int Port = 8554;                              // MediaMTX on this PC
    const string ObsServer = "rtmp://localhost/live";   // where OBS publishes; MediaMTX accepts it from this PC only
    int mappedPort;           // router port we opened via UPnP
    int netRun;               // newest SetupNetwork call; older ones bail out
    int ExtPort => settings.PublicPort is > 0 and < 65536 ? settings.PublicPort : Port;

    readonly Settings settings = Settings.Load();
    readonly Server server = new();
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    readonly DoubleAnimation pulse = new(1, 0.25, TimeSpan.FromMilliseconds(700))
        { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever };

    string linkHost = "", link = "", hint = "", state = "";
    string? shownProblem;
    long lastSent, lastReceived;
    bool polling;
    Updater.Release? update;

    public MainWindow()
    {
        InitializeComponent();
        TitleText.Text = $"VRC Stream  v{Updater.Current}";
        ServerBox.Text = ObsServer;
        KeyBox.Text = settings.StreamKey;
        ObsPass.Password = settings.ObsPassword;
        HostBox.Text = settings.PublicHost;
        PortBox.Text = settings.PublicPort.ToString();
        Loaded += OnLoaded;
        Closing += OnClosing;
    }

    async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try { server.Start(); }
        catch (Exception ex)
        {
            MessageBox.Show($"Couldn't start the stream server.\n\n{ex.Message}\n\nKeep the 'tools' folder next to VRCStream.exe.", "VRC Stream");
            Close();
            return;
        }
        timer.Tick += async (_, _) => await Poll();
        timer.Start();
        updateTimer.Tick += async (_, _) => await CheckUpdate();
        updateTimer.Start();
        _ = CheckUpdate();
        await SetupNetwork();
    }

    void OnClosing(object? sender, CancelEventArgs e)
    {
        timer.Stop();
        updateTimer.Stop();
        settings.ObsPassword = ObsPass.Password;
        settings.Save();
        server.Dispose();
        if (mappedPort != 0) Task.Run(() => Upnp.Unmap(mappedPort)).Wait(3000);   // close the router port again
    }

    // ---------- OBS ----------

    async void Setup_Click(object sender, RoutedEventArgs e)
    {
        settings.ObsPassword = ObsPass.Password;
        settings.Save();
        SetupBtn.IsEnabled = false;
        ObsText.Foreground = Muted;
        ObsText.Text = "Talking to OBS…";
        var error = await Obs.SetStreamAsync(settings.ObsPassword, ObsServer, settings.StreamKey);
        SetupBtn.IsEnabled = true;
        ObsText.Foreground = error == null ? Green : Amber;
        ObsText.Text = error ?? "Done - OBS now streams to VRC Stream. Press Start Streaming in OBS and this window turns LIVE.";
    }

    void NewKey_Click(object sender, RoutedEventArgs e)
    {
        settings.StreamKey = Settings.NewKey();
        settings.Save();
        KeyBox.Text = settings.StreamKey;
        UpdateLinkText();
        ObsText.Foreground = Amber;
        ObsText.Text = "New stream key. Click Set up OBS again (or paste the key into OBS), and share the new link.";
    }

    void ObsPass_Changed(object sender, RoutedEventArgs e) =>
        PassHint.Visibility = ObsPass.Password == "" ? Visibility.Visible : Visibility.Collapsed;

    // ---------- updates ----------

    async Task CheckUpdate()
    {
        update = await Updater.CheckAsync(http);
        if (update == null) return;
        UpdateText.Text = $"VRC Stream {update.Tag} is available";
        UpdateBar.Visibility = Visibility.Visible;
    }

    async void Update_Click(object sender, RoutedEventArgs e)
    {
        if (update == null) return;
        UpdateBtn.IsEnabled = false;
        UpdateBtn.Content = "Downloading…";
        try
        {
            await Updater.InstallAsync(update);
            Close();   // the update script waits for us to exit, swaps the files and starts the new version
        }
        catch (Exception ex)
        {
            UpdateBtn.IsEnabled = true;
            UpdateBtn.Content = "Update";
            ShowError($"Update failed: {ex.Message}. You can download it from the GitHub Releases page instead.");
        }
    }

    // ---------- small actions ----------

    void Copy_Click(object sender, RoutedEventArgs e) => Copy(CopyBtn, link);
    void CopyServer_Click(object sender, RoutedEventArgs e) => Copy(CopyServerBtn, ObsServer);
    void CopyKey_Click(object sender, RoutedEventArgs e) => Copy(CopyKeyBtn, settings.StreamKey);
    void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    void Close_Click(object sender, RoutedEventArgs e) => Close();
    void Title_MouseDown(object sender, MouseButtonEventArgs e) => DragMove();

    static async void Copy(Button button, string text)
    {
        if (text == "") return;
        try { Clipboard.SetText(text); } catch { return; }   // clipboard can be locked by another app
        button.Content = "Copied ✓";
        await Task.Delay(1500);
        button.Content = "Copy";
    }

    // ---------- network ----------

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

        linkHost = host;
        UpdateLinkText();
        hint = "Everyone watching needs 'Allow Untrusted URLs' on in VRChat. Paste the link into an AVPro video player. " +
               "Public instances only play it if the world allows your address.";
        if (shownProblem == null) { Hint.Foreground = HintGray; Hint.Text = hint; }

        if (!settings.FirewallRuleAdded) { settings.FirewallRuleAdded = AddFirewallRule(); settings.Save(); }

        if (routerIp == null)
            SetNet($"Couldn't open the port automatically ({why}). In your router, forward TCP {ext} to {lan} port {Port}.", Amber);
        else if (!custom && routerIp != host)
            SetNet($"Your ISP uses CGNAT (router {routerIp}, internet sees {host}), so this address can't be reached from outside. " +
                   "Use your ISP's DDNS port service (e.g. 3BB DDNS) and enter its address and port above.", Red);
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

    void UpdateLinkText()
    {
        if (linkHost == "") return;
        link = $"rtspt://{linkHost}:{ExtPort}/{settings.StreamPath}";
        LinkBox.Text = link;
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

    // ---------- status ----------

    async Task Poll()
    {
        if (polling) return;
        polling = true;
        bool up = false, live = false;
        int viewers = 0;
        long sent = 0, received = 0;
        var tracks = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync("http://127.0.0.1:9997/v3/paths/list"));
            up = true;
            foreach (var it in doc.RootElement.GetProperty("items").EnumerateArray())
            {
                if (it.GetProperty("name").GetString() != settings.StreamPath) continue;
                // "ready" on older MediaMTX, "online" on newer
                live = (it.TryGetProperty("ready", out var r) && r.ValueKind == JsonValueKind.True) ||
                       (it.TryGetProperty("online", out var o) && o.ValueKind == JsonValueKind.True);
                if (!live) continue;
                viewers = it.TryGetProperty("readers", out var rd) && rd.ValueKind == JsonValueKind.Array ? rd.GetArrayLength() : 0;
                sent = it.TryGetProperty("bytesSent", out var s) ? s.GetInt64() : 0;           // upload to all viewers
                received = it.TryGetProperty("bytesReceived", out var b) ? b.GetInt64() : 0;  // coming in from OBS
                if (it.TryGetProperty("tracks", out var t) && t.ValueKind == JsonValueKind.Array)
                    foreach (var track in t.EnumerateArray())   // "H264" on older MediaMTX, { "codec": ... } on newer
                        tracks.Add(track.ValueKind == JsonValueKind.String ? track.GetString()!
                            : track.TryGetProperty("codec", out var c) ? c.GetString() ?? "" : "");
            }
        }
        catch { }
        finally { polling = false; }

        ViewersText.Text = viewers.ToString();
        RateText.Text = Mbps(live, sent, lastSent);
        InText.Text = Mbps(live, received, lastReceived);
        lastSent = live ? sent : 0;
        lastReceived = live ? received : 0;
        FormatChip.Text = live && tracks.Count > 0 ? string.Join(" · ", tracks).ToUpperInvariant() : "NO STREAM";

        string? problem =
            !up && server.Died ? $"The stream server stopped. Port {Port} is probably used by another program (an old VRC Stream or MediaMTX?) - close it and restart this app."
            : !live ? null
            : !tracks.Contains("H264") ? $"OBS is sending {tracks.FirstOrDefault() ?? "an unknown format"}, but VRChat needs H.264. " +
                                         "In OBS: Settings → Output → Video Encoder → an H.264 encoder (e.g. NVIDIA NVENC H.264)."
            : !tracks.Any(x => x.Contains("MPEG-4 Audio") || x.Contains("AAC")) ? "OBS is sending no AAC audio, so viewers won't hear anything. Check OBS's audio sources and Output → Audio."
            : null;
        if (problem != shownProblem)
        {
            shownProblem = problem;
            Hint.Foreground = problem == null ? HintGray : Red;
            Hint.Text = problem ?? hint;
        }

        SetState(!up ? "down" : live ? "live" : "waiting");
    }

    static string Mbps(bool live, long bytes, long last) =>
        live && last > 0 ? ((bytes - last) * 8 / 1e6).ToString("0.0") : "0.0";

    void SetState(string s)
    {
        if (s == state) return;   // don't restart the pulse every tick
        state = s;
        var (text, color, pulsing) = s switch
        {
            "down" => ("SERVER OFFLINE", Color.FromRgb(0xE5, 0x48, 0x4D), false),
            "waiting" => ("WAITING FOR OBS", Color.FromRgb(0xF5, 0xA5, 0x24), false),
            _ => ("LIVE", Color.FromRgb(0x22, 0xE1, 0xFF), true),
        };
        StatusText.Text = text;
        Dot.Fill = new SolidColorBrush(color);
        Dot.BeginAnimation(OpacityProperty, pulsing ? pulse : null);
        NewKeyBtn.IsEnabled = s != "live";   // a new key mid-stream would cut every viewer off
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
