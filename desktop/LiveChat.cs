using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

sealed record ChatLine(int Number, string Id, string User, string Color, string Text, string ReplyTo, string Time);

// Reads a channel's public chat from the feed Kick's own website uses, which needs no login.
// Kick doesn't document it, so it can change. Runs on the UI thread, like Bot.
sealed partial class LiveChat(HttpClient http, string socketUrl = "wss://ws-{0}.pusher.com")
{
    const int Keep = 200;

    readonly string client = Guid.NewGuid().ToString();
    readonly List<ChatLine> lines = [];
    CancellationTokenSource? stop;
    string status = "";
    int count;

    public string Channel { get; private set; } = "";

    public object State() => new
    {
        status,
        lines = lines.Select(l => new { id = l.Id, user = l.User, color = l.Color, text = l.Text, replyTo = l.ReplyTo, time = l.Time }),
    };

    public void Watch(string slug)
    {
        if (slug == Channel) return;
        stop?.Cancel();
        stop = null;
        lines.Clear();
        Channel = slug;
        status = slug == "" ? "" : "Connecting…";
        if (slug == "") return;
        stop = new();
        _ = Run(slug, stop.Token);
    }

    // The newest message worth repeating that arrived after the given one. Leaves out your own messages, chat bots, commands and links.
    public ChatLine? Latest(string? me, int after, bool skipEmotes) => lines.LastOrDefault(l =>
        l.Number > after && l.Text.Trim() is { Length: > 0 } text && !text.StartsWith('!') && !Link().IsMatch(text) && !(skipEmotes && OnlyEmotes(text))
        && !new[] { me, "KickBot", "BotRix" }.Contains(l.User, StringComparer.OrdinalIgnoreCase));

    // Kick emotes arrive as [emote:123:name]. Emoji count as emotes too.
    static bool OnlyEmotes(string text) => Emote().Replace(text, "").EnumerateRunes().All(r => Rune.GetUnicodeCategory(r)
        is UnicodeCategory.OtherSymbol or UnicodeCategory.ModifierSymbol or UnicodeCategory.NonSpacingMark or UnicodeCategory.Format or UnicodeCategory.SpaceSeparator);

    [GeneratedRegex(@"\[emote:\d+:[^\]]*\]")] private static partial Regex Emote();
    [GeneratedRegex(@"://|\w\.[a-z]{2,}", RegexOptions.IgnoreCase)] private static partial Regex Link();

    async Task Run(string slug, CancellationToken cancel)
    {
        (string Id, string Room)? found = null;
        var wait = 2;
        while (true)
        {
            var problem = "Disconnected.";
            try
            {
                found ??= await Find(slug, cancel);
                await Read(found.Value.Id, found.Value.Room, () => wait = 2, cancel);
            }
            catch (KickError e) { problem = e.Message; }
            catch (Exception) { }
            if (cancel.IsCancellationRequested) return;
            status = $"{problem} Trying again…";
            try { await Task.Delay(TimeSpan.FromSeconds(wait), cancel); }
            catch (OperationCanceledException) { return; }
            wait = Math.Min(wait * 2, 60);
        }
    }

    async Task<(string Id, string Room)> Find(string slug, CancellationToken cancel)
    {
        var json = await Ask(new(HttpMethod.Get, $"https://kick.com/api/v2/channels/{Uri.EscapeDataString(slug)}"), cancel);
        return json?["id"]?.ToString() is { } id && json["chatroom"]?["id"]?.ToString() is { } room
            ? (id, room)
            : throw new KickError(502, "Kick didn't share this chat.");
    }

