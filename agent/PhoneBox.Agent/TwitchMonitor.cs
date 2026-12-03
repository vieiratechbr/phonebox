using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PhoneBox.Agent;

/// <summary>
/// The streamer's own Twitch channel on the panel (fork feature): live state, chat with moderation, chat modes, ads,
/// alerts, clips and markers. Sign-in is Twitch's device code flow with the public client id in the settings: the agent
/// shows a code, the user enters it at twitch.tv/activate, and the tokens stay in twitch-token.json next to the settings
/// (never sent to the phone). Live data: Helix polled every few seconds, plus EventSub over a WebSocket for chat and alerts.
/// </summary>
public sealed class TwitchMonitor : BackgroundService
{
    public const string Helix = "https://api.twitch.tv/helix/";
    public const string EventSubUrl = "wss://eventsub.wss.twitch.tv/ws";
    /// <summary>Everything the Live page does; asked once at sign-in.</summary>
    public static readonly string[] Scopes =
    [
        "channel:read:ads", "channel:manage:ads", "channel:edit:commercial", "channel:manage:broadcast", "clips:edit",
        "moderator:read:followers", "moderator:manage:banned_users", "moderator:manage:chat_messages",
        "moderator:manage:chat_settings", "moderator:manage:shoutouts", "user:read:chat", "user:write:chat",
        "channel:read:subscriptions", "bits:read",
    ];
    internal const int ChatKept = 80, EventsKept = 40;

    private readonly ConfigStore _cfg;
    private readonly ILogger<TwitchMonitor> _log;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private readonly Lock _gate = new();
    private readonly LinkedList<TwitchChatLine> _chat = new();
    private readonly LinkedList<TwitchEvent> _events = new();

    private TwitchToken? _token;
    private TwitchDeviceLogin? _device;
    private CancellationTokenSource? _deviceCts;
    private volatile string? _error;
    private volatile bool _live;
    private int _viewers;
    private long _startedAt;
    private string? _title, _game;
    private int? _followers;
    private TwitchAds? _ads;
    private TwitchChatModes? _modes;
    private long _updated;
    private volatile bool _eventsub;
    private readonly SemaphoreSlim _poke = new(0, 1);

    public TwitchMonitor(ConfigStore cfg, ILogger<TwitchMonitor> log)
    {
        _cfg = cfg; _log = log;
        _token = LoadToken();
    }

    private string TokenPath => Path.Combine(_cfg.DataDir, "twitch-token.json");
    private string ClientId => _cfg.Get().Twitch.ClientId.Trim();

    // ------------------------------------------------------------ the phone's view
    public object Snapshot()
    {
        var c = _cfg.Get().Twitch;
        var t = _token;
        var d = _device;
        lock (_gate)
        {
            return new
            {
                enabled = c.Enabled,
                signedIn = t is not null,
                login = t?.Login,
                name = t?.DisplayName ?? t?.Login,
                error = _error,
                device = d is null ? null : new { code = d.UserCode, uri = d.VerificationUri, expiresAt = d.ExpiresAt },
                eventsub = _eventsub,
                live = _live,
                viewers = _viewers,
                startedAt = _startedAt,
                title = _title,
                game = _game,
                followers = _followers,
                ads = _ads,
                modes = _modes,
                chat = _chat.ToArray(),
                events = _events.ToArray(),
                updated = _updated,
            };
        }
    }

