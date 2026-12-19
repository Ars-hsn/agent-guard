# 参与开发

## 环境

Windows 10 / 11，.NET 10 SDK。Python 3 是可选的（几个测试和实验室场景会用到）。不需要管理员权限。

```powershell
dotnet build AgentGuard.sln
.\scripts\test.ps1
.\scripts\run-lab.ps1 -EnableIsolation
```

操作系统边界测试会在当前用户下临时注册 AppContainer 容器配置文件，结束时删除。测试被强行中断后可以用 `agentguard-cli isolation remove --orphans` 清理。

## 几条不能破的规矩

这些是项目存在的理由，改动不符合时不会被合并。

1. **不夸大保护。** 界面、文档、报告里要分清四件事：策略建议、策略模拟、观察到的活动、真正强制的保护。引擎返回“拒绝”不等于操作系统拦住了什么。
2. **没执行的测试不标通过。** 测试按证据类型分类（见 `tests/README.md`），新测试要放进正确的类别。
3. **不碰别的产品。** 不读取、不修改任何 AI 代理的配置文件；不注入进程；不用未公开的接口。集成只生成供人审阅的文字。
4. **不扩大对系统的改动。** 访问权限的修改只发生在 Agent Guard 自己的数据目录里。不加服务、驱动、启动项、注册表设置。需要这些的功能先开 issue 讨论。
5. **测试只用虚构资源。** 不要让测试或示例指向真实的密钥目录、服务器或账号；虚构的“秘密”带上 FAKE / FICTIONAL 字样。
6. **AI 不能替人批准。** 任何让授权可以由代理一侧给出的改动都不接受。
7. **隔离不可用时不降级。** 需要沙盒的工具在沙盒不可用时不运行。

## 改动安全相关代码时

`runner/Sandbox/`、`runner/Isolation.cs`、`runner/Mcp/`、`policy-engine/Tasks.cs` 里的授权部分、`policy-engine/Audit.cs` 的哈希链：改动请附带对应类别的测试，并在说明里写清楚威胁模型上的考虑。`docs/SECURITY_REVIEW.md` 记录了已经踩过的坑（例如显式拒绝项对 AppContainer 身份无效）。

## 给代理接入配置补充或纠错

`integrations/AgentConnect.cs` 里每个产品的写法都要有官方文档依据，写进 `Sources`；没核实的写进 `Caveats`。如果你在真实产品上验证过某份配置，欢迎在 PR 里说明版本号和结果。

## 提交

- 保持零第三方依赖（测试项目里的 xUnit 除外）。
- 界面默认语言是简体中文；面向模型的 MCP 工具说明用英文。
- 不要提交 `data/`、`releases/`、`private/` 或任何含真实路径、用户名、凭据的文件。

## 安全问题

不要开公开的 issue，见 [SECURITY.md](SECURITY.md) 的“报告漏洞”。