    async Task<JsonNode?> Ask(HttpRequestMessage request, CancellationToken cancel)
    {
        using var req = request;
        req.Headers.UserAgent.ParseAdd("KickAutoChat");
        using var res = await http.SendAsync(req, cancel);
        if (res.StatusCode == HttpStatusCode.NotFound) throw new KickError(404, "Kick couldn't find this chat.");
        if (!res.IsSuccessStatusCode) throw new KickError((int)res.StatusCode, $"Kick said {(int)res.StatusCode}.");
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(cancel));
    }

    async Task Read(string id, string room, Action connected, CancellationToken cancel)
    {
        // Kick picks the address, so ask again on every connection.
        var body = JsonSerializer.Serialize(new { client = new { id = client, type = "web" }, capabilities = new { accepted_providers = new[] { new { provider = "pusher" } } } });
        var answer = await Ask(new(HttpMethod.Post, $"https://web.kick.com/api/v1/realtime/channels/{id}/chat/connection") { Content = new StringContent(body, Encoding.UTF8, "application/json") }, cancel);
        var login = (answer?["data"]?["connections"] as JsonArray)?.FirstOrDefault(c => c?["provider"]?.ToString() == "pusher")?["credentials"];
        if (login?["app_key"]?.ToString() is not { } key || login["cluster"]?.ToString() is not { } cluster)
            throw new KickError(502, "Kick changed how live chat works.");

        using var socket = new ClientWebSocket();
        // Notices a dead connection, such as after the PC sleeps.
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(30);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(20);
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel))
        {
            limit.CancelAfter(TimeSpan.FromSeconds(15));
            await socket.ConnectAsync(new Uri($"{string.Format(socketUrl, cluster)}/app/{key}?protocol=7&client=KickAutoChat&version=1.0"), limit.Token);
        }
        Task Send(string name, object data) => socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { @event = name, data }), WebSocketMessageType.Text, true, cancel);

        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            message.SetLength(0);
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), cancel);
                if (part.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, part.Count);
            } while (!part.EndOfMessage);
            // Another channel may have been picked while this message was arriving.
            cancel.ThrowIfCancellationRequested();

            var json = Parse(Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length));
            var name = Get(json, "event");
            switch (name)
            {
                case "pusher:connection_established": await Send("pusher:subscribe", new { auth = "", channel = $"chatrooms.{room}.v2" }); break;
                case "pusher:ping": await Send("pusher:pong", new { }); break;
                case "pusher:error" or "pusher:subscription_error": throw new KickError(502, "Kick refused the live chat connection.");
                case "pusher_internal:subscription_succeeded":
                    status = "Connected";
                    connected();
                    break;
                default: Apply(name, Parse(Get(json, "data"))); break;
            }
        }
    }

    void Apply(string name, JsonObject? data)
    {
        switch (name)
        {
            case @"App\Events\ChatMessageEvent":
                var sender = data?["sender"] as JsonObject;
                var line = new ChatLine(
                    ++count, Get(data, "id"), Get(sender, "username"), Get(sender?["identity"] as JsonObject, "color"), Get(data, "content"),
                    Get((data?["metadata"] as JsonObject)?["original_sender"] as JsonObject, "username"),
                    (DateTimeOffset.TryParse(Get(data, "created_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at.LocalDateTime : DateTime.Now).ToString("t"));
                if (line.Id == "" || line.User == "" || lines.Any(l => l.Id == line.Id)) return;
                lines.Add(line);
                if (lines.Count > Keep) lines.RemoveAt(0);
                break;
            case @"App\Events\MessageDeletedEvent":
                var deleted = Get(data?["message"] as JsonObject, "id");
                lines.RemoveAll(l => l.Id == deleted);
                break;
            case @"App\Events\UserBannedEvent":
                var banned = Get(data?["user"] as JsonObject, "username");
                lines.RemoveAll(l => l.User.Equals(banned, StringComparison.OrdinalIgnoreCase));
                break;
            case @"App\Events\ChatroomClearEvent":
                lines.Clear();
                break;
        }
    }

    static JsonObject? Parse(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    static string Get(JsonObject? from, string key) => from?[key]?.ToString() ?? "";
}
