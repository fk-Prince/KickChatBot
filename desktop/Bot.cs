using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

sealed class KickError(int status, string message, double retryAfter = 0) : Exception(message)
{
    public int Status => status;
    public double RetryAfter => retryAfter;
}

sealed record Tokens(string Access, string Refresh, DateTimeOffset ExpiresAt);

sealed class Settings
{
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";
    public Tokens? Tokens { get; set; }
    public List<string> Channels { get; set; } = [];
    public JsonObject? Auto { get; set; }

    // Encrypted for this Windows user, because it holds the Kick login and client secret.
    public static Settings Load(string file)
    {
        try
        {
            if (File.Exists(file))
                return JsonSerializer.Deserialize<Settings>(ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser)) ?? new();
        }
        catch (Exception e) when (e is CryptographicException or JsonException) { }
        return new();
    }

    public void Save(string file)
    {
        var temp = file + ".tmp";
        File.WriteAllBytes(temp, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(this), null, DataProtectionScope.CurrentUser));
        File.Move(temp, file, true);
    }
}

sealed class Run
{
    public required string Channel { get; init; }
    public required double Min { get; init; }
    public required double Max { get; init; }
    public required double Limit { get; init; }
    public required List<string> Once { get; init; }
    public required List<string> Messages { get; init; }
    public required bool Loop { get; init; }
    public LiveChat? Chat { get; set; }
    public bool Auto { get; set; }
    public bool Copy { get; init; }
    public bool SkipEmotes { get; init; }
    public bool SkipSubscriberEmotes { get; init; }
    public HashSet<string> FreeEmotes { get; set; } = [];
    public HashSet<string>? Emotes => SkipSubscriberEmotes ? FreeEmotes : null;
    public int SlowMode { get; set; }
    public DateTime RulesAt { get; set; }
    public int Copied { get; set; }
    public int Next { get; set; }
    public int Sent { get; set; }
    public string Last { get; set; } = "";
}

// Everything here runs on the UI thread, so it needs no locks.
sealed partial class Bot(string dataDir, List<Bot> bots)
{
    const string AutoLabel = "";
    const int MinSeconds = 5, MaxLength = 490;

    static readonly string Auth = Environment.GetEnvironmentVariable("KICK_AUTH_URL") ?? "https://id.kick.com";
    static readonly string Api = Environment.GetEnvironmentVariable("KICK_API_URL") ?? "https://api.kick.com";
    static readonly int Port = int.TryParse(Environment.GetEnvironmentVariable("KICK_PORT"), out var p) ? p : 3000;
    static readonly string Redirect = $"http://localhost:{Port}/callback";

