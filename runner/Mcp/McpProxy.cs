using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json.Nodes;
using AgentGuard.Core;

namespace AgentGuard.Runner.Mcp;

/// <summary>
/// `agentguard-cli mcp --workspace 名称`：外部 AI 代理把它当作一个 stdio MCP 服务器来启动。
/// 它自己不做任何判定，只把标准输入输出转接到桌面程序的命名管道。桌面程序没开时，它会把桌面程序
/// 正常打开（窗口可见），因为需要你确认的操作只能在那个窗口里确认。
/// 标准输出只用于协议消息；说明文字一律写到标准错误。
/// </summary>
public static class McpProxy
{
    public static async Task<int> RunAsync(GuardHome home, string workspace, Stream stdin, Stream stdout, TextWriter log,
        string? appExe, bool launchApp, CancellationToken cancel = default)
    {
        string pipeName = McpPipe.NameFor(home);
        var utf8 = new UTF8Encoding(false);
        using var input = new StreamReader(stdin, utf8, false, 16 * 1024, leaveOpen: true);
        using var output = new StreamWriter(stdout, utf8, 16 * 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };

        var pipe = await ConnectAsync(pipeName, 400, cancel).ConfigureAwait(false);
        // 桌面程序已经在运行（持有接入点的互斥量）只是一时连不上：等它，不再开第二个。
        bool hostRunning = Mutex.TryOpenExisting(@"Local\" + pipeName + ".host", out var hostMutex);
        hostMutex?.Dispose();
        if (pipe == null && hostRunning)
            for (int i = 0; i < 20 && pipe == null && !cancel.IsCancellationRequested; i++)
                pipe = await ConnectAsync(pipeName, 500, cancel).ConfigureAwait(false);
        if (pipe == null && !hostRunning && launchApp && appExe != null && File.Exists(appExe))
        {
            log.WriteLine("[agent-guard] 桌面程序没有运行，正在打开它…");
            try
            {
                var psi = new ProcessStartInfo(appExe) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(appExe)! };
                psi.ArgumentList.Add("--home");
                psi.ArgumentList.Add(home.Root);
                Process.Start(psi)?.Dispose();
            }
            catch (Exception ex) { log.WriteLine("[agent-guard] 打开桌面程序失败：" + ex.Message); }
            for (int i = 0; i < 40 && pipe == null && !cancel.IsCancellationRequested; i++)
                pipe = await ConnectAsync(pipeName, 500, cancel).ConfigureAwait(false);
        }

        if (pipe == null)
        {
            log.WriteLine("[agent-guard] 连不上 Agent Guard 桌面程序。请先打开 AgentGuard.exe。");
            return await RefuseAll(input, output, cancel).ConfigureAwait(false);
        }

        // 核对管道的另一头：发布版里应当是和本程序同一个文件夹里的 AgentGuard.exe。
        // 同一用户下的其他程序可能抢先建了同名管道来冒充；对不上就不转发。
        // 查不到对方是谁时也不转发（按失败处理）。
        if (appExe != null && File.Exists(appExe) && ServerImage(pipe) is { } image
            && (image.Length == 0 || !string.Equals(Path.GetFullPath(image), Path.GetFullPath(appExe), StringComparison.OrdinalIgnoreCase)))
        {
            log.WriteLine("[agent-guard] 管道的另一头不是这个文件夹里的 Agent Guard 桌面程序（" + (image.Length == 0 ? "无法确认" : Path.GetFileName(image)) + "），拒绝转发。");
            pipe.Dispose();
            return await RefuseAll(input, output, cancel, "Agent Guard: the pipe is served by an unexpected program, refusing to forward.").ConfigureAwait(false);
        }

        using (pipe)
        {
            using var pin = new StreamReader(pipe, utf8, false, 16 * 1024, leaveOpen: true);
            using var pout = new StreamWriter(pipe, utf8, 16 * 1024, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
            await pout.WriteLineAsync(McpPipe.HelloPrefix + " " + workspace.Replace('\r', ' ').Replace('\n', ' ')).ConfigureAwait(false);
            log.WriteLine($"[agent-guard] 已连接到桌面程序，工作区：{workspace}");

            using var done = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var up = Pump(input, pout, done.Token);
            var down = Pump(pin, output, done.Token);
            await Task.WhenAny(up, down).ConfigureAwait(false);
            done.Cancel();
        }
        return 0;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    /// <summary>创建这个管道的进程的程序路径；查不到时返回空字符串（调用方按“对不上”处理）。</summary>
    private static string? ServerImage(NamedPipeClientStream pipe)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint pid)) return "";
            using var p = Process.GetProcessById((int)pid);
            return p.MainModule?.FileName ?? "";
        }
        catch (Exception) { return ""; }
    }

    private static async Task<NamedPipeClientStream?> ConnectAsync(string name, int timeoutMs, CancellationToken cancel)
    {
        var c = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await c.ConnectAsync(timeoutMs, cancel).ConfigureAwait(false); return c; }
        catch (Exception) { c.Dispose(); return null; }
    }

    private static async Task Pump(TextReader from, TextWriter to, CancellationToken cancel)
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                string? line = await McpHost.ReadLineAsync(from, cancel).ConfigureAwait(false);
                if (line == null) return;
                if (line.Length == 0) continue;
                await to.WriteLineAsync(line.AsMemory(), cancel).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
    }

    /// <summary>桌面程序不可用时，对每个请求回一条说明原因的错误，让代理那边看到的是清楚的失败而不是卡住。</summary>
    private static async Task<int> RefuseAll(TextReader input, TextWriter output, CancellationToken cancel,
        string message = "Agent Guard desktop app is not running. Open AgentGuard.exe, then reconnect this MCP server.")
    {
        try
        {
            while (!cancel.IsCancellationRequested)
            {
                string? line = await McpHost.ReadLineAsync(input, cancel).ConfigureAwait(false);
                if (line == null) break;
                JsonNode? id = null;
                try { id = (JsonNode.Parse(line) as JsonObject)?["id"]?.DeepClone(); } catch (Exception) { }
                if (id == null) continue;
                await output.WriteLineAsync(McpSession.Error(id, -32000, message)).ConfigureAwait(false);
            }
        }
        catch (Exception) { }
        return 3;
    }
}
