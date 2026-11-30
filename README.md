# ShiroBot.Plugin.Webhook

开放一个 HTTP Webhook，把外部推送的消息转发到配置的适配器实例的群或私聊。

## 配置

| 键 | 说明 |
|---|---|
| `enabled` | 关闭后接口返回 503 |
| `token` | 调用令牌，留空时首次加载自动生成 |
| `target_instance` | 适配器实例 ID（如 `milky`），留空用宿主默认适配器 |
| `target_type` | `group` 或 `direct` |
| `target_id` | 群号或用户 ID |
| `allow_override` | 允许请求体里的 `instance`、`type`、`target` 覆盖上面的目标 |

## 调用

接口挂在宿主 HTTP API 上（需开启宿主 API 服务），地址在插件加载时打印：

```
POST http://<宿主地址>/plugin/Webhook/push
```

令牌可通过 `Authorization: Bearer <token>`、`X-Webhook-Token: <token>` 或 `?token=<token>` 传入。

```sh
# 纯文本：请求体整个作为消息
curl -X POST "http://127.0.0.1:7001/plugin/Webhook/push" \
  -H "Authorization: Bearer $TOKEN" -d "部署完成"

# JSON：text、images（或单个 image），开启 allow_override 后可带 instance / type / target
curl -X POST "http://127.0.0.1:7001/plugin/Webhook/push" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"text":"告警","images":["https://example.com/a.png"]}'
```

成功返回 `{"ok":true,"message_id":"..."}`；失败返回 `{"ok":false,"error":"...","message":"..."}`，
状态码：401 令牌无效，400 请求体有误或消息为空，503 已停用/实例未运行，502 适配器发送失败。请求体上限 64 KB。

## 开发

Build the plugin with `dotnet build -c Release`.

In Rider, select `ShiroBot` in the top-right run selector and set the IDE build
configuration to Debug. Use the same profile for Run or Debug: it starts the managed
host directly, so the Debug button can attach the .NET debugger for plugin/adapter
breakpoints and C# Hot Reload. Keep the configuration's build-before-launch step enabled.
Debug builds automatically prepare the host and install component DLLs with portable
symbols and no assembly merging before launch. Release builds retain distribution packaging.
After project creation, allow the template setup script to prepare the component and download
the matching host without starting it. On the CLI, use `--allow-scripts yes`; if your IDE skips
setup, the first Debug build prepares the host automatically. You can also prepare it separately
with `sh scripts/dev.sh --prepare` or `powershell -ExecutionPolicy Bypass -File scripts/dev.ps1 --prepare`.
New development hosts use port 7002; existing local configuration is preserved.

To try the plugin in a local ShiroBot host, run `sh scripts/dev.sh` on macOS/Linux or
`powershell -ExecutionPolicy Bypass -File scripts/dev.ps1` on Windows. The script builds the plugin,
downloads the host release matching the pinned `ShiroBot.SDK` version, installs the build output
into `.shirobot-dev/`, and starts the host. Pass host options after the script name, for example
`sh scripts/dev.sh`. The host and its local configuration stay in `.shirobot-dev/` and are
ignored by Git. When the pinned SDK version changes, only the host executable is replaced;
configuration, adapters and plugin data are kept.
Each run removes files that an earlier run copied but the build no longer produces; files the
plugin or host created in its directory are left alone. Re-run the script after changing the plugin; stop the host first.

The generated `.github/workflows/release.yml` builds the project on pushes and pull requests.
Before releasing, set the project `<Version>` and the `BotPlugin.Version` in `src/Plugin.cs` to the same version, then push a matching
tag such as `v1.0.0`. GitHub Actions will publish a ZIP and the plugin DLL to GitHub Releases.
The ZIP contains the complete Release build output; install the DLL directly only when no extra files
are needed. GitHub Actions must be enabled for the repository.

## First launch troubleshooting

If Rider reports an invalid executable path, build the project in Debug first and
check that `.shirobot-dev/host/<RID>/ShiroBot` (`ShiroBot.exe` on Windows) exists.
Host downloads require a published release matching the SDK product version. A 404 for
an unreleased SDK version requires a locally built matching host, not an older release.
Copy its publish output into that host directory and write the matching SDK product
version into `.host-version` to skip downloading. Keep the host executable permission.

Open `http://127.0.0.1:7002/dashboard/` after launch. The API login token is generated
in the development host's `config.toml` under `[api].token`. Configure and connect an
adapter instance before testing chat commands. See the host documentation's plugin
quick start for the complete Run/Debug and local development version setup.

AXAML preview support is enabled in Debug. Build once, then select this project in
Rider's AXAML preview project selector. The SDK generates the designer entry point
and runtime configuration; Debug keeps its dependencies. Existing projects must use
SDK 1.0.0 or newer and enable `ShiroBotAvaloniaPreviewerSupport` for Debug. Release
continues to use component packaging. Linked AXAML files must belong to this project
through its `AvaloniaXaml` items.

Run and Debug enable console input by default. Pass `--no-console` explicitly only when you want to disable console interaction.

Release builds verify the built DLL metadata and informational version against the evaluated project version. Tag builds also require the `v` tag version to match; a mismatch fails before packaging or publishing. The verifier reads PE metadata without executing component code.
