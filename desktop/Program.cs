using System.Diagnostics;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

static class Program
{
    [STAThread]
    static void Main()
    {
        ApplicationConfiguration.Initialize();
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, "KickAutoChat.Show", out var first);
        if (!first)
        {
            show.Set();
            return;
        }
        var root = FindRoot();
        if (root is null)
        {
            MessageBox.Show("server.ts was not found. Keep this app inside the kick-auto-chat folder.", "Kick Auto Chat");
            return;
        }
        Application.Run(new MainForm(root, show));
    }

    static string? FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "server.ts"))) return dir.FullName;
        return null;
    }
}

sealed class MainForm : Form
{
    readonly string root;
    readonly string baseUrl;
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(5) };
    readonly WebView2 view = new() { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.FromArgb(16, 19, 18) };
    readonly NotifyIcon tray = new() { Text = "Kick Auto Chat", Visible = true };
    readonly List<string> errors = [];
    Process? server;
    bool quitting;

    public MainForm(string root, EventWaitHandle show)
    {
        this.root = root;
        baseUrl = $"http://localhost:{ReadPort()}";
        http.DefaultRequestHeaders.Add("Origin", baseUrl);

        Text = "Kick Auto Chat";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        BackColor = Color.FromArgb(16, 19, 18);
        ClientSize = new Size(1040, 760);
        MinimumSize = new Size(420, 480);
        StartPosition = FormStartPosition.CenterScreen;
        Controls.Add(view);

        tray.Icon = Icon;
        tray.DoubleClick += (_, _) => Restore();
        tray.ContextMenuStrip = new ContextMenuStrip();
        tray.ContextMenuStrip.Items.Add("Open", null, (_, _) => Restore());
        tray.ContextMenuStrip.Items.Add("Stop sending", null, async (_, _) => await Post("/stop"));
        tray.ContextMenuStrip.Items.Add("Quit", null, async (_, _) => await Quit());

        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => { if (IsHandleCreated) BeginInvoke(Restore); }, null, -1, false);
    }

    protected override async void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            if (!await IsUp()) await StartServer();
            var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KickAutoChat");
            await view.EnsureCoreWebView2Async(await CoreWebView2Environment.CreateAsync(null, data));
            view.CoreWebView2.Settings.AreDevToolsEnabled = false;
            view.CoreWebView2.NavigationStarting += (_, a) =>
            {
                if (a.Uri.StartsWith(baseUrl + "/") && !a.Uri.StartsWith(baseUrl + "/login")) return;
                a.Cancel = true;
                OpenInBrowser(a.Uri);
            };
            view.CoreWebView2.NewWindowRequested += (_, a) => { a.Handled = true; OpenInBrowser(a.Uri); };
            view.CoreWebView2.WebMessageReceived += async (_, a) =>
            {
                if (!a.Source.StartsWith(baseUrl + "/")) return;
                if (a.TryGetWebMessageAsString() == "quit") await Quit();
                else Hide();
            };
            view.CoreWebView2.Navigate(baseUrl + "/");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Kick Auto Chat could not start");
            await Quit();
        }
    }

    async Task StartServer()
    {
        server = new Process
        {
            StartInfo = new ProcessStartInfo("node", "--experimental-strip-types server.ts")
            {
                WorkingDirectory = root,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            },
        };
        server.ErrorDataReceived += (_, a) => { if (a.Data is not null) lock (errors) if (errors.Count < 10) errors.Add(a.Data); };
        try { server.Start(); }
        catch (System.ComponentModel.Win32Exception) { server = null; throw new Exception("Node.js was not found. Install Node 22.6 or newer."); }
        server.BeginOutputReadLine();
        server.BeginErrorReadLine();
        for (var i = 0; i < 80; i++)
        {
            if (await IsUp()) return;
            if (server.HasExited) break;
            await Task.Delay(250);
        }
        string details;
        lock (errors) details = string.Join("\n", errors);
        throw new Exception("The server did not start.\n\n" + details);
    }

    async Task<bool> IsUp()
    {
        try { return (await http.GetAsync(baseUrl + "/state")).IsSuccessStatusCode; }
        catch { return false; }
    }

    async Task Post(string path)
    {
        try { await http.PostAsync(baseUrl + path, new StringContent("{}")); } catch { }
    }

    async Task Quit()
    {
        if (quitting) return;
        quitting = true;
        await Post("/quit");
        if (server is { HasExited: false } && !server.WaitForExit(2000)) server.Kill(true);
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
        else if (!quitting && server is { HasExited: false })
        {
            server.Kill(true);
        }
        base.OnFormClosing(e);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (WindowState == FormWindowState.Minimized) Hide();
    }

    void Restore()
    {
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
    }

    static void OpenInBrowser(string uri)
    {
        if (uri.StartsWith("http://") || uri.StartsWith("https://")) Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
    }

    int ReadPort()
    {
        var text = Environment.GetEnvironmentVariable("PORT");
        var file = Path.Combine(root, ".env");
        if (text is null && File.Exists(file))
            text = File.ReadLines(file).FirstOrDefault(l => l.StartsWith("PORT="))?["PORT=".Length..].Trim();
        return int.TryParse(text, out var port) ? port : 3000;
    }
}
