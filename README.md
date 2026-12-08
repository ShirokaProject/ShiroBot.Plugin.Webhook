# ShiroBot.Plugin.Webhook

开放一个 HTTP Webhook，把外部推送的消息转发到配置的适配器实例的群或私聊。

## 配置

| 键 | 说明 |
|---|---|
| `enabled` | 关闭后接口返回 503 |
| `token` | 调用令牌，留空时首次加载自动生成 |
| `route_prefix` | 推送路径中的前缀，默认 `Webhook`；修改后旧推送入口失效 |
| `targets` | 推送目标列表，每项为 `实例ID:群号或用户ID`，一次推送发送到全部目标，重复项只发送一次 |
| `target_type` | 列表中全部目标使用的类型：`group` 群聊，`direct` 私聊 |
| `target_instance` | 兼容旧配置：仅 `targets` 为空时使用，留空用宿主默认适配器 |
| `target_id` | 兼容旧配置：仅 `targets` 为空时使用的群号或用户 ID |
| `allow_override` | 允许请求体里的 `targets` 或 `instance`、`type`、`target` 覆盖目标 |

例如，同时向两个实例的用户发送私聊：

```toml
target_type = "direct"
targets = ["milky:123456", "telegram:987654"]
```

在面板的「推送目标列表」中逐项添加，修改后立即生效。群消息将 `target_type` 改为 `group`，冒号后填写群号。
`targets` 非空时取代旧版 `target_instance`、`target_id`；旧配置无需修改即可继续使用。
实例 ID 必须是宿主中的适配器实例 ID，使用第一个 `:` 分隔，用户或群 ID 中后续的冒号原样保留。


接口挂在宿主 HTTP API 上（需开启宿主 API 服务），地址在插件加载时打印：

```
POST http://<宿主地址>/plugin/Webhook/push
```

令牌可通过 `Authorization: Bearer <token>`、`X-Webhook-Token: <token>` 或 `?token=<token>` 传入。

可在插件 `config.toml` 或面板的「路径前缀」中自定义入口，例如：

```toml
route_prefix = "notify_a8f3"
```

此时推送地址为 `/plugin/notify_a8f3/push`，原 `/plugin/Webhook/push` 返回 404。
前缀限 1–96 位英文字母、数字、下划线或连字符，不含 `/`，并应避开其他插件名。
保存配置后立即生效，无需重启；调用方需同步修改地址。健康检查路径保持不变，推送仍需令牌鉴权。

```sh
# 纯文本：请求体整个作为消息
curl -X POST "http://127.0.0.1:7001/plugin/Webhook/push" \
  -H "Authorization: Bearer $TOKEN" -d "部署完成"

# JSON：text、images（或单个 image），开启 allow_override 后可带 instance / type / target
curl -X POST "http://127.0.0.1:7001/plugin/Webhook/push" \
  -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"text":"告警","images":["https://example.com/a.png"]}'
```

开启 `allow_override` 时，也可以通过 JSON 的 `targets` 覆盖本次发送列表：

```json
{"text":"告警", "type":"direct", "targets":["milky:123456", "telegram:987654"]}
```

`targets` 不能和 `instance`、`target` 同时传入。单独指定 `target` 时，发送列表替换为该单个目标；
实例使用请求的 `instance`，未指定时使用旧配置 `target_instance` 或宿主默认实例。
仅传 `instance` 或 `type` 则对全部配置目标应用该覆盖。关闭 `allow_override` 时，请求中的目标字段被忽略。

单目标成功返回 `{"ok":true,"message_id":"..."}`；失败返回 `{"ok":false,"error":"...","message":"..."}`，
状态码：401 令牌无效，400 请求体有误或消息为空，500 未配置目标，503 已停用/实例未运行，502 适配器发送失败。请求体上限 64 KB。

多个目标返回 `total`、`succeeded`、`failed` 与 `results`，每项包含 `instance`、`type`、`target`、`ok`、`status`，
以及成功时的 `message_id` 或失败时的 `error`、`message`。全部成功返回 HTTP 200；部分成功返回 HTTP 207 和
`ok: false, error: "partial_failure"`；全部失败返回 HTTP 502，全部实例不可用时返回 HTTP 503。
一个目标失败时继续发送其他目标。**只重试失败目标**，重发完整请求会让已经成功的目标再次收到消息。

## 健康检查

`GET /plugin/Webhook/health` 无需令牌，启用时返回 HTTP 200 和 `{"ok":true,"status":"ok"}`，
停用时返回 HTTP 503 和 `{"ok":false,"status":"disabled"}`。