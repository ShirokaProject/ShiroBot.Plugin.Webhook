using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Dashboard;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Webhook;

[BotPlugin(PluginId, Name = "Webhook", Version = "0.1.1", Author = "geruipu", Category = PluginCategory.Integration,
    Models = [],
    GithubRepo = "ShirokaProject/ShiroBot.Plugin.Webhook",
    Description = "开放 HTTP Webhook，把外部推送的消息转发到指定适配器的群或私聊。")]
public sealed partial class Plugin : PluginBase<PluginConfig>
{
    private const string PluginId = "Webhook";
    private const int MaxBodyBytes = 64 * 1024;
    private string? _registeredRoutePrefix;

    protected override Task OnConfigLoadedAsync(PluginConfig config, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        config.RoutePrefix = NormalizeRoutePrefix(config.RoutePrefix);
        config.Targets = NormalizeTargets(config.Targets);
        return Task.CompletedTask;
    }

    protected override Task LoadAsync()
    {
        if (!Context.WebHost.IsEnabled)
        {
            BotLog.Warning("宿主 API 服务未启用，Webhook 无法接收推送。请在宿主配置中开启 HTTP API。");
            return Task.CompletedTask;
        }

        EnsureToken(Settings);
        RegisterDashboard();
        RegisterRoutes(Settings.RoutePrefix);
        return Task.CompletedTask;
    }

    protected override Task OnConfigChangedAsync(
        PluginConfig previous,
        PluginConfig current,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        current.RoutePrefix = NormalizeRoutePrefix(current.RoutePrefix);
        current.Targets = NormalizeTargets(current.Targets);
        EnsureToken(current);
        if (Context.WebHost.IsEnabled) RegisterRoutes(current.RoutePrefix);
        return Task.CompletedTask;
    }

    protected override Task OnUnloadAsync()
    {
        // Custom prefixes use a different route owner, so the host's Webhook cleanup cannot remove them.
        if (_registeredRoutePrefix is { } prefix) Context.WebHost.UnregisterOwner(prefix);
        Context.WebHost.UnregisterOwner(PluginId);
        _registeredRoutePrefix = null;
        return Task.CompletedTask;
    }

    private void RegisterRoutes(string prefix)
    {
        if (string.Equals(_registeredRoutePrefix, prefix, StringComparison.Ordinal)) return;

        var url = Context.WebHost.MapPost(prefix, "push", HandlePushAsync);
        if (_registeredRoutePrefix is { } previous &&
            !string.Equals(previous, prefix, StringComparison.OrdinalIgnoreCase))
            Context.WebHost.UnregisterOwner(previous);

        // Keep the health URL stable for existing reverse proxies and monitors.
        Context.WebHost.MapGet(PluginId, "health", HandleHealthAsync);
        _registeredRoutePrefix = prefix;
        _pushUrl = url;
        BotLog.Info($"Webhook 地址: POST {_pushUrl}");
    }

    private static string NormalizeRoutePrefix(string? value)
    {
        var prefix = value?.Trim() ?? "";
        if (prefix.Length is < 1 or > 96 ||
            prefix.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '_' and not '-'))
            throw new InvalidOperationException("路径前缀需为 1–96 位英文字母、数字、下划线或连字符，不含 /。例如 notify_a8f3。");