    readonly string file = Path.Combine(dataDir, "settings.dat");
    readonly Settings settings = Settings.Load(Path.Combine(dataDir, "settings.dat"));
    readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };
    static readonly HttpClient chatHttp = new() { Timeout = TimeSpan.FromSeconds(15) };
    LiveChat chat = new(chatHttp);
    readonly List<object> log = [];
    readonly List<(string Channel, ChatLine Line)> replies = [];
    (string Name, string Slug)? me;
    Run? run;
    CancellationTokenSource? timer;
    DateTime nextAt;
    (string Channel, DateTime At) lastSent;
    HttpListener? login;
    Task? refreshing;
    string problem = "", autoProblem = "";
    readonly System.Windows.Forms.Timer liveCheck = new() { Interval = 30_000 };
    bool checking, autoDone;

    public event Action? LoggedIn;

    IEnumerable<Bot> Others => bots.Where(b => b != this);
    string AutoChannel => settings.Auto is { } auto ? Slug(Text(auto, "channel")) : "";
    IEnumerable<string?> Names => bots.Select(b => b.me?.Name);

    public static string Page()
    {
        using var reader = new StreamReader(typeof(Bot).Assembly.GetManifestResourceStream("page.html")!);
        return reader.ReadToEnd()
            .Replace("%REDIRECT%", Redirect)
            .Replace("%MIN%", $"{MinSeconds}")
            .Replace("%LIMITS%", AutoLabel == "" ? "" : $"In other people's channels, messages end with {AutoLabel}.");
    }

    public async Task Load()
    {
        ShareKeys();
        Listen();
        liveCheck.Tick += (_, _) => _ = CheckLive();
        liveCheck.Start();
        if (settings.Tokens is null) return;
        try { await LoadMe(); }
        catch (Exception e) { problem = $"Please log in again. {Explain(e)}"; }
        _ = CheckLive();
    }

    public async Task<(int Status, object Body)> Handle(string route, string body)
    {
        try
        {
            var input = JsonNode.Parse(body == "" ? "{}" : body)!.AsObject();
            string? channel = null;
            switch (route)
            {
                case "POST /state":
                    if (Text(input, "channel") != "") Show(Slug(Text(input, "channel")));
                    return (200, State());
                case "POST /setup": Setup(input); break;
                case "POST /login": BeginLogin(); break;
                case "POST /start": await Start(input); break;
                case "POST /auto": SetAuto(input); break;
                case "POST /stop": Stop("you pressed Stop"); break;
                case "POST /next": SendNext(input); break;
                case "POST /channels/add": channel = await AddChannel(input); break;
                case "POST /channels/remove": RemoveChannel(input); break;
                case "POST /logout": Logout(); break;
                default: return (404, new { error = "Not found" });
            }
            return (200, new { channel, state = State() });
        }
        catch (Exception e)
        {
            return (400, new { error = Explain(e), state = State() });
        }
    }

    public void Stop(string reason)
    {
        timer?.Cancel();
        timer = null;
        if (run is not null) Note($"Stopped: {reason}");
        if (run?.Channel == AutoChannel) autoDone = true;
        if (run?.Chat != chat) run?.Chat?.Watch("");
        run = null;
    }

    void Show(string slug)
    {
        if (me is null || !Allowed().Contains(slug)) slug = "";
        if (slug == chat.Channel) return;
        if (run?.Chat == chat)
        {
            chat = new(chatHttp);
            Listen();
        }
        else if (run?.Chat is { } copying && copying.Channel == slug)
        {
            chat.Watch("");
            chat = copying;
        }
        chat.Watch(slug);
    }

    void Listen()
    {
        chat.Received += (channel, line) =>
        {
            if (me is not { } mine || line.User.Equals(mine.Name, StringComparison.OrdinalIgnoreCase)) return;
            if (!line.ReplyTo.Equals(mine.Name, StringComparison.OrdinalIgnoreCase)
                && !Regex.IsMatch(line.Text, $@"@{Regex.Escape(mine.Name)}(?!\w)", RegexOptions.IgnoreCase)) return;
            replies.Insert(0, (channel, line));
            if (replies.Count > 100) replies.RemoveAt(100);
        };
        chat.Removed += (channel, match) => replies.RemoveAll(r => r.Channel == channel && match(r.Line));
    }

    object State() => new
    {
        bots = bots.Select(b => new { name = b.me?.Name, running = b.run is not null, channels = b.me is null ? [] : b.Allowed() }),
        privately = Others.Any(b => b.me is not null),
        ready = settings.ClientId != "" && settings.ClientSecret != "",
        waiting = login is not null,
        problem,
        user = settings.Tokens is null ? null : me?.Name,
        channels = Allowed(),
        added = settings.Channels,
        auto = settings.Auto is null ? null : new { channel = AutoChannel, done = autoDone },
        run = run is null ? null : new
        {
            channel = run.Channel,
            sent = run.Sent,
            limit = double.IsInfinity(run.Limit) ? (double?)null : run.Limit,
            upNext = run.Once.Count > 0 ? $"{run.Once[0]} (once)"
                : run.Copy && run.Chat?.Latest(Names, run.Copied, run.SkipEmotes, run.Emotes) is not null ? "the latest chat message"
                : run.Copy && run.Messages.Count == 0 ? "waiting for someone to chat"
                : run.Loop && run.Messages.Count > 0 ? run.Messages[run.Next] : "a random line",
        },
        next = run is null ? 0 : Math.Max(0, (int)Math.Ceiling((nextAt - DateTime.UtcNow).TotalSeconds)),
        log,
        replies = replies.Select(r => new { id = r.Line.Id, user = r.Line.User, color = r.Line.Color, text = r.Line.Text, time = r.Line.Time, channel = r.Channel }),
        chat = chat.State(),
    };

    static string Explain(Exception e) => e is TaskCanceledException ? "Kick took too long to answer." : e.Message;

    static string Text(JsonObject input, string key) => input[key]?.ToString() ?? "";

    static string Slug(string s) => SlugEnd().Replace(SlugStart().Replace(s.Trim().ToLowerInvariant(), ""), "");

    [GeneratedRegex(@"^(https?://)?(www\.)?kick\.com/")] private static partial Regex SlugStart();
    [GeneratedRegex(@"[/?#].*$")] private static partial Regex SlugEnd();
    [GeneratedRegex(@"^[a-z0-9_-]{1,25}\z")] private static partial Regex ValidSlug();
    [GeneratedRegex(@"\{(\w+)\}")] private static partial Regex Placeholder();

    void Save() => settings.Save(file);

    void ShareKeys()
    {
        if (settings.ClientId != "" || Others.FirstOrDefault(b => b.settings.ClientId != "") is not { } ready) return;
        (settings.ClientId, settings.ClientSecret) = (ready.settings.ClientId, ready.settings.ClientSecret);
        Save();
    }

    void Note(string text)
    {
        log.Insert(0, new { time = DateTime.Now.ToString("T"), text });
        if (log.Count > 100) log.RemoveAt(100);
    }

    void Setup(JsonObject input)
    {
        var id = Text(input, "id").Trim();
        var secret = Text(input, "secret").Trim();
        if (id == "" || secret == "") throw new KickError(400, "Fill in both the client ID and the client secret.");
        Logout();
        (settings.ClientId, settings.ClientSecret) = (id, secret);
        Save();
        foreach (var bot in Others) bot.ShareKeys();
    }

    void Logout()
    {
        Stop("logged out");
        CancelLogin();
        problem = "";
        me = null;
        chat.Watch("");
        replies.Clear();
        settings.Tokens = null;
        settings.Auto = null;
        Save();
    }

    void CancelLogin()
    {
        login?.Close();
        login = null;
    }

    // Kick sends the browser back to localhost, so the port is open only while a login is in progress.
    void BeginLogin()
    {
        foreach (var bot in bots) bot.CancelLogin();
        problem = "";
        if (IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == Port))
            throw new KickError(400, $"Another program is using port {Port}, which Kick login needs. Close it, log in, then you can open it again.");
        var listener = new HttpListener { Prefixes = { $"http://localhost:{Port}/" } };
        listener.Start();
        login = listener;
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = Redirect,
            ["scope"] = "user:read channel:read chat:write",
            ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            ["state"] = state,
        }.Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}"));
        _ = WaitForLogin(listener, state, verifier);
        OpenLogin($"{Auth}/oauth/authorize?{query}");
    }

    void OpenLogin(string address)
    {
        if (Others.Any(b => b.me is not null))
        {
            try
            {
                Process.Start(new ProcessStartInfo("msedge", $"--inprivate \"{address}\"") { UseShellExecute = true });
                return;
            }
            catch (System.ComponentModel.Win32Exception) { }
        }
        Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    async Task WaitForLogin(HttpListener listener, string state, string verifier)
    {
        using var expiry = new System.Windows.Forms.Timer { Interval = 5 * 60_000, Enabled = true };
        expiry.Tick += (_, _) =>
        {
            if (login != listener) return;
            problem = "Login timed out. Try again.";
            CancelLogin();
        };
        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync();
                var query = context.Request.QueryString;
                if (context.Request.Url?.AbsolutePath != "/callback" || query["state"] != state)
                {
                    context.Response.StatusCode = 404;
                    context.Response.Close();
                    continue;
                }
                var ok = false;
                try
                {
                    if (query["code"] is not { Length: > 0 } code) throw new KickError(400, "Login was cancelled. Try again.");
                    await RequestToken(new() { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect, ["code_verifier"] = verifier });
                    await LoadMe();
                    Note($"Logged in as {me!.Value.Name}.");
                    ok = true;
                }
                catch (Exception e) { problem = Explain(e); }
                var html = Encoding.UTF8.GetBytes($"<!doctype html><meta charset=utf-8><title>Kick Auto Chat</title><body style=\"font:18px system-ui;background:#0e1110;color:#e9eeea;text-align:center;padding-top:20vh\">{(ok ? "You're logged in." : "Login didn't work.")} You can close this tab and go back to Kick Auto Chat.");
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.ContentLength64 = html.Length;
                await context.Response.OutputStream.WriteAsync(html);
                context.Response.Close();
                if (login == listener) CancelLogin();
                LoggedIn?.Invoke();
                return;
            }
        }
        catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
        {
            if (login == listener) CancelLogin();
        }
    }

    async Task RequestToken(Dictionary<string, string> fields)
    {
        fields["client_id"] = settings.ClientId;
        fields["client_secret"] = settings.ClientSecret;
        using var res = await http.PostAsync($"{Auth}/oauth/token", new FormUrlEncodedContent(fields));
        var text = await res.Content.ReadAsStringAsync();
        if (!res.IsSuccessStatusCode) throw new KickError((int)res.StatusCode is 400 or 403 ? 401 : (int)res.StatusCode, $"Kick login failed ({(int)res.StatusCode}): {text[..Math.Min(200, text.Length)]}");
        var t = JsonNode.Parse(text)!;
        var seconds = double.Parse(t["expires_in"]!.ToString(), CultureInfo.InvariantCulture);
        settings.Tokens = new(t["access_token"]!.ToString(), t["refresh_token"]!.ToString(), DateTimeOffset.UtcNow.AddSeconds(seconds));
        Save();
    }

    async Task Refresh()
    {
        refreshing ??= RequestToken(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = settings.Tokens!.Refresh });
        try { await refreshing; }
        finally { refreshing = null; }
    }

    async Task<JsonNode?> Kick(string path, object? body = null, bool retried = false)
    {
        if (settings.Tokens is null) throw new KickError(401, "Log in with Kick first.");
        if (DateTimeOffset.UtcNow > settings.Tokens.ExpiresAt.AddMinutes(-1)) await Refresh();
        if (settings.Tokens is null) throw new KickError(401, "Log in with Kick first.");
        using var req = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, Api + path);
        req.Headers.Authorization = new("Bearer", settings.Tokens.Access);
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var res = await http.SendAsync(req);
        if (res.StatusCode == HttpStatusCode.Unauthorized && !retried && settings.Tokens is not null)
        {
            await Refresh();
            return await Kick(path, body, true);
        }
        JsonNode? json = null;
        try { json = JsonNode.Parse(await res.Content.ReadAsStringAsync()); } catch (JsonException) { }
        if (!res.IsSuccessStatusCode)
            throw new KickError((int)res.StatusCode, $"Kick said {(int)res.StatusCode}: {(json as JsonObject)?["message"]?.ToString() ?? "no details"}", res.Headers.RetryAfter?.Delta?.TotalSeconds ?? 0);
        return (json as JsonObject)?["data"];
    }

    static JsonNode? First(JsonNode? list) => list is JsonArray { Count: > 0 } a ? a[0] : null;

    async Task LoadMe()
    {
        var name = First(await Kick("/public/v1/users"))?["name"]?.ToString() ?? throw new KickError(502, "Kick did not return your account.");
        if (Others.Any(b => name.Equals(b.me?.Name, StringComparison.OrdinalIgnoreCase)))
            throw new KickError(400, $"{name} is already used by your other bot. Log in with a different Kick account.");
        var own = First(await Kick("/public/v1/channels"));
        me = (name, Slug(own?["slug"]?.ToString() ?? name));
    }

    List<string> Allowed() => [.. (me is null ? [] : new[] { me.Value.Slug }).Concat(settings.Channels).Distinct()];

    async Task<JsonNode> GetChannel(string slug) =>
        First(await Kick($"/public/v1/channels?slug={Uri.EscapeDataString(slug)}")) ?? throw new KickError(404, $"Channel \"{slug}\" was not found.");

    async Task<string> AddChannel(JsonObject input)
    {
        var slug = Slug(Text(input, "channel"));
        if (!ValidSlug().IsMatch(slug)) throw new KickError(400, "Enter a channel name or its kick.com link.");
        if (Text(input, "agreed") != "true") throw new KickError(400, "Tick the box to confirm the streamer agreed.");
        if (Allowed().Contains(slug)) return slug;
        var found = Slug((await GetChannel(slug))["slug"]!.ToString());
        if (!Allowed().Contains(found))
        {
            settings.Channels.Add(found);
            Save();
            Note($"Added channel {found}.");
        }
        return found;
    }

    void RemoveChannel(JsonObject input)
    {
        var slug = Slug(Text(input, "channel"));
        if (!settings.Channels.Contains(slug)) throw new KickError(400, "Only channels you added can be removed.");
        if (run?.Channel == slug) Stop("channel removed");
        if (AutoChannel == slug) settings.Auto = null;
        settings.Channels.Remove(slug);
        Save();
        Note($"Removed channel {slug}.");
    }

    void SendNext(JsonObject input)
    {
        var text = Text(input, "text").Trim();
        if (run is null) throw new KickError(400, "Press Start first.");
        if (text == "") throw new KickError(400, "Write a message to send next.");
        run.Once.Add(text);
    }

    // Returns null when the message needs live stream info that isn't available.
    static string? Fill(string template, JsonNode c)
    {
        var stream = c["stream"] as JsonObject;
        var live = stream?["is_live"]?.ToString() == "true";
        string? uptime = null;
        if (live && DateTimeOffset.TryParse(stream!["start_time"]?.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var started) && started.Year > 1970)
        {
            var mins = Math.Max(0, (int)(DateTimeOffset.UtcNow - started).TotalMinutes);
            uptime = mins >= 60 ? $"{mins / 60}h {mins % 60}m" : $"{mins}m";
        }
        static string? Filled(string? s) => string.IsNullOrEmpty(s) ? null : s;
        var values = new Dictionary<string, string?>
        {
            ["channel"] = c["slug"]?.ToString(),
            ["title"] = Filled(c["stream_title"]?.ToString()),
            ["game"] = Filled((c["category"] as JsonObject)?["name"]?.ToString()),
            ["viewers"] = live ? stream!["viewer_count"]?.ToString() ?? "0" : null,
            ["uptime"] = uptime,
            ["time"] = DateTime.Now.ToString("t"),
        };
        var missing = false;
        var text = Placeholder().Replace(template, m =>
        {
            if (!values.TryGetValue(m.Groups[1].Value, out var value)) return m.Value;
            missing |= value is null;
            return value ?? "";
        });
        return missing ? null : text;
    }

    static string? Pick(Run r, JsonNode c)
    {
        if (r.Loop)
        {
            for (var i = 0; i < r.Messages.Count; i++)
            {
                var at = (r.Next + i) % r.Messages.Count;
                if (Fill(r.Messages[at], c) is not { } text) continue;
                r.Next = at;
                return text;
            }
            return null;
        }
        var ready = r.Messages.Select(m => Fill(m, c)).OfType<string>().ToList();
        var fresh = ready.Where(m => m != r.Last).ToList();
        var from = fresh.Count > 0 ? fresh : ready;
        return from.Count > 0 ? from[Random.Shared.Next(from.Count)] : null;
    }

    Run Plan(JsonObject input)
    {
        var channel = Slug(Text(input, "channel"));
        if (!Allowed().Contains(channel)) throw new KickError(400, "Add that channel first.");
        static double Number(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN;
        static List<string> Lines(string s) => [.. s.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
        double min = Number(Text(input, "min")), max = Number(Text(input, "max"));
        var typed = Text(input, "limit").Trim();
        var limit = typed == "" ? double.PositiveInfinity : Math.Floor(Number(typed));
        if (!(min >= MinSeconds) || !(max >= min) || max > 86_400)
            throw new KickError(400, $"Shortest wait must be at least {MinSeconds}s, and longest wait can't be lower than it.");
        if (!(limit >= 1)) throw new KickError(400, "Stop after must be 1 or more, or blank for no limit.");
        var messages = Lines(Text(input, "messages"));
        var once = Lines(Text(input, "once"));
        var copy = Text(input, "copy") == "true";
        if (messages.Count == 0 && once.Count == 0 && !copy) throw new KickError(400, "Write at least one message.");
        return new() { Channel = channel, Min = min, Max = max, Limit = limit, Once = once, Messages = messages, Loop = Text(input, "order") != "random", Copy = copy, SkipEmotes = Text(input, "skipEmotes") == "true", SkipSubscriberEmotes = Text(input, "skipSubs") != "false" };
    }

    async Task Start(JsonObject input, bool auto = false)
    {
        if (me is null) await LoadMe();
        var plan = Plan(input);
        var channel = plan.Channel;
        plan.Auto = auto || (run is { Auto: true } && run.Channel == channel);
        plan.Copied = run?.Chat is { } before && before.Channel == channel ? run.Copied : 0;
        if (run?.Chat?.Channel == channel) Show(channel);
        Stop("settings changed");
        Show(channel);
        plan.Chat = chat;
        run = plan;
        Note($"Started in {channel}{(auto ? " because the stream is live" : "")}, {(double.IsInfinity(plan.Limit) ? "no message limit" : $"up to {plan.Limit} messages")}.");
        timer = new();
        _ = Loop(run, timer.Token);
    }

    void SetAuto(JsonObject input)
    {
        if (Text(input, "on") != "true")
        {
            settings.Auto = null;
            if (run is not null) run.Auto = false;
            Save();
            return;
        }
        var channel = Plan(input).Channel;
        var changed = channel != AutoChannel;
        settings.Auto = input;
        Save();
        if (!changed) return;
        autoDone = false;
        autoProblem = "";
        _ = CheckLive();
    }

    async Task CheckLive()
    {
        if (checking || settings.Auto is null || settings.Tokens is null) return;
        checking = true;
        var was = run;
        var slug = was is { Auto: true } ? was.Channel : AutoChannel;
        try
        {
            if (me is null) await LoadMe();
            var live = ((await GetChannel(slug))["stream"] as JsonObject)?["is_live"]?.ToString() == "true";
            autoProblem = "";
            if (settings.Auto is null || run != was) return;
            if (!live)
            {
                if (was is { Auto: true }) Stop("the stream ended");
                if (slug == AutoChannel) autoDone = false;
            }
            else if (slug == AutoChannel && was is null && !autoDone)
            {
                await Start(settings.Auto, true);
                autoDone = true;
            }
            else if (slug == AutoChannel && was?.Channel == slug)
            {
                was.Auto = true;
                autoDone = true;
            }
        }
        catch (Exception e)
        {
            var text = Explain(e);
            if (text != autoProblem) Note($"Couldn't check if {slug} is live, will try again: {text}");
            autoProblem = text;
        }
        finally { checking = false; }
    }

    async Task Loop(Run r, CancellationToken cancel)
    {
        nextAt = DateTime.UtcNow.AddSeconds(1);
        await LoadRules(r);
        double wait = 1;
        if (r.SlowMode > 0 && lastSent.Channel == r.Channel) wait = Math.Max(1, r.SlowMode + 2 - (DateTime.UtcNow - lastSent.At).TotalSeconds);
        while (run == r)
        {
            nextAt = DateTime.UtcNow.AddSeconds(wait);
            try { await Task.Delay(TimeSpan.FromSeconds(wait), cancel); }
            catch (OperationCanceledException) { return; }
            await LoadRules(r);
            if (run != r) return;
            wait = r.Min + Random.Shared.NextDouble() * (r.Max - r.Min);
            if (r.SlowMode > 0) wait = Math.Max(wait, r.SlowMode + 2);
            try { await Send(r); }
            catch (Exception e)
            {
                if (run != r) return;
                var error = e as KickError;
                if (error?.Status == 429)
                {
                    wait = Math.Max(Math.Max(wait * 2, error.RetryAfter), 60);
                    Note($"Rate limited. Waiting {Math.Round(wait)}s.");
                }
                else if (error?.Status == 401)
                {
                    Stop(error.Message);
                }
                else if (error?.Status is >= 400 and < 500)
                {
                    wait = Math.Max(wait, 60);
                    Note($"Refused, will keep going in {Math.Round(wait)}s: {error.Message}");
                }
                else
                {
                    wait = Math.Max(wait, 30);
                    Note($"Temporary problem, will try again: {Explain(e)}");
                }
            }
            if (run != r) return;
            if (r.Once.Count == 0 && r.Messages.Count == 0 && !r.Copy) Stop("send-once messages are done");
            else if (r.Sent >= r.Limit) Stop($"reached {r.Limit} messages");
        }
    }

    async Task LoadRules(Run r)
    {
        if (DateTime.UtcNow < r.RulesAt.AddMinutes(2)) return;
        r.RulesAt = DateTime.UtcNow;
        var slug = Uri.EscapeDataString(r.Channel);
        var rules = AskSite($"https://kick.com/api/v2/channels/{slug}/chatroom");
        var emotes = AskSite($"https://kick.com/emotes/{slug}");
        if ((await rules as JsonObject)?["slow_mode"] is JsonObject slow)
        {
            var seconds = slow["enabled"]?.ToString() == "true" && int.TryParse(slow["message_interval"]?.ToString(), out var n) ? n : 0;
            if (run == r && seconds > 0 && seconds != r.SlowMode && seconds + 2 > r.Min)
                Note($"{r.Channel}'s chat allows one message every {seconds}s, so the wait is at least {seconds + 2}s.");
            r.SlowMode = seconds;
        }
        if (await emotes is JsonArray groups)
            r.FreeEmotes = [.. groups.OfType<JsonObject>().SelectMany(g => (g["emotes"] as JsonArray ?? []).OfType<JsonObject>())
                .Where(e => e["subscribers_only"]?.ToString() == "false").Select(e => e["id"]?.ToString() ?? "")];
    }

    static async Task<JsonNode?> AskSite(string address)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var req = new HttpRequestMessage(HttpMethod.Get, address);
            req.Headers.UserAgent.ParseAdd("KickAutoChat");
            using var res = await chatHttp.SendAsync(req, limit.Token);
            return res.IsSuccessStatusCode ? JsonNode.Parse(await res.Content.ReadAsStringAsync(limit.Token)) : null;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or JsonException) { return null; }
    }

    async Task Send(Run r)
    {
        var channel = await GetChannel(r.Channel);
        if (run != r) return;
        while (r.Once.Count > 0 && Fill(r.Once[0], channel) is null)
        {
            Note($"Skipped send-once line, no live info: {r.Once[0]}");
            r.Once.RemoveAt(0);
        }
        var single = r.Once.Count > 0;
        var copy = single || !r.Copy ? null : r.Chat?.Latest(Names, r.Copied, r.SkipEmotes, r.Emotes);
        if (!single && copy is null && r.Messages.Count == 0) return;
        var text = single ? Fill(r.Once[0], channel) : copy?.Text ?? Pick(r, channel);
        if (text is null)
        {
            Note("Skipped: every message needs live stream info and the channel is offline.");
            return;
        }
        var content = string.Concat(text.Trim().EnumerateRunes().Take(MaxLength));
        if (r.Channel != me?.Slug) content = $"{content} {AutoLabel}".Trim();
        try
        {
            var result = await Kick("/public/v1/chat", new { type = "user", broadcaster_user_id = channel["broadcaster_user_id"]!.GetValue<long>(), content });
            if ((result as JsonObject)?["is_sent"]?.ToString() == "false") throw new KickError(403, "Kick did not accept the message.");
        }
        catch (KickError e) when (e.Status is >= 400 and < 500 and not 401 and not 429)
        {
            Advance(r, single, text, copy);
            throw new KickError(e.Status, $"{e.Message}. The message was: {content}", e.RetryAfter);
        }
        r.Sent++;
        lastSent = (r.Channel, DateTime.UtcNow);
        Advance(r, single, text, copy);
        Note($"{me?.Name} in {r.Channel}: {content}");
    }

    static void Advance(Run r, bool single, string text, ChatLine? copy)
    {
        if (single)
        {
            r.Once.RemoveAt(0);
        }
        else if (copy is not null)
        {
            r.Copied = copy.Number;
        }
        else
        {
            r.Last = text;
            r.Next = (r.Next + 1) % r.Messages.Count;
        }
    }
}
