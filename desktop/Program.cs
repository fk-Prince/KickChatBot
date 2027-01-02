using System.Diagnostics;
using System.Drawing.Drawing2D;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        var data = Environment.GetEnvironmentVariable("KICK_DATA_DIR")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KickAutoChat");
        Directory.CreateDirectory(data);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "KickAutoChat:" + data.ToLowerInvariant().Replace('\\', '/'), out var first);
        if (first) Application.Run(new MainForm(data, show));
        else show.Set();
    }
}

sealed class MainForm : Form
{
    // Not a real address. The window answers these requests itself and nothing listens on the port.
    // It matches the old server's address so messages saved by earlier versions still load.
    const string Origin = "http://localhost:3000";

    const string PlayerVolume = """
        if (location.origin === "https://player.kick.com") {
            let volume = 0;
            const apply = () => document.querySelectorAll("video").forEach(v => {
                if (Math.abs(v.volume - volume) > 0.001) v.volume = volume;
                if (v.muted !== !volume) v.muted = !volume;
            });
            addEventListener("message", e => { if (e.origin === "http://localhost:3000" && typeof e.data?.volume === "number") { volume = e.data.volume; apply(); } });
            for (const name of ["loadedmetadata", "playing", "volumechange"]) addEventListener(name, apply, true);
        }
        """;

    readonly string data;
    readonly List<Bot> bots = [];
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(14, 17, 16) };
    readonly NotifyIcon tray = new() { Text = "Kick Auto Chat", Visible = true };
    readonly LoadingDots loading = new() { Dock = DockStyle.Fill };
    FormWindowState size = FormWindowState.Maximized;
    FormWindowState beforeFullScreen;
    bool quitting;

    public MainForm(string data, EventWaitHandle show)
    {
        this.data = data;
        foreach (var folder in new[] { data, Path.Combine(data, "bot-2") })
        {
            Directory.CreateDirectory(folder);
            var bot = new Bot(folder, bots);
            bot.LoggedIn += Restore;
            bots.Add(bot);
        }

        Text = "Kick Auto Chat";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor = view.DefaultBackgroundColor;
        ClientSize = new Size(1040, 760);
        MinimumSize = new Size(420, 480);
        StartPosition = FormStartPosition.CenterScreen;
        WindowState = size;
        loading.BackColor = BackColor;
        Controls.Add(view);
        Controls.Add(loading);
        loading.BringToFront();

        tray.Icon = Icon;
        tray.DoubleClick += (_, _) => Restore();
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Open", null, (_, _) => Restore());
        tray.ContextMenuStrip.Items.Add("Stop sending", null, (_, _) => bots.ForEach(b => b.Stop("you pressed Stop")));
        tray.ContextMenuStrip.Items.Add("Quit", null, (_, _) => Quit());

        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => { if (IsHandleCreated) BeginInvoke(Restore); }, null, -1, false);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            await view.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, data, new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required")));
            var core = view.CoreWebView2;
            core.Settings.AreDevToolsEnabled = false;
            core.AddWebResourceRequestedFilter(Origin + "/*", CoreWebView2WebResourceContext.All);
            core.WebResourceRequested += Answer;
            core.NavigationStarting += (_, a) => a.Cancel = a.Uri != Origin + "/";
            core.NewWindowRequested += (_, a) =>
            {
                a.Handled = true;
                if (a.Uri.StartsWith("https://")) OpenInBrowser(a.Uri);
            };
            core.WebMessageReceived += (_, a) =>
            {
                if (a.TryGetWebMessageAsString() == "quit") Quit();
                else Hide();
            };
            core.ContainsFullScreenElementChanged += (_, _) => FullScreen(core.ContainsFullScreenElement);
            core.NavigationCompleted += (_, _) => loading.Dispose();
            foreach (var bot in bots) await bot.Load();
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PlayerVolume);
            core.Navigate(Origin + "/");
        }
        catch (WebView2RuntimeNotFoundException)
        {
            if (MessageBox.Show(this, "This PC is missing Microsoft Edge WebView2, a free Windows component. Open the download page?", "Kick Auto Chat", MessageBoxButtons.YesNo) == DialogResult.Yes)
                OpenInBrowser("https://developer.microsoft.com/microsoft-edge/webview2/");
            Quit();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Kick Auto Chat could not start");
            Quit();
        }
    }

    async void Answer(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        using var deferral = e.GetDeferral();
        var path = new Uri(e.Request.Uri).AbsolutePath;
        var (status, type, text) = (200, "text/html", "");
        if (path == "/")
        {
            text = Bot.Page();
        }
        else
        {
            var body = e.Request.Content is { } content ? await new StreamReader(content).ReadToEndAsync() : "";
            var bot = bots[path.StartsWith("/2/") ? 1 : 0];
            var (code, reply) = await bot.Handle($"{e.Request.Method} {path[2..]}", body);
            (status, type, text) = (code, "application/json", JsonSerializer.Serialize(reply));
        }
        if (quitting) return;
        e.Response = view.CoreWebView2.Environment.CreateWebResourceResponse(
            new MemoryStream(Encoding.UTF8.GetBytes(text)), status, status == 200 ? "OK" : "Error", $"Content-Type: {type}; charset=utf-8\r\nCache-Control: no-store");
    }

    void Quit()
    {
        if (quitting) return;
        quitting = true;
        bots.ForEach(b => b.Stop("the app was closed"));
        tray.Visible = false;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!quitting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
        }
        base.OnFormClosing(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) Hide();
        else if (Visible) size = WindowState;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!quitting) view.CoreWebView2?.PostWebMessageAsString(Visible ? "back" : "away");
    }

    void FullScreen(bool on)
    {
        if (on)
        {
            beforeFullScreen = WindowState;
            WindowState = FormWindowState.Normal;
            FormBorderStyle = FormBorderStyle.None;
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            FormBorderStyle = FormBorderStyle.Sizable;
            WindowState = size = beforeFullScreen;
        }
    }

    void Restore()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = size;
        Activate();
    }

    static void OpenInBrowser(string uri) => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
}

// Covers the window until the page is ready.
sealed class LoadingDots : Control
{
    readonly System.Windows.Forms.Timer timer = new() { Interval = 16, Enabled = true };
    readonly Stopwatch clock = Stopwatch.StartNew();

    public LoadingDots()
    {
        DoubleBuffered = true;
        ResizeRedraw = true;
        timer.Tick += (_, _) => Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        const int Jump = 320, Cycle = 3 * Jump + 240;
        var scale = DeviceDpi / 96f;
        float size = 14 * scale, gap = 12 * scale, height = 22 * scale;
        var left = (Width - 3 * size - 2 * gap) / 2;
        var now = clock.ElapsedMilliseconds % Cycle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var green = new SolidBrush(Color.FromArgb(83, 252, 24));
        for (var i = 0; i < 3; i++)
        {
            var step = Math.Clamp((now - i * Jump) / (float)Jump, 0, 1);
            var lift = height * 4 * step * (1 - step);
            e.Graphics.FillEllipse(green, left + i * (size + gap), (Height - size) / 2 - lift, size, size);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) timer.Dispose();
        base.Dispose(disposing);
    }
}