        return prefix;
    }

    private void EnsureToken(PluginConfig config)
    {
        if (!string.IsNullOrWhiteSpace(config.Token)) return;

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        config.Token = token;
        Context.Config.SetValue("token", token);
        BotLog.Info("已生成 Webhook 令牌，可在插件配置中查看或修改。");
    }

    private Task<IResult> HandleHealthAsync(HttpContext http)
    {
        http.RequestAborted.ThrowIfCancellationRequested();
        http.Response.Headers.CacheControl = "no-store";
        var enabled = Settings.Enabled;
        return Task.FromResult(DashboardWebJson.Json((JsonNode)new JsonObject
        {
            ["ok"] = enabled,
            ["status"] = enabled ? "ok" : "disabled"
        }, enabled ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable));
    }

    private async Task<IResult> HandlePushAsync(HttpContext http)
    {
        var config = Settings;
        if (!config.Enabled) return Error(StatusCodes.Status503ServiceUnavailable, "disabled", "Webhook 已停用。");
        if (!IsAuthorized(http.Request, config.Token))
            return Error(StatusCodes.Status401Unauthorized, "unauthorized", "令牌无效。");

        PushRequest request;
        try
        {
            request = await ReadRequestAsync(http.Request, http.RequestAborted);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return Error(StatusCodes.Status400BadRequest, "bad_request", ex.Message);
        }

        var segments = new List<MessageSegment>();
        if (!string.IsNullOrWhiteSpace(request.Text)) segments.Add(new TextSegment(request.Text));
        segments.AddRange(request.Images.Where(uri => !string.IsNullOrWhiteSpace(uri))
            .Select(uri => new ImageSegment(uri)));
        if (segments.Count == 0)
            return Error(StatusCodes.Status400BadRequest, "empty_message", "消息内容为空，需要 text 或 images。");

        var targetType = config.TargetType;
        List<PushTarget> targets;
        try
        {
            targets = GetConfiguredTargets(config);
            if (config.AllowOverride)
            {
                if (!string.IsNullOrWhiteSpace(request.Type)) targetType = request.Type.Trim();
                if (request.Targets is not null)
                {
                    if (!string.IsNullOrWhiteSpace(request.Instance) || !string.IsNullOrWhiteSpace(request.Target))
                        throw new InvalidDataException("targets 不能与 instance 或 target 同时使用。");
                    targets = ParseTargets(request.Targets);
                }
                else if (!string.IsNullOrWhiteSpace(request.Target))
                {
                    // A specific recipient replaces the list, so a one-off test cannot fan out accidentally.
                    targets = [new PushTarget(request.Instance?.Trim() is { Length: > 0 } instance
                        ? instance : config.TargetInstance.Trim(), request.Target.Trim())];
                }
                else if (!string.IsNullOrWhiteSpace(request.Instance))
                {
                    targets = targets.Select(target => target with { Instance = request.Instance.Trim() }).Distinct().ToList();
                }
            }
        }
        catch (InvalidDataException ex)
        {
            return Error(StatusCodes.Status400BadRequest, "bad_targets", ex.Message);
        }

        if (targets.Count == 0)
            return Error(StatusCodes.Status500InternalServerError, "no_target", "未配置推送目标，请填写 targets（实例ID:群号或用户ID）。");

        targetType = targetType.Trim().ToLowerInvariant();
        if (targetType is not ("group" or "direct"))
            return Error(StatusCodes.Status400BadRequest, "bad_target_type",
                $"不支持的目标类型: {targetType}，应为 group 或 direct。");

        var instances = Context.GetAdapterInstances();
        var results = new JsonArray();
        foreach (var target in targets)
        {
            http.RequestAborted.ThrowIfCancellationRequested();
            var result = new JsonObject
            {
                ["instance"] = target.Instance,
                ["type"] = targetType,
                ["target"] = target.Id
            };
            results.Add(result);
            if (instances.Count == 0)
            {
                SetDeliveryError(result, StatusCodes.Status503ServiceUnavailable, "no_adapter", "没有运行中的适配器实例。");
                continue;
            }
            if (target.Instance.Length > 0 && instances.All(item => !string.Equals(item.Id, target.Instance, StringComparison.Ordinal)))
            {
                SetDeliveryError(result, StatusCodes.Status503ServiceUnavailable, "instance_unavailable",
                    $"适配器实例 {target.Instance} 未运行。");
                continue;
            }

            try
            {
                var channel = targetType == "group" ? Channel.Group(target.Id) : Channel.Direct(target.Id);
                SentMessage sent;
                if (target.Instance.Length > 0)
                {
                    using (Context.UseInstance(target.Instance))
                        sent = await Context.Message.SendMessageAsync(channel, segments, http.RequestAborted);
                }
                else
                {
                    sent = await Context.Message.SendMessageAsync(channel, segments, http.RequestAborted);
                }

                if (sent.IsSuccess)
                {
                    result["ok"] = true;
                    result["status"] = StatusCodes.Status200OK;
                    result["message_id"] = sent.MessageId;
                }
                else
                {
                    SetDeliveryError(result, StatusCodes.Status502BadGateway, "send_failed", sent.ErrorMessage ?? "适配器发送失败。");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !http.RequestAborted.IsCancellationRequested)
            {
                BotLog.Warning($"Webhook 发送到实例 {target.Instance} 的目标 {target.Id} 失败: {ex.Message}");
                SetDeliveryError(result, StatusCodes.Status502BadGateway, "send_failed", "适配器发送失败，请检查宿主日志。");
            }
        }

        if (results.Count == 1)
        {
            var result = results[0]!;
            return result["ok"]!.GetValue<bool>()
                ? DashboardWebJson.Json((JsonNode)new JsonObject { ["ok"] = true, ["message_id"] = result["message_id"]!.GetValue<string>() })
                : Error(result["status"]!.GetValue<int>(), result["error"]!.GetValue<string>(), result["message"]!.GetValue<string>());
        }

        var succeeded = results.Count(result => result!["ok"]!.GetValue<bool>());
        var response = new JsonObject
        {
            ["ok"] = succeeded == results.Count,
            ["total"] = results.Count,
            ["succeeded"] = succeeded,
            ["failed"] = results.Count - succeeded,
            ["results"] = results
        };
        var status = StatusCodes.Status200OK;
        if (succeeded < results.Count)
        {
            response["error"] = succeeded > 0 ? "partial_failure" : "send_failed";
            response["message"] = $"{succeeded}/{results.Count} 个目标发送成功。请查看 results，仅重试失败目标。";
            status = succeeded > 0 ? StatusCodes.Status207MultiStatus
                : results.All(result => result!["status"]!.GetValue<int>() == StatusCodes.Status503ServiceUnavailable)
                    ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status502BadGateway;
        }
        return DashboardWebJson.Json((JsonNode)response, status);
    }

    private static void SetDeliveryError(JsonObject result, int status, string error, string message)
    {
        result["ok"] = false;
        result["status"] = status;
        result["error"] = error;
        result["message"] = message;
    }

    private static List<PushTarget> GetConfiguredTargets(PluginConfig config) => config.Targets.Length > 0
        ? ParseTargets(config.Targets)
        : string.IsNullOrWhiteSpace(config.TargetId) ? [] : [new PushTarget(config.TargetInstance.Trim(), config.TargetId.Trim())];

    private static string[] NormalizeTargets(string[]? values) => ParseTargets(values ?? [])
        .Select(target => $"{target.Instance}:{target.Id}").ToArray();

    private static List<PushTarget> ParseTargets(IEnumerable<string> values)
    {
        List<PushTarget> targets = [];
        foreach (var value in values)
        {
            var separator = value?.IndexOf(':') ?? -1;
            if (separator <= 0 || separator == value!.Length - 1)
                throw new InvalidDataException("每个推送目标必须为 实例ID:群号或用户ID，例如 milky:123456。");
            var target = new PushTarget(value[..separator].Trim(), value[(separator + 1)..].Trim());
            if (target.Instance.Length == 0 || target.Id.Length == 0 || value.Any(char.IsControl))
                throw new InvalidDataException("推送目标的实例 ID 和群号或用户 ID 不能为空，也不能包含换行等控制字符。");
            if (!targets.Contains(target)) targets.Add(target);
        }
        return targets;
    }

    private static bool IsAuthorized(HttpRequest request, string token)
    {
        if (string.IsNullOrEmpty(token)) return false;

        string? provided = null;
        var authorization = request.Headers.Authorization.ToString();
        if (authorization.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            provided = authorization["Bearer ".Length..].Trim();
        if (string.IsNullOrEmpty(provided)) provided = request.Headers["X-Webhook-Token"].FirstOrDefault();
        if (string.IsNullOrEmpty(provided)) provided = request.Query["token"].FirstOrDefault();
        if (string.IsNullOrEmpty(provided)) return false;

        return CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(provided), Encoding.UTF8.GetBytes(token));
    }

    private static async Task<PushRequest> ReadRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        if (request.ContentLength > MaxBodyBytes) throw new InvalidDataException("请求体过大。");

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) throw new InvalidDataException("请求体过大。");
            buffer.Write(chunk, 0, read);
        }

        var body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        var isJson = request.ContentType?.Contains("json", StringComparison.OrdinalIgnoreCase) == true;
        if (!isJson) return new PushRequest { Text = body };

        using var document = JsonDocument.Parse(body);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new InvalidDataException("JSON 请求体必须是对象。");

        List<string> images = [];
        if (root.TryGetProperty("images", out var array) && array.ValueKind == JsonValueKind.Array)
            images.AddRange(array.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String)
                .Select(item => item.GetString()!));
        else if (GetString(root, "image") is { } image)
            images.Add(image);

        string[]? targets = null;
        if (root.TryGetProperty("targets", out var targetArray))
        {
            if (targetArray.ValueKind != JsonValueKind.Array ||
                targetArray.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                throw new InvalidDataException("targets 必须是 实例ID:群号或用户ID 的字符串数组。");
            targets = targetArray.EnumerateArray().Select(item => item.GetString()!).ToArray();
        }

        return new PushRequest
        {
            Text = GetString(root, "text"),
            Images = images,
            Instance = GetString(root, "instance"),
            Type = GetString(root, "type"),
            Target = GetString(root, "target"),
            Targets = targets
        };
    }

    private static string? GetString(JsonElement root, string name)
    {
        return root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static IResult Error(int statusCode, string code, string message)
    {
        return DashboardWebJson.Json((JsonNode)new JsonObject { ["ok"] = false, ["error"] = code, ["message"] = message }, statusCode);
    }

    private sealed record PushTarget(string Instance, string Id);

    /// <summary>Webhook 消息及可选的本次发送目标。</summary>
    private sealed record PushRequest
    {
        public string? Text { get; init; }
        public List<string> Images { get; init; } = [];
        public string? Instance { get; init; }
        public string? Type { get; init; }
        public string? Target { get; init; }
        public string[]? Targets { get; init; }
    }
}

