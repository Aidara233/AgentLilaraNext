using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ALN.Contracts;
using ALN.Contracts.Models;
using ALN.Contracts.Sessions;

namespace Aln.Git;

/// <summary>
/// Read-only-ish git tools for a Session: clone into the workspace, list repos, and read log/status.
/// The GitHub token is read from &lt;dataRoot&gt;/git/token.txt and injected through git's http.extraHeader,
/// never written into a URL, a remote, a command line that gets logged, or a tool result.
/// </summary>
public sealed class GitPlugin : IModulePlugin
{
    public const string PackageId = "aln.git";

    private static readonly ModulePackageManifest PackageManifest = new(
        PackageId, "1.0.0", ModulePackageKind.Plugin, [], [], ModuleReloadPolicy.Replace);

    private ISessionExtensionRegistry? _extensions;
    private string _dataRoot = "";

    public ModulePackageManifest Manifest => PackageManifest;
    public string ParticipantId => PackageId;

    public ValueTask<Result> StartAsync(IModulePluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.HostServices.GetService(typeof(ModuleHostPaths)) is not ModuleHostPaths paths)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable, "宿主没有提供 dataRoot。")));
        if (context.HostServices.GetService(typeof(ISessionExtensionRegistry)) is not ISessionExtensionRegistry extensions)
            return ValueTask.FromResult(Result.Failure(new(ErrorCode.Unavailable, "宿主没有会话扩展点。")));

        _dataRoot = paths.DataRoot;
        var tools = new GitTools(_dataRoot);
        var registered = extensions.Register(tools);
        if (!registered.Ok) return ValueTask.FromResult(registered);
        _extensions = extensions;
        return ValueTask.FromResult(Result.Success());
    }

    public ValueTask<Result<ModuleUnloadReadiness>> PrepareUnloadAsync(ModuleUnloadPreparation preparation,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Result<ModuleUnloadReadiness>.Success(new(true)));
    }

    public ValueTask<Result> DisconnectAsync(bool forced, CancellationToken cancellationToken)
    {
        if (_extensions is not null) _extensions.Unregister(GitTools.SourceId);
        _extensions = null;
        return ValueTask.FromResult(Result.Success());
    }
}

/// <summary>The tools. One source, one id, so unregister takes all of it back at once.</summary>
public sealed class GitTools(string dataRoot) : ISessionToolSource
{
    public const string SourceId = "aln.git";
    public const string CloneTool = "git_clone";
    public const string ReposTool = "git_repos";
    public const string LogTool = "git_log";
    public const string StatusTool = "git_status";
    public const string PullTool = "git_pull";

    private const int MaxOutputChars = 24_000;
    // 全量 clone 大仓库可能超过两分钟，给足 5 分钟；其他命令远用不了这么多。
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(300);

    private string WorkspaceRoot => Path.Combine(dataRoot, "workspace");
    private string TokenPath => Path.Combine(dataRoot, "git", "token.txt");
    private string ProxyPath => Path.Combine(dataRoot, "git", "proxy.txt");

    public string Id => SourceId;

    public ValueTask<Result<IReadOnlyList<SessionToolOffer>>> ToolsAsync(RoundContextRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        IReadOnlyList<SessionToolOffer> offers =
        [
            new(new GitToolImpl(this, CloneTool), CloneDefinition, ActsExternally: false),
            new(new GitToolImpl(this, ReposTool), ReposDefinition, ActsExternally: false),
            new(new GitToolImpl(this, LogTool), LogDefinition, ActsExternally: false),
            new(new GitToolImpl(this, StatusTool), StatusDefinition, ActsExternally: false),
            new(new GitToolImpl(this, PullTool), PullDefinition, ActsExternally: false)
        ];
        return ValueTask.FromResult(Result<IReadOnlyList<SessionToolOffer>>.Success(offers));
    }