    // ------------------------------------------------------------ sign-in (device code flow)
    public async Task<object> StartLoginAsync(CancellationToken ct)
    {
        if (ClientId.Length == 0) throw new InvalidOperationException("Set the Twitch client id first");
        using var res = await _http.PostAsync("https://id.twitch.tv/oauth2/device", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = ClientId,
            ["scopes"] = string.Join(' ', Scopes),
        }), ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Twitch refused the sign-in: " + Message(body));
        var j = JsonNode.Parse(body)!;
        var login = new TwitchDeviceLogin(
            (string)j["device_code"]!, (string)j["user_code"]!, (string)j["verification_uri"]!,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000L * ((int?)j["expires_in"] ?? 1800),
            Math.Max(1, (int?)j["interval"] ?? 5));
        _deviceCts?.Cancel();
        var cts = new CancellationTokenSource(TimeSpan.FromSeconds(((int?)j["expires_in"] ?? 1800) + 5));
        _deviceCts = cts;
        _device = login;
        _ = Task.Run(() => WaitForLogin(login, cts.Token), CancellationToken.None);
        return new { code = login.UserCode, uri = login.VerificationUri, expiresAt = login.ExpiresAt };
    }

    public void CancelLogin()
    {
        _deviceCts?.Cancel();
        _device = null;
    }

    public void SignOut()
    {
        CancelLogin();
        _token = null;
        try { File.Delete(TokenPath); } catch { }
        lock (_gate) { _chat.Clear(); _events.Clear(); _live = false; _ads = null; _modes = null; }
        Poke();
    }

    private async Task WaitForLogin(TwitchDeviceLogin login, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await Task.Delay(login.Interval * 1000, ct);
                using var res = await _http.PostAsync("https://id.twitch.tv/oauth2/token", new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["client_id"] = ClientId,
                    ["scopes"] = string.Join(' ', Scopes),
                    ["device_code"] = login.DeviceCode,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                }), ct);
                var body = await res.Content.ReadAsStringAsync(ct);
                if (res.IsSuccessStatusCode)
                {
                    var token = await CompleteToken(JsonNode.Parse(body)!, ct);
                    _token = token;
                    SaveToken(token);
                    _device = null;
                    _error = null;
                    _log.LogInformation("twitch: signed in as {Login}", token.Login);
                    Poke();
                    return;
                }
                var msg = Message(body);
                if (msg.Contains("authorization_pending", StringComparison.OrdinalIgnoreCase)) continue;
                if (msg.Contains("slow_down", StringComparison.OrdinalIgnoreCase)) { await Task.Delay(5000, ct); continue; }
                _error = "Twitch sign-in: " + msg;
                _device = null;
                return;
            }
        }
        catch (OperationCanceledException) { if (_device == login) _device = null; }
        catch (Exception ex) { _error = "Twitch sign-in: " + ex.Message; _device = null; }
    }

    /// <summary>A token response plus who it belongs to (oauth2/validate).</summary>
    private async Task<TwitchToken> CompleteToken(JsonNode j, CancellationToken ct)
    {
        var access = (string)j["access_token"]!;
        var refresh = (string?)j["refresh_token"];
        var expires = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 1000L * ((int?)j["expires_in"] ?? 3600);
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
        req.Headers.Authorization = new AuthenticationHeaderValue("OAuth", access);
        using var res = await _http.SendAsync(req, ct);
        var v = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
        if (!res.IsSuccessStatusCode) throw new InvalidOperationException("Twitch did not accept the new token");
        var login = (string)v["login"]!;
        var id = (string)v["user_id"]!;
        return new TwitchToken(access, refresh, expires, id, login, _token?.UserId == id ? _token.DisplayName : null);
    }

    private async Task<bool> RefreshAsync(TwitchToken used, CancellationToken ct)
    {
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is null) return false;
            if (_token.AccessToken != used.AccessToken) return true; // another request refreshed it meanwhile
            if (string.IsNullOrEmpty(_token.RefreshToken)) { SignOutExpired(); return false; }
            using var res = await _http.PostAsync("https://id.twitch.tv/oauth2/token", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = ClientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = _token.RefreshToken,
            }), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                _log.LogWarning("twitch: refresh refused: {Msg}", Message(body));
                if (res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized) SignOutExpired();
                return false;
            }
            var token = await CompleteToken(JsonNode.Parse(body)!, ct);
            token = token with { DisplayName = _token.DisplayName };
            _token = token;
            SaveToken(token);
            return true;
        }
        finally { _tokenGate.Release(); }
    }

    private void SignOutExpired()
    {
        _token = null;
        try { File.Delete(TokenPath); } catch { }
        _error = "The Twitch sign-in expired: connect again in Settings";
    }

    private TwitchToken? LoadToken()
    {
        try { return File.Exists(TokenPath) ? JsonSerializer.Deserialize<TwitchToken>(File.ReadAllText(TokenPath)) : null; }
        catch { return null; }
    }

    private void SaveToken(TwitchToken t)
    {
        var tmp = TokenPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(t));
        File.Move(tmp, TokenPath, overwrite: true);
    }

    // ------------------------------------------------------------ Helix
    /// <summary>One Helix call with the user's token; a 401 refreshes the token once.</summary>
    internal async Task<JsonNode?> CallAsync(HttpMethod method, string pathAndQuery, object? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            var token = _token ?? throw new TwitchException(401, "not signed in to Twitch");
            using var req = new HttpRequestMessage(method, Helix + pathAndQuery);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            req.Headers.Add("Client-Id", ClientId);
            if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.StatusCode == HttpStatusCode.Unauthorized && attempt == 0 && await RefreshAsync(token, ct)) continue;
            if (!res.IsSuccessStatusCode) throw new TwitchException((int)res.StatusCode, Message(text));
            return text.Length == 0 ? null : JsonNode.Parse(text);
        }
    }

    private static string Message(string body)
    {
        try { var j = JsonNode.Parse(body); return (string?)j?["message"] ?? (string?)j?["error"] ?? body; }
        catch { return body.Length > 200 ? body[..200] : body; }
    }

    // ------------------------------------------------------------ the loop
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        Task? eventsub = null;
        CancellationTokenSource? eventsubCts = null;
        string? eventsubUser = null;
        var lastSlow = 0L;
        while (!ct.IsCancellationRequested)
        {
            var c = _cfg.Get().Twitch;
            var token = _token;
            if (!c.Enabled || token is null)
            {
                eventsubCts?.Cancel(); eventsub = null; eventsubUser = null; _eventsub = false;
                await Wait(2000, ct);
                continue;
            }
            // one EventSub connection per signed-in user; it reconnects by itself
            if (eventsub is null || eventsub.IsCompleted || eventsubUser != token.UserId)
            {
                eventsubCts?.Cancel();
                eventsubCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                eventsubUser = token.UserId;
                var run = eventsubCts.Token;
                eventsub = Task.Run(() => EventSubLoop(token.UserId, run), CancellationToken.None);
            }
            try
            {
                var now = Environment.TickCount64;
                await PollAsync(token, slow: now - lastSlow > 60_000, ct);
                if (now - lastSlow > 60_000) lastSlow = now;
                _error = null;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                if (_error != ex.Message) _log.LogWarning("twitch: {Msg}", ex.Message);
                _error = ex.Message;
            }
            await Wait(_live ? 5000 : 15_000, ct);
        }
        eventsubCts?.Cancel();
    }

    private async Task Wait(int ms, CancellationToken ct)
    {
        try { await _poke.WaitAsync(ms, ct); } catch (OperationCanceledException) { }
    }

    private void Poke()
    {
        try { _poke.Release(); } catch (SemaphoreFullException) { }
    }

    private async Task PollAsync(TwitchToken token, bool slow, CancellationToken ct)
    {
        var id = token.UserId;
        var stream = (await CallAsync(HttpMethod.Get, $"streams?user_id={id}", null, ct))?["data"]?.AsArray().FirstOrDefault();
        var channel = (await CallAsync(HttpMethod.Get, $"channels?broadcaster_id={id}", null, ct))?["data"]?.AsArray().FirstOrDefault();
        TwitchAds? ads = null;
        try
        {
            var a = (await CallAsync(HttpMethod.Get, $"channels/ads?broadcaster_id={id}", null, ct))?["data"]?.AsArray().FirstOrDefault();
            if (a is not null)
                ads = new TwitchAds(Ms(a["next_ad_at"]), Ms(a["last_ad_at"]), (int?)a["duration"] ?? 0,
                    1000L * ((int?)a["preroll_free_time"] ?? 0), (int?)a["snooze_count"] ?? 0, Ms(a["snooze_refresh_at"]));
        }
        catch (TwitchException ex) when (ex.Status is 400 or 403) { } // not an affiliate or partner: no ads
        var m = (await CallAsync(HttpMethod.Get, $"chat/settings?broadcaster_id={id}&moderator_id={id}", null, ct))?["data"]?.AsArray().FirstOrDefault();
        int? followers = _followers;
        if (slow || followers is null)
        {
            followers = (int?)(await CallAsync(HttpMethod.Get, $"channels/followers?broadcaster_id={id}&first=1", null, ct))?["total"];
            if (token.DisplayName is null)
            {
                var u = (await CallAsync(HttpMethod.Get, $"users?id={id}", null, ct))?["data"]?.AsArray().FirstOrDefault();
                if (u is not null && _token is { } cur && cur.UserId == id) { _token = cur with { DisplayName = (string?)u["display_name"] }; SaveToken(_token); }
            }
        }
        lock (_gate)
        {
            _live = stream is not null;
            _viewers = (int?)stream?["viewer_count"] ?? 0;
            _startedAt = stream is null ? 0 : Ms(stream["started_at"]);
            _title = (string?)stream?["title"] ?? (string?)channel?["title"];
            _game = (string?)stream?["game_name"] ?? (string?)channel?["game_name"];
            _followers = followers;
            _ads = ads;
            if (m is not null)
                _modes = new TwitchChatModes((bool?)m["slow_mode"] ?? false, (int?)m["slow_mode_wait_time"] ?? 0, (bool?)m["emote_mode"] ?? false,
                    (bool?)m["follower_mode"] ?? false, (bool?)m["subscriber_mode"] ?? false, (bool?)m["unique_chat_mode"] ?? false);
            _updated = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }
    }

    /// <summary>A Twitch time as Unix ms: RFC 3339 text (streams, EventSub) or Unix seconds (the ads schedule sends numbers).</summary>
    internal static long Ms(JsonNode? value)
    {
        if (value is not JsonValue v) return 0;
        if (v.TryGetValue<long>(out var n)) return n <= 0 ? 0 : n < 100_000_000_000 ? n * 1000 : n;
        if (v.TryGetValue<string>(out var s) && s.Length > 0)
        {
            if (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var t)) return t <= 0 ? 0 : t < 100_000_000_000 ? t * 1000 : t;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)) return d.ToUnixTimeMilliseconds();
        }
        return 0;
    }

    // ------------------------------------------------------------ EventSub (chat and alerts)
    private async Task EventSubLoop(string userId, CancellationToken ct)
    {
        var url = EventSubUrl;
        var backoff = 2000;
        while (!ct.IsCancellationRequested)
        {
            string? next = null;
            try
            {
                next = await EventSubSession(url, userId, url == EventSubUrl, ct);
                backoff = 2000;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _log.LogInformation("twitch: chat connection lost ({Msg})", ex.Message);
            }
            _eventsub = false;
            if (next is not null) { url = next; continue; } // Twitch asked to move: subscriptions carry over
            url = EventSubUrl;
            try { await Task.Delay(backoff, ct); } catch (OperationCanceledException) { break; }
            backoff = Math.Min(backoff * 2, 60_000);
        }
        _eventsub = false;
    }

    /// <summary>One WebSocket session; returns the reconnect URL when Twitch asks to move, null when it ends.</summary>
    private async Task<string?> EventSubSession(string url, string userId, bool subscribe, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        await ws.ConnectAsync(new Uri(url), ct);
        var keepalive = 30;
        var buffer = new byte[64 * 1024];
        while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(keepalive + 15));
            using var ms = new MemoryStream();
            WebSocketReceiveResult r;
            try
            {
                do
                {
                    r = await ws.ReceiveAsync(buffer, wait.Token);
                    if (r.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buffer, 0, r.Count);
                } while (!r.EndOfMessage);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("no keepalive from Twitch"); }

            var msg = JsonNode.Parse(ms.ToArray());
            var type = (string?)msg?["metadata"]?["message_type"];
            switch (type)
            {
                case "session_welcome":
                    keepalive = (int?)msg!["payload"]!["session"]!["keepalive_timeout_seconds"] ?? 30;
                    if (subscribe) await SubscribeAll((string)msg["payload"]!["session"]!["id"]!, userId, ct);
                    _eventsub = true;
                    break;
                case "session_reconnect":
                    return (string?)msg!["payload"]!["session"]!["reconnect_url"];
                case "notification":
                    try { Handle((string?)msg!["metadata"]!["subscription_type"], msg["payload"]!["event"]!); }
                    catch (Exception ex) { _log.LogDebug("twitch: event not read: {Msg}", ex.Message); }
                    break;
                case "revocation":
                    _log.LogWarning("twitch: Twitch ended the {Type} subscription", (string?)msg!["payload"]?["subscription"]?["type"]);
                    break;
            }
        }
        return null;
    }

    private async Task SubscribeAll(string session, string userId, CancellationToken ct)
    {
        var both = new { broadcaster_user_id = userId, user_id = userId };
        var broadcaster = new { broadcaster_user_id = userId };
        var subs = new (string Type, string Version, object Condition)[]
        {
            ("channel.chat.message", "1", both),
            ("channel.chat.message_delete", "1", both),
            ("channel.chat.clear", "1", both),
            ("channel.chat.clear_user_messages", "1", both),
            ("channel.chat_settings.update", "1", both),
            ("channel.follow", "2", new { broadcaster_user_id = userId, moderator_user_id = userId }),
            ("channel.subscribe", "1", broadcaster),
            ("channel.subscription.gift", "1", broadcaster),
            ("channel.subscription.message", "1", broadcaster),
            ("channel.cheer", "1", broadcaster),
            ("channel.raid", "1", new { to_broadcaster_user_id = userId }),
            ("channel.ad_break.begin", "1", broadcaster),
            ("stream.online", "1", broadcaster),
            ("stream.offline", "1", broadcaster),
        };
        foreach (var (type, version, condition) in subs)
        {
            try
            {
                await CallAsync(HttpMethod.Post, "eventsub/subscriptions",
                    new { type, version, condition, transport = new { method = "websocket", session_id = session } }, ct);
            }
            catch (TwitchException ex) { _log.LogInformation("twitch: no {Type} events ({Msg})", type, ex.Message); }
        }
    }

    private void Handle(string? type, JsonNode e)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        string Name(string prefix = "user") => (string?)e[prefix + "_name"] ?? (string?)e[prefix + "_login"] ?? "?";
        lock (_gate)
        {
            switch (type)
            {
                case "channel.chat.message":
                    var badges = e["badges"]?.AsArray().Select(b => (string?)b?["set_id"]).OfType<string>().ToArray() ?? [];
                    AddChat(new TwitchChatLine((string)e["message_id"]!, (string)e["chatter_user_id"]!, (string?)e["chatter_user_login"] ?? "",
                        Name("chatter_user"), (string?)e["color"], (string?)e["message"]?["text"] ?? "", badges, now));
                    break;
                case "channel.chat.message_delete":
                    var gone = (string?)e["message_id"];
                    for (var n = _chat.First; n is not null; n = n.Next) if (n.Value.Id == gone) { _chat.Remove(n); break; }
                    break;
                case "channel.chat.clear":
                    _chat.Clear();
                    break;
                case "channel.chat.clear_user_messages":
                    var target = (string?)e["target_user_id"];
                    for (var n = _chat.First; n is not null;) { var next = n.Next; if (n.Value.UserId == target) _chat.Remove(n); n = next; }
                    break;
                case "channel.chat_settings.update":
                    _modes = new TwitchChatModes((bool?)e["slow_mode"] ?? false, (int?)e["slow_mode_wait_time_seconds"] ?? 0, (bool?)e["emote_mode"] ?? false,
                        (bool?)e["follower_mode"] ?? false, (bool?)e["subscriber_mode"] ?? false, (bool?)e["unique_chat_mode"] ?? false);
                    break;
                case "channel.follow":
                    AddEvent(new TwitchEvent("follow", Name(), null, (string?)e["user_id"], now));
                    if (_followers is { } f) _followers = f + 1;
                    break;
                case "channel.subscribe":
                    if ((bool?)e["is_gift"] != true) AddEvent(new TwitchEvent("sub", Name(), Tier((string?)e["tier"]), (string?)e["user_id"], now));
                    break;
                case "channel.subscription.message":
                    AddEvent(new TwitchEvent("resub", Name(), $"{(int?)e["cumulative_months"] ?? 0} meses · {Tier((string?)e["tier"])}", (string?)e["user_id"], now));
                    break;
                case "channel.subscription.gift":
                    var who = (bool?)e["is_anonymous"] == true ? "Anônimo" : Name();
                    AddEvent(new TwitchEvent("gift", who, $"{(int?)e["total"] ?? 1} subs · {Tier((string?)e["tier"])}", (string?)e["user_id"], now));
                    break;
                case "channel.cheer":
                    AddEvent(new TwitchEvent("cheer", (bool?)e["is_anonymous"] == true ? "Anônimo" : Name(), $"{(int?)e["bits"] ?? 0} bits", (string?)e["user_id"], now));
                    break;
                case "channel.raid":
                    AddEvent(new TwitchEvent("raid", Name("from_broadcaster_user"), $"{(int?)e["viewers"] ?? 0} pessoas", (string?)e["from_broadcaster_user_id"], now));
                    break;
                case "channel.ad_break.begin":
                    var len = (int?)e["duration_seconds"] ?? 0;
                    AddEvent(new TwitchEvent("ad", (bool?)e["is_automatic"] == true ? "Anúncio automático" : "Anúncio", $"{len} s", null, now));
                    if (_ads is { } ads) _ads = ads with { LastAt = now, Duration = len };
                    Poke();
                    break;
                case "stream.online":
                    _live = true; _startedAt = Ms(e["started_at"]);
                    AddEvent(new TwitchEvent("online", "Live no ar", null, null, now));
                    Poke();
                    break;
                case "stream.offline":
                    _live = false;
                    AddEvent(new TwitchEvent("offline", "Live encerrada", null, null, now));
                    Poke();
                    break;
            }
        }
    }

    private static string Tier(string? t) => t switch { "2000" => "Tier 2", "3000" => "Tier 3", _ => "Tier 1" };

    private void AddChat(TwitchChatLine line)
    {
        _chat.AddLast(line);
        while (_chat.Count > ChatKept) _chat.RemoveFirst();
    }

    private void AddEvent(TwitchEvent e)
    {
        _events.AddFirst(e);
        while (_events.Count > EventsKept) _events.RemoveLast();
    }

    // ------------------------------------------------------------ actions from the phone
    /// <summary>Runs one panel action; the error text for the phone, or null when Twitch did it.</summary>
    public async Task<string?> ActAsync(string action, IReadOnlyDictionary<string, string?> a, CancellationToken ct)
    {
        var token = _token;
        if (!_cfg.Get().Twitch.Enabled || token is null) return "Twitch is not connected";
        var id = token.UserId;
        string? Arg(string key) => a.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v.Trim() : null;
        string Need(string key) => Arg(key) ?? throw new ArgumentException($"missing {key}");
        static string Q(string v) => Uri.EscapeDataString(v);
        try
        {
            switch (action)
            {
                case "say":
                    var text = Need("text");
                    if (text.Length > 500) text = text[..500];
                    await CallAsync(HttpMethod.Post, "chat/messages", new { broadcaster_id = id, sender_id = id, message = text }, ct);
                    break;
                case "delete":
                    await CallAsync(HttpMethod.Delete, $"moderation/chat?broadcaster_id={id}&moderator_id={id}&message_id={Q(Need("id"))}", null, ct);
                    lock (_gate) { var gone = Arg("id"); for (var n = _chat.First; n is not null; n = n.Next) if (n.Value.Id == gone) { _chat.Remove(n); break; } }
                    break;
                case "clear":
                    await CallAsync(HttpMethod.Delete, $"moderation/chat?broadcaster_id={id}&moderator_id={id}", null, ct);
                    break;
                case "timeout":
                    var seconds = Math.Clamp(int.TryParse(Arg("seconds"), out var s) ? s : 600, 1, 1_209_600);
                    await CallAsync(HttpMethod.Post, $"moderation/bans?broadcaster_id={id}&moderator_id={id}",
                        new { data = new { user_id = Need("user"), duration = seconds, reason = "PhoneBox" } }, ct);
                    break;
                case "ban":
                    await CallAsync(HttpMethod.Post, $"moderation/bans?broadcaster_id={id}&moderator_id={id}",
                        new { data = new { user_id = Need("user"), reason = "PhoneBox" } }, ct);
                    break;
                case "unban":
                    await CallAsync(HttpMethod.Delete, $"moderation/bans?broadcaster_id={id}&moderator_id={id}&user_id={Q(Need("user"))}", null, ct);
                    break;
                case "mode":
                    var on = Arg("on") is "1" or "true";
                    object patch = Need("mode") switch
                    {
                        "slow" => new { slow_mode = on, slow_mode_wait_time = on ? Math.Clamp(int.TryParse(Arg("seconds"), out var w) ? w : 30, 3, 120) : (int?)null },
                        "emote" => new { emote_mode = on },
                        "followers" => new { follower_mode = on, follower_mode_duration = on ? 0 : (int?)null },
                        "subscribers" => new { subscriber_mode = on },
                        "unique" => new { unique_chat_mode = on },
                        _ => throw new ArgumentException("unknown chat mode"),
                    };
                    var updated = (await CallAsync(HttpMethod.Patch, $"chat/settings?broadcaster_id={id}&moderator_id={id}", patch, ct))?["data"]?.AsArray().FirstOrDefault();
                    if (updated is not null)
                        lock (_gate)
                            _modes = new TwitchChatModes((bool?)updated["slow_mode"] ?? false, (int?)updated["slow_mode_wait_time"] ?? 0, (bool?)updated["emote_mode"] ?? false,
                                (bool?)updated["follower_mode"] ?? false, (bool?)updated["subscriber_mode"] ?? false, (bool?)updated["unique_chat_mode"] ?? false);
                    break;
                case "ad":
                    var length = Math.Clamp(int.TryParse(Arg("length"), out var l) ? l : 30, 30, 180);
                    await CallAsync(HttpMethod.Post, "channels/commercial", new { broadcaster_id = id, length }, ct);
                    break;
                case "snooze":
                    await CallAsync(HttpMethod.Post, $"channels/ads/schedule/snooze?broadcaster_id={id}", null, ct);
                    break;
                case "clip":
                    await CallAsync(HttpMethod.Post, $"clips?broadcaster_id={id}", null, ct);
                    lock (_gate) AddEvent(new TwitchEvent("clip", "Clipe criado", null, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    break;
                case "marker":
                    await CallAsync(HttpMethod.Post, "streams/markers", new { user_id = id, description = Arg("text") ?? "PhoneBox" }, ct);
                    lock (_gate) AddEvent(new TwitchEvent("marker", "Marcador na VOD", null, null, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
                    break;
                case "title":
                    var title = Need("text");
                    await CallAsync(HttpMethod.Patch, $"channels?broadcaster_id={id}", new { title = title.Length > 140 ? title[..140] : title }, ct);
                    break;
                case "game":
                    var found = (await CallAsync(HttpMethod.Get, $"search/categories?query={Q(Need("text"))}&first=1", null, ct))?["data"]?.AsArray().FirstOrDefault()
                        ?? throw new ArgumentException("no category with that name");
                    await CallAsync(HttpMethod.Patch, $"channels?broadcaster_id={id}", new { game_id = (string)found["id"]! }, ct);
                    break;
                case "shoutout":
                    await CallAsync(HttpMethod.Post, $"chat/shoutouts?from_broadcaster_id={id}&to_broadcaster_id={Q(Need("user"))}&moderator_id={id}", null, ct);
                    break;
                default:
                    return "unknown action";
            }
            Poke();
            return null;
        }
        catch (TwitchException ex) { return ex.Message; }
        catch (ArgumentException ex) { return ex.Message; }
        catch (HttpRequestException ex) { return "Twitch did not answer: " + ex.Message; }
    }
}

public sealed class TwitchException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record TwitchToken(string AccessToken, string? RefreshToken, long ExpiresAt, string UserId, string Login, string? DisplayName);
public sealed record TwitchDeviceLogin(string DeviceCode, string UserCode, string VerificationUri, long ExpiresAt, int Interval);
public sealed record TwitchAds(long NextAt, long LastAt, int Duration, long PrerollFreeMs, int SnoozeCount, long SnoozeRefreshAt);
public sealed record TwitchChatModes(bool Slow, int SlowWait, bool Emote, bool Followers, bool Subscribers, bool Unique);
public sealed record TwitchChatLine(string Id, string UserId, string Login, string Name, string? Color, string Text, string[] Badges, long At);
public sealed record TwitchEvent(string Kind, string Name, string? Detail, string? UserId, long At);
