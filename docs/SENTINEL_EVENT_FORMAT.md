# Hoshino 本地安全事件格式 1.0

Agent Guard 导出、供 Hoshino Sentinel（或任何其他本地工具）导入的脱敏事件格式。

- 标识：`hoshino.security.event/1.0`
- 载体：UTF-8（无 BOM）的 JSONL，一行一个事件；旁边有一个同名的 `.manifest.json`
- 传输：只有本地文件。由用户在 Agent Guard 里点击导出，再在接收方手动导入。没有网络接口，没有共享凭据，接收方不需要也不应该持有 Agent Guard 的任何管理权限。
- 实现：`policy-engine/Export.cs` 的 `SentinelExporter`

编写本规范时 Hoshino Sentinel 的源码尚不可读（其目录在同一时间由另一个会话创建），所以这是一份由 Agent Guard 单方面定义的独立规范，附带示例和校验器。Sentinel 一侧如果需要不同的字段，按下面的版本规则协商。

## 事件

| 字段 | 类型 | 必需 | 说明 |
|---|---|---|---|
| `schema` | string | 是 | 固定为 `hoshino.security.event/1.0` |
| `eventId` | string | 是 | 在同一个 Agent Guard 数据目录内唯一，形如 `ag-00000042-1a2b3c4d5e6f`（审计序号 + 记录哈希前 12 位） |
| `time` | string | 是 | ISO 8601，带时区偏移 |
| `source.product` | string | 是 | `AgentGuard` |
| `source.version` | string | 是 | 例如 `0.1.0` |
| `category` | string | 是 | 见下表 |
| `severity` | string | 是 | `info` / `low` / `medium` / `high` |
| `summary` | string | 是 | 已脱敏的一句话说明 |
| `simulated` | bool | 是 | 事件是否发生在模拟环境（虚构资源、模拟生产）。接收方不应把模拟事件当作真实生产事件告警。 |
| `enforcement` | string | 否 | `OsBoundary` / `BrokerEnforced` / `SimulationOnly` / `ConfigSuggestion` / `NotEnforced` |
| `subject.taskId`、`subject.agentId`、`subject.project`、`subject.profileId` | string | 否 | 相关任务、代理、项目（工作区名称）、权限模板 |
| `details` | object（值都是 string） | 是 | 可为空对象。可能的键：`toolId`、`action`、`resourceClass`、`decision`、`ruleId`、`approval`、`result`、`error` |
| `integrity.seq` | number | 是 | 对应的审计日志序号 |
| `integrity.hash` | string | 否 | 对应审计记录的 SHA-256（小写十六进制） |

## 类别

| `category` | 含义 | 来自哪类审计记录 |
|---|---|---|
| `approval.decision` | 高影响操作被批准或拒绝 | `approval.decided` |
| `policy.change` | 权限策略或设置变更、任务范围被收窄 | `policy.change` |
| `workspace.added` | 新增工作区 | `workspace.added` |
| `task.failed` | 受控任务失败 | `task.end` 且结果为 `Failed` |
| `grant.expired` | 临时授权到期或被撤销 | `grant.revoked`、结果为 `Expired` 的决策 |
| `rule.anomaly` | 防御规则异常（策略加载失败等） | `policy.error` |
| `protection.state` | 已验证的保护状态变化（隔离可用 / 不可用） | `protection.state` |
| `lab.result` | 安全测试结果 | `lab.result` |

## 清单文件

```json
{
  "schema": "hoshino.security.event/1.0",
  "file": "sentinel-events-20261219-170000.jsonl",
  "count": 42,
  "sha256": "…导出文件的 SHA-256…",
  "exportedAt": "2026-12-19T08:00:00+00:00",
  "note": "脱敏导出。不含提示词、命令输出、文件内容、环境变量或任何凭据。"
}
```

接收方导入前应核对 `sha256` 与 `count`。

## 不会出现的内容

提示词、命令文本、命令输出、文件内容、环境变量、工具参数值、任何凭据、未脱敏的用户目录路径。

## 版本规则

- 增加可选字段或新的 `details` 键：不改版本号，接收方应忽略不认识的字段。
- 增加新的 `category`：次版本号加一（`1.1`）。接收方遇到不认识的类别应保留原文并标为未分类，不应丢弃。
- 删除或改变已有字段的含义：主版本号加一。

## 校验

```
agentguard-cli audit sentinel --out events.jsonl
```

导出后会自动运行 `SentinelExporter.Validate` 并打印结果。示例文件见 `examples/sentinel/`；兼容性测试在 `tests/AgentGuard.Tests`（审计与导出一组）。