    private static readonly ModelToolDefinition CloneDefinition = new(CloneTool,
        "把 git 仓库克隆到 workspace，之后可以用 fs_list / fs_read 读里面的文件。" +
        "支持 author/repo、github.com/author/repo、完整 https URL、git@ SSH。" +
        "私有 GitHub 仓库不用在地址里带 token——宿主已配好凭据，会自动注入。" +
        "path 是相对 workspace 的目标目录名，省略时从仓库名推断。",
        """
        {"type":"object","properties":{
          "url":{"type":"string","description":"仓库地址：author/repo、github.com/author/repo、https URL 或 git@ SSH。"},
          "path":{"type":"string","description":"可选，相对 workspace 的目标目录名；省略则从仓库名推断。"}
        },"required":["url"],"additionalProperties":false}
        """);

    private static readonly ModelToolDefinition ReposDefinition = new(ReposTool,
        "列出 workspace 里已经克隆好的 git 仓库目录。",
        """{"type":"object","properties":{},"additionalProperties":false}""");

    private static readonly ModelToolDefinition LogDefinition = new(LogTool,
        "看某个已克隆仓库的提交历史。给 path（相对 workspace 的仓库目录），可选 max 条数、branch。" +
        "返回每条提交的短哈希、作者、时间和标题。",
        """
        {"type":"object","properties":{
          "path":{"type":"string","description":"相对 workspace 的仓库目录。"},
          "max":{"type":"integer","description":"最多多少条，默认 20，上限 100。"},
          "branch":{"type":"string","description":"可选，分支或提交引用；省略用当前分支。"}
        },"required":["path"],"additionalProperties":false}
        """);

    private static readonly ModelToolDefinition StatusDefinition = new(StatusTool,
        "看某个已克隆仓库当前的状态：所在分支、有没有改动、最近一次提交。给 path。",
        """
        {"type":"object","properties":{
          "path":{"type":"string","description":"相对 workspace 的仓库目录。"}
        },"required":["path"],"additionalProperties":false}
        """);

    private static readonly ModelToolDefinition PullDefinition = new(PullTool,
        "在某个已克隆仓库里拉取远端更新（git pull --ff-only，只快进，不产生合并提交）。给 path。",
        """
        {"type":"object","properties":{
          "path":{"type":"string","description":"相对 workspace 的仓库目录。"}
        },"required":["path"],"additionalProperties":false}
        """);

    private sealed class GitToolImpl(GitTools owner, string name) : ISessionTool
    {
        public string Name => name;
        public bool EndsTurn => false;

