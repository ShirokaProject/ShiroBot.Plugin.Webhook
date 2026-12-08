using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using ShiroBot.SDK.Dashboard;

namespace ShiroBot.Plugin.Webhook;

public sealed partial class Plugin
{
    private string _pushUrl = "";

    private void RegisterDashboard() => Context.Dashboard.AddWebPage("api", "Webhook 调用与测试",
        new DashboardWebPage(typeof(Plugin).Assembly, "dashboard/")
        {
            Icon = "webhook",
            Description = "查看 API 用法、复制调用示例，并发送测试消息。",
            StrictDom = true,
            RequestAsync = HandleDashboardRequestAsync,
            MaxRequestBytes = MaxBodyBytes,
            MaxResponseBytes = MaxBodyBytes
        });

    private Task<IResult> HandleDashboardRequestAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (HttpMethods.IsGet(request.Method) && request.Path == "/info")
        {
            var config = Settings;
            return Task.FromResult(DashboardWebJson.Json((JsonNode)new JsonObject
            {
                ["endpoint"] = _pushUrl,
                ["route_prefix"] = config.RoutePrefix,
                ["enabled"] = config.Enabled,
                ["token"] = config.Token,
                ["target_instance"] = config.TargetInstance,
                ["target_type"] = config.TargetType,
                ["target_id"] = config.TargetId,
                ["targets"] = new JsonArray(config.Targets.Select(target => (JsonNode)JsonValue.Create(target)!).ToArray()),
                ["resolved_targets"] = new JsonArray(GetConfiguredTargets(config).Select(target => (JsonNode)new JsonObject
                {
                    ["instance"] = target.Instance,
                    ["target"] = target.Id
                }).ToArray()),
                ["allow_override"] = config.AllowOverride,
                ["max_body_bytes"] = MaxBodyBytes,
                ["instances"] = new JsonArray(Context.GetAdapterInstances().Select(instance => (JsonNode)new JsonObject
                {
                    ["id"] = instance.Id,
                    ["name"] = instance.Name,
                    ["platform"] = instance.Platform
                }).ToArray())
            }));
        }

        if (HttpMethods.IsPost(request.Method) && request.Path == "/test")
        {
            // The host authenticates the page. Reuse the public handler, including its token and body checks.
            request.Headers.Authorization = $"Bearer {Settings.Token}";
            return HandlePushAsync(request.HttpContext);
        }

        return Task.FromResult(Error(StatusCodes.Status404NotFound, "not_found", "页面接口不存在。"));
    }
}
