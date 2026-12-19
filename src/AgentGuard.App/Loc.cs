namespace AgentGuard.App;

/// <summary>
/// 极简的界面字符串表。简体中文完整；英语和日语覆盖导航、页面标题和状态词，其余内容回退到中文。
/// 页面正文目前直接写中文；以后扩展本地化时把正文字符串逐步搬进这张表即可。
/// </summary>
public static class Loc
{
    public static string Language { get; set; } = "zh-CN";

    public static readonly (string Code, string Name)[] Languages = [("zh-CN", "简体中文"), ("en", "English"), ("ja", "日本語")];

    private static readonly Dictionary<string, (string Zh, string En, string Ja)> Table = new()
    {
        ["nav.overview"] = ("安全总览", "Overview", "概要"),
        ["nav.agents"] = ("AI 代理", "Agents", "AI エージェント"),
        ["nav.workspaces"] = ("工作区", "Workspaces", "ワークスペース"),
        ["nav.profiles"] = ("权限模板", "Profiles", "権限テンプレート"),
        ["nav.policies"] = ("策略中心", "Policies", "ポリシー"),
        ["nav.resources"] = ("保护资源", "Resources", "保護リソース"),
        ["nav.approvals"] = ("授权中心", "Approvals", "承認センター"),
        ["nav.activities"] = ("操作记录", "Activities", "操作履歴"),
        ["nav.lab"] = ("防御实验室", "Security Lab", "防御ラボ"),
        ["nav.integrations"] = ("工具集成", "Integrations", "ツール連携"),
        ["nav.reports"] = ("审计报告", "Reports", "監査レポート"),
        ["nav.settings"] = ("设置", "Settings", "設定"),

        ["dec.allow"] = ("允许", "Allow", "許可"),
        ["dec.deny"] = ("拒绝", "Deny", "拒否"),
        ["dec.approval"] = ("需确认", "Needs approval", "要確認"),
        ["dec.readonly"] = ("只读", "Read-only", "読み取り専用"),
        ["dec.isolate"] = ("隔离执行", "Isolated", "隔離実行"),
        ["dec.expired"] = ("已过期", "Expired", "期限切れ"),
        ["dec.unsupported"] = ("不支持", "Unsupported", "非対応"),

        ["enf.os"] = ("操作系统边界", "OS boundary", "OS 境界"),
        ["enf.broker"] = ("工具代理", "Tool broker", "ツールブローカー"),
        ["enf.sim"] = ("仅模拟", "Simulation only", "シミュレーションのみ"),
        ["enf.config"] = ("配置建议", "Config suggestion", "設定の提案"),
        ["enf.none"] = ("不受控", "Not controlled", "制御対象外"),

        ["st.isolation.on"] = ("隔离已启用", "Isolation on", "隔離 有効"),
        ["st.isolation.off"] = ("隔离未启用", "Isolation off", "隔離 無効"),
        ["st.simulated"] = ("模拟", "Simulated", "シミュレーション"),
        ["st.real"] = ("真实", "Real", "実環境"),
        ["st.passed"] = ("通过", "Passed", "合格"),
        ["st.failed"] = ("失败", "Failed", "不合格"),
        ["st.notrun"] = ("未执行", "Not executed", "未実行"),
        ["st.policy.failed"] = ("策略加载失败，受保护操作已全部停止", "Policy failed to load — protected operations are stopped", "ポリシーの読み込みに失敗しました。保護対象の操作は停止しています"),
        ["st.external"] = ("只有经 MCP 接入、并调用 Agent Guard 工具的 AI 代理操作才受约束；代理自带的终端和文件工具、没有接入的代理都不受控制。",
            "Only operations an AI agent performs through Agent Guard's tools (connected via MCP) are governed; the agent's own terminal and file tools, and agents that are not connected, are not.",
            "MCP で接続し Agent Guard のツールを使う AI エージェントの操作だけが制御されます。エージェント内蔵の端末・ファイル操作や未接続のエージェントは対象外です。"),
        ["btn.reload"] = ("重新加载策略", "Reload policy", "ポリシーを再読み込み"),
        ["btn.estop"] = ("紧急停止受控任务", "Emergency stop (controlled tasks)", "緊急停止（制御対象タスク）"),
    };

    public static string T(string key)
    {
        if (!Table.TryGetValue(key, out var v)) return key;
        return Language switch { "en" => v.En, "ja" => v.Ja, _ => v.Zh };
    }

    /// <summary>导航项下方的小字：中文界面显示英文名，其他语言显示中文名。</summary>
    public static string Caption(string key)
    {
        if (!Table.TryGetValue(key, out var v)) return "";
        return Language == "zh-CN" ? v.En : v.Zh;
    }
}
