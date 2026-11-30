using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using ShiroBot.SDK.Abstractions;
using ShiroBot.SDK.Config;
using ShiroBot.SDK.Core;
using ShiroBot.SDK.Models;
using ShiroBot.SDK.Plugin;

namespace ShiroBot.Plugin.Webhook;

[BotPlugin(PluginId, Name = "Webhook", Version = "1.0.0", Author = "geruipu", Category = PluginCategory.Integration,
    Description = "开放 HTTP Webhook，把外部推送的消息转发到指定适配器的群或私聊。")]
public sealed class Plugin : PluginBase<PluginConfig>
{
    private const string PluginId = "Webhook";
    private const int MaxBodyBytes = 64 * 1024;

    protected override Task LoadAsync()
    {
        if (!Context.WebHost.IsEnabled)
        {
            BotLog.Warning("宿主 API 服务未启用，Webhook 无法接收推送。请在宿主配置中开启 HTTP API。");
            return Task.CompletedTask;
        }

        EnsureToken();
        // The host removes this route when the plugin unloads.
        var url = Context.WebHost.MapPost(PluginId, "push", HandlePushAsync);
        BotLog.Info($"Webhook 地址: POST {url}");
        return Task.CompletedTask;
    }

    protected override Task OnConfigChangedAsync(
        PluginConfig previous,
        PluginConfig current,
        CancellationToken cancellationToken)
    {
        // The route reads Settings on every request, so changes apply without re-registering.
        EnsureToken();
        return Task.CompletedTask;
    }

    private void EnsureToken()
    {
        if (!string.IsNullOrWhiteSpace(Settings.Token)) return;

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        Settings.Token = token;
        Context.Config.SetValue("token", token);
        BotLog.Info("已生成 Webhook 令牌，可在插件配置中查看或修改。");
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

        var instanceId = config.TargetInstance.Trim();
        var targetType = config.TargetType;
        var targetId = config.TargetId.Trim();
        if (config.AllowOverride)
        {
            if (!string.IsNullOrWhiteSpace(request.Instance)) instanceId = request.Instance.Trim();
            if (!string.IsNullOrWhiteSpace(request.Type)) targetType = request.Type.Trim();
            if (!string.IsNullOrWhiteSpace(request.Target)) targetId = request.Target.Trim();
        }

        if (targetId.Length == 0)
            return Error(StatusCodes.Status500InternalServerError, "no_target", "未配置推送目标 ID。");

        Channel channel;
        switch (targetType.ToLowerInvariant())
        {
            case "group":
                channel = Channel.Group(targetId);
                break;
            case "direct":
                channel = Channel.Direct(targetId);
                break;
            default:
                return Error(StatusCodes.Status400BadRequest, "bad_target_type",
                    $"不支持的目标类型: {targetType}，应为 group 或 direct。");
        }

        var instances = Context.GetAdapterInstances();
        if (instances.Count == 0)
            return Error(StatusCodes.Status503ServiceUnavailable, "no_adapter", "没有运行中的适配器实例。");
        if (instanceId.Length > 0 &&
            instances.All(item => !string.Equals(item.Id, instanceId, StringComparison.Ordinal)))
            return Error(StatusCodes.Status503ServiceUnavailable, "instance_unavailable",
                $"适配器实例 {instanceId} 未运行。运行中的实例: {string.Join(", ", instances.Select(item => item.Id))}");

        SentMessage sent;
        if (instanceId.Length > 0)
        {
            using (Context.UseInstance(instanceId))
                sent = await Context.Message.SendMessageAsync(channel, segments, http.RequestAborted);
        }
        else
        {
            sent = await Context.Message.SendMessageAsync(channel, segments, http.RequestAborted);
        }

        if (!sent.IsSuccess)
            return Error(StatusCodes.Status502BadGateway, "send_failed", sent.ErrorMessage ?? "适配器发送失败。");

        return Results.Json(new { ok = true, message_id = sent.MessageId });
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

        return new PushRequest
        {
            Text = GetString(root, "text"),
            Images = images,
            Instance = GetString(root, "instance"),
            Type = GetString(root, "type"),
            Target = GetString(root, "target")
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
        return Results.Json(new { ok = false, error = code, message }, statusCode: statusCode);
    }

    private sealed class PushRequest
    {
        public string? Text { get; init; }
        public List<string> Images { get; init; } = [];
        public string? Instance { get; init; }
        public string? Type { get; init; }
        public string? Target { get; init; }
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

    [ConfigField("推送使用的适配器实例 ID，例如 milky；留空使用宿主默认适配器。",
        Label = "适配器实例", Placeholder = "milky", Group = "target", GroupLabel = "推送目标", GroupOrder = 20, Order = 10)]
    public string TargetInstance { get; set; } = "";

    [ConfigField("推送到群还是私聊。", Label = "目标类型", Type = "select", Options = ["group", "direct"],
        Group = "target", Order = 20)]
    public string TargetType { get; set; } = "group";

    [ConfigField("群号或用户 ID。", Label = "目标 ID", Group = "target", Order = 30)]
    public string TargetId { get; set; } = "";

    [ConfigField("允许请求体中的 instance、type、target 字段覆盖上面的推送目标。",
        Label = "允许请求覆盖目标", Group = "target", Order = 40)]
    public bool AllowOverride { get; set; }
}