[ConfigModel]
public sealed class PluginConfig
{
    [ConfigField("关闭后 Webhook 返回 503，不再转发消息。", Label = "启用", Group = "general", GroupLabel = "常规",
        GroupOrder = 10, Order = 10)]
    public bool Enabled { get; set; } = true;

    [ConfigField("调用方通过 Authorization: Bearer <令牌>、X-Webhook-Token 头或 ?token= 传入。留空时自动生成。",
        Label = "令牌", Type = "password", Group = "general", Order = 20)]
    public string Token { get; set; } = "";

    [ConfigField("推送入口为 /plugin/<路径前缀>/push。仅限 1–96 位英文字母、数字、下划线或连字符，请避开其他插件名。修改后立即生效，旧入口失效；需同步调用方地址。健康检查路径不变。",
        Label = "路径前缀", Placeholder = "notify_a8f3", Group = "general", Order = 30)]
    public string RoutePrefix { get; set; } = "Webhook";

    [ConfigField("每项填写 实例ID:群号或用户ID，例如 milky:123456。一次推送发送到全部目标，重复项只发送一次。留空时使用下方旧版单目标配置。",
        Label = "推送目标列表", Placeholder = "milky:123456", Group = "target", GroupLabel = "推送目标", GroupOrder = 20, Order = 10)]
    public string[] Targets { get; set; } = [];

    [ConfigField("旧版单目标配置，仅在推送目标列表为空时使用；留空使用宿主默认适配器。",
        Label = "适配器实例（兼容旧配置）", Placeholder = "milky", Group = "target", Order = 30)]
    public string TargetInstance { get; set; } = "";

    [ConfigField("列表中全部目标使用此类型：group 为群聊，direct 为私聊。", Label = "目标类型", Type = "select", Options = ["group", "direct"],
        Group = "target", Order = 20)]
    public string TargetType { get; set; } = "group";

    [ConfigField("旧版单目标配置，仅在推送目标列表为空时使用。", Label = "目标 ID（兼容旧配置）", Group = "target", Order = 40)]
    public string TargetId { get; set; } = "";

    [ConfigField("允许请求体中的 targets 列表或 instance、type、target 字段覆盖推送目标；指定 target 时仅向该目标发送。",
        Label = "允许请求覆盖目标", Group = "target", Order = 50)]
    public bool AllowOverride { get; set; }
}