        public async ValueTask<Result<SessionToolResult>> ExecuteAsync(ModelToolCall call, CancellationToken cancellationToken)
        {
            JsonElement args;
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.ArgumentsJson) ? "{}" : call.ArgumentsJson);
                args = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, $"{name} 的参数不是合法 JSON。"));
            }

            return name switch
            {
                CloneTool => await owner.CloneAsync(args, cancellationToken).ConfigureAwait(false),
                ReposTool => owner.Repos(),
                LogTool => await owner.RunOnRepoAsync(args, "log", cancellationToken).ConfigureAwait(false),
                StatusTool => await owner.RunOnRepoAsync(args, "status", cancellationToken).ConfigureAwait(false),
                PullTool => await owner.RunOnRepoAsync(args, "pull", cancellationToken).ConfigureAwait(false),
                _ => Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, $"未知的 git 工具：{name}"))
            };
        }
    }

    private Result<SessionToolResult> Repos()
    {
        Directory.CreateDirectory(WorkspaceRoot);
        var repos = Directory.GetDirectories(WorkspaceRoot)
            .Where(dir => Directory.Exists(Path.Combine(dir, ".git")))
            .Select(Path.GetFileName)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        return Ok(repos.Count == 0
            ? "workspace 里还没有 git 仓库。用 git_clone 克隆一个。"
            : $"workspace 里的 git 仓库（{repos.Count} 个）：\n" + string.Join("\n", repos.Select(n => "- " + n)));
    }

    private async ValueTask<Result<SessionToolResult>> CloneAsync(JsonElement args, CancellationToken ct)
    {
        var url = Text(args, "url");
        if (string.IsNullOrWhiteSpace(url))
            return Fail("url 不能为空。");

        var path = Text(args, "path");
        if (string.IsNullOrWhiteSpace(path))
        {
            path = ExtractRepoName(url);
            if (string.IsNullOrWhiteSpace(path))
                return Fail("没法从地址推断仓库名，请给 path。");
        }

        if (!TryResolveWorkspace(path, out var fullPath, out var why))
            return Fail(why!);
        if (Directory.Exists(fullPath) && Directory.Exists(Path.Combine(fullPath, ".git")))
            return Fail($"目录已经是 git 仓库：{path}");

        var cloneUrl = NormalizeCloneUrl(url);
        Directory.CreateDirectory(WorkspaceRoot);

        // Token goes in through git's config, never the URL, the remote, a log line, or the tool result.
        // 代理地址形如 g.in0.re/github.com/owner/repo，里面含 github.com/，同样要注入。
        var env = new Dictionary<string, string>();
        var token = ReadToken();
        if (!string.IsNullOrWhiteSpace(token) && IsGitHub(cloneUrl))
        {
            var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
            env["GIT_CONFIG_COUNT"] = "1";
            env["GIT_CONFIG_KEY_0"] = "http.extraHeader";
            env["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + basic;
            env["GIT_TERMINAL_PROMPT"] = "0";
        }

        // 全量 clone：浅克隆会缺分支和完整历史，原版就栽在 shallow 丢分支上。
        var run = await ExecAsync("git", $"clone {Quote(cloneUrl)} {Quote(path)}", WorkspaceRoot, env, ct).ConfigureAwait(false);
        if (!run.Ok)
            return Fail("git clone 失败：" + run.Output);

        return Ok($"[{path}] 克隆成功。用 fs_list / fs_read 读文件，git_log / git_status 看仓库。\n" + Trim(run.Output));
    }

    private async ValueTask<Result<SessionToolResult>> RunOnRepoAsync(JsonElement args, string verb, CancellationToken ct)
    {
        var path = Text(args, "path");
        if (string.IsNullOrWhiteSpace(path))
            return Fail("path 不能为空（相对 workspace 的仓库目录）。");
        if (!TryResolveWorkspace(path, out var fullPath, out var why))
            return Fail(why!);
        if (!Directory.Exists(Path.Combine(fullPath, ".git")))
            return Fail($"{path} 不是 git 仓库。先用 git_clone 克隆。");

        string arguments;
        switch (verb)
        {
            case "log":
                var max = (int)(Number(args, "max") ?? 20);
                max = Math.Clamp(max, 1, 100);
                var branch = Text(args, "branch");
                arguments = $"log --oneline --decorate -n {max}" + (string.IsNullOrWhiteSpace(branch) ? "" : " " + Quote(branch));
                break;
            case "status":
                arguments = "status -sb";
                break;
            case "pull":
                arguments = "pull --ff-only";
                break;
            default:
                return Fail("未知的 git 动作。");
        }

        var env = new Dictionary<string, string>();
        if (verb == "pull")
        {
            var token = ReadToken();
            if (!string.IsNullOrWhiteSpace(token))
            {
                var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + token));
                env["GIT_CONFIG_COUNT"] = "1";
                env["GIT_CONFIG_KEY_0"] = "http.extraHeader";
                env["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + basic;
                env["GIT_TERMINAL_PROMPT"] = "0";
            }
        }

        var run = await ExecAsync("git", arguments, fullPath, env, ct).ConfigureAwait(false);
        if (!run.Ok)
            return Fail($"git {verb} 失败：" + run.Output);

        var caption = verb switch
        {
            "log" => $"[{path}] 提交历史：",
            "status" => $"[{path}] 当前状态：",
            _ => $"[{path}] 拉取结果："
        };
        return Ok(caption + "\n" + Trim(run.Output));
    }

    private string? ReadToken()
    {
        try
        {
            return File.Exists(TokenPath) ? File.ReadAllText(TokenPath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    private bool TryResolveWorkspace(string relative, out string fullPath, out string? error)
    {
        fullPath = "";
        error = null;
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative) ||
            relative.Contains("..", StringComparison.Ordinal))
        {
            error = "path 必须是相对 workspace 的目录，不能是绝对路径或包含 ..。";
            return false;
        }
        var root = Path.GetFullPath(WorkspaceRoot);
        var candidate = Path.GetFullPath(Path.Combine(root, relative));
        if (!candidate.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            error = "path 超出了 workspace 范围。";
            return false;
        }
        fullPath = candidate;
        return true;
    }

    private static bool IsGitHub(string url) =>
        url.Contains("github.com/", StringComparison.OrdinalIgnoreCase);

    private string? ReadProxy()
    {
        try
        {
            var value = File.Exists(ProxyPath) ? File.ReadAllText(ProxyPath).Trim() : "";
            return string.IsNullOrWhiteSpace(value) ? null : value;
        }
        catch
        {
            return null;
        }
    }

    private string NormalizeCloneUrl(string url)
    {
        url = url.Trim();
        // 已经是完整 URL 或 SSH：原样保留（用户可能给了代理地址或非 GitHub 主机）。
        if (url.StartsWith("git@", StringComparison.Ordinal) ||
            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return url;

        var clean = url.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
        clean = clean.TrimEnd('/');

        // 把 GitHub 仓库规整成 owner/repo 形式，再决定是否套代理。
        string githubPath;
        if (clean.Contains("github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var idx = clean.IndexOf("github.com/", StringComparison.OrdinalIgnoreCase);
            githubPath = clean[(idx + "github.com/".Length)..];
        }
        else if (clean.Count(c => c == '/') == 1)
        {
            githubPath = clean;
        }
        else
        {
            return "https://" + clean + ".git";
        }

        // 配了代理就走代理前缀（g.in0.re/github.com/owner/repo.git），直连在本机网络下会超时。
        var proxy = ReadProxy();
        return string.IsNullOrWhiteSpace(proxy)
            ? "https://github.com/" + githubPath + ".git"
            : $"https://{proxy}/github.com/{githubPath}.git";
    }

    private static string ExtractRepoName(string url)
    {
        var clean = url.Trim().TrimEnd('/');
        if (clean.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) clean = clean[..^4];
        var i = clean.LastIndexOf('/');
        return i >= 0 && i < clean.Length - 1 ? clean[(i + 1)..] : "";
    }

    private static async ValueTask<(bool Ok, string Output)> ExecAsync(string file, string arguments, string workingDir,
        IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(file)
            {
                Arguments = arguments,
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";

            using var process = Process.Start(psi);
            if (process is null) return (false, "无法启动 git 进程。");
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(CommandTimeout);
            try
            {
                var outTask = process.StandardOutput.ReadToEndAsync();
                var errTask = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
                var output = (await outTask.ConfigureAwait(false) + "\n" + await errTask.ConfigureAwait(false)).Trim();
                return (process.ExitCode == 0, output);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                return (false, "git 命令超时或被中断。");
            }
        }
        catch (Exception ex)
        {
            return (false, "执行 git 失败：" + ex.Message);
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static string Trim(string text) => text.Length <= MaxOutputChars
        ? text
        : text[..MaxOutputChars] + $"\n…（输出已截断，共 {text.Length} 字符。）";

    private static string? Text(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static double? Number(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number
            ? v.GetDouble()
            : null;

    private static Result<SessionToolResult> Ok(string content) =>
        Result<SessionToolResult>.Success(new SessionToolResult(content));

    private static Result<SessionToolResult> Fail(string message) =>
        Result<SessionToolResult>.Failure(new(ErrorCode.Invalid, message));
}
